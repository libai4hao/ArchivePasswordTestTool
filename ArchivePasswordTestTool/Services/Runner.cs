using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>单个压缩包的测试任务：归档路径 + 可复用的字典 + 本轮选项</summary>
    internal sealed record TestJob(string ArchivePath, PasswordDictionary Dictionary, Options Options);

    /// <summary>
    /// 单个压缩包的测试结果。批量编排（BatchRunner）据此决定汇总、结果落盘与退出码。
    /// Error 非空表示该包未能完成（格式不识别、文件损坏、7z.dll 故障等），其余字段无意义。
    /// </summary>
    internal sealed record TestOutcome(
        string ArchivePath,
        bool Inspected,
        bool Encrypted,
        string? Password,
        long Tested,
        TimeSpan Elapsed,
        string ArchiveHash,
        string? Error,
        ExtractOutcome? Extract = null)
    {
        public static TestOutcome Failed(string archivePath, string error) =>
            new(archivePath, false, true, null, 0, TimeSpan.Zero, string.Empty, error);
    }

    /// <summary>
    /// 单个压缩包的测试主流程：打开归档 → 在线查询 → 字典重置 → 执行（多进程/进程内并行）
    /// → 输出结果 → 回传。批量循环、参数解析、结果保存与下一轮交互由 BatchRunner 负责。
    /// 异常与退出码语义由调用方决定：单包失败返回带 Error 的 TestOutcome，不再直接退出进程。
    /// </summary>
    internal sealed class Runner(TestJob job)
    {
        private static readonly SHA256 HashAlgorithm = SHA256.Create();

        private readonly Options options = job.Options;
        private readonly PasswordDictionary dictionary = job.Dictionary;
        private readonly string archivePath = job.ArchivePath;
        private readonly Stopwatch stopwatch = new();
        private readonly Planner planner = new();

        // 归档哈希：Base64 版用于结果文件，Hex 版作为在线服务的归档标识。
        // 均为惰性计算（见 ComputeArchiveHash）——离线且不保存结果时一次都不读全文件
        private string archiveHash = string.Empty;
        private string archiveHashHex = string.Empty;
        private bool hashComputed;

        /// <summary>归档是否加密（决定报告里的密码行写密码 / 未找到 / 未加密）</summary>
        private bool archiveEncrypted = true;

        private long dictionaryCount;
        private long testedCount;
        private string? foundPassword;
        private ExtractOutcome? extractOutcome;

        /// <summary>进度刷新节流：50ms 一次足够让进度条与窗口标题看起来连续（Spectre 自身刷新约 10Hz）</summary>
        private const long UiRefreshIntervalMilliseconds = 50;

        private long lastUiRefreshTicks;

        /// <summary>
        /// 执行单个压缩包。<paramref name="saveResults"/> 为 true 时顺带计算归档哈希，
        /// 供调用方写出结果文件；为 false 且无需在线交互时不会整文件读一遍。
        /// </summary>
        public TestOutcome Run(bool saveResults)
        {
            try
            {
                return RunCore(saveResults);
            }
            catch (Exception ex)
            {
                // 单包失败不终止进程：由 BatchRunner 记录、继续处理其余压缩包并决定最终退出码
                return TestOutcome.Failed(archivePath, ex.Message);
            }
            finally
            {
                planner.DisposeAll();
            }
        }

        private TestOutcome RunCore(bool saveResults)
        {
            // 在线服务只在真正配置了地址时才可能用到哈希；
            // 占位地址（未部署服务）下绝不为此读一遍整个压缩包
            bool onlineEnabled = Sync.IsConfigured(options.OnlineServiceUrl);

            using var archiveContext = new ArchiveContext(options.SevenZipDllPath, archivePath, password: null);
            var archiveInfo = archiveContext.Info;

            // 归档已打开、信息已知：后续无论加密与否都要给用户留一份报告
            if (!archiveInfo.IsEncrypted)
            {
                archiveEncrypted = false;
                AnsiConsole.WriteLine(string.Format(Resources.ArchiveNotEncrypted, archivePath));

                if (saveResults)
                {
                    ComputeArchiveHash();
                }

                return BuildOutcome(inspected: true);
            }

            // 在线共享（默认开启）：按哈希向服务器查询共享密码（一个哈希对应一个密码），
            // 存在则置于队列最前优先测试；失败只提示不阻断。
            // 工作进程不做网络操作，只有主进程在此请求
            string? onlinePassword = null;
            if (options.QueryOnline)
            {
                if (onlineEnabled)
                {
                    ComputeArchiveHash();
                }

                onlinePassword = Sync.RequestOnlinePassword(options.OnlineServiceUrl, archiveHashHex);
            }

            // 每个压缩包重新起跑同一批密码（含本包的在线密码）
            dictionary.Reset(onlinePassword);
            dictionaryCount = dictionary.Count;

            // 候选消费统一走游标抽象；字典本身仍由 BatchRunner 持有、跨包复用
            ICandidateCursor cursor = new MaterializedCursor(dictionary);

            // 非 UTF-8 字典（典型：简中 Windows 记事本另存的 ANSI/GBK）照旧能正常破解，
            // 但要让用户知道密码文本是按哪种编码解读的，否则看到"怪字符"会以为读错了
            foreach (var source in dictionary.Sources)
            {
                if (source.Encoding.CodePage != Encoding.UTF8.CodePage)
                {
                    string message = string.Format(Resources.DictionaryEncodingDetected, source.Encoding.WebName);
                    if (dictionary.Sources.Count > 1)
                    {
                        message += $" [{source.Path}]";
                    }

                    Ui.WriteWarning(message);
                }
            }

            // 小字典连 hashcat -I（约十秒）的探测成本都不值得付，直接走 CPU
            bool gpuEligible = !options.NoGpu && Planner.GpuWouldBeUsed(archiveInfo, dictionaryCount);
            GpuHashJob gpuJob = default!;
            HashcatInstallation gpuInstallation = default!;
            string gpuReason = string.Empty;
            bool gpuReady = false;

            if (gpuEligible)
            {
                gpuReady = GpuPasswordTester.TryPrepare(
                    options,
                    archivePath,
                    archiveInfo,
                    out gpuJob,
                    out gpuInstallation,
                    out gpuReason);
            }
            else if (!options.NoGpu && GpuPasswordTester.IsCandidateFormat(archiveInfo))
            {
                // 格式可加速但字典低于阈值：此前完全静默，用户会误以为 GPU 功能坏了
                Ui.WriteNote(string.Format(
                    Resources.GpuBelowThreshold,
                    dictionaryCount,
                    Planner.GpuMinPasswordsFor(archiveInfo)));
            }

            // 只在"格式本可加速但工具/设备不可用"时提示，避免普通 7z/RAR 用户被噪音打扰
            if (!gpuReady
                && !options.NoGpu
                && GpuPasswordTester.IsCandidateFormat(archiveInfo)
                && !string.IsNullOrEmpty(gpuReason))
            {
                Ui.WriteNote(gpuReason);
            }

            // 「完全加密」提示只在此处打一次：Plan 在 hashcat 失败回退时会被再次调用，
            // 把提示留在 Plan 里会让同一条警告出现两次（用户会以为触发了两次不同问题）
            if (archiveInfo.IsHeaderEncryption)
            {
                Ui.WriteWarning(Resources.FullyEncryptedArchiveWarning);
            }

            var (Mode, WorkerCount, ThreadParallelism, DisplayParallelism) =
                planner.Plan(options.SevenZipDllPath, archiveInfo, archivePath, dictionaryCount, gpuReady);

            string acceleration = Mode == ExecutionMode.Gpu
                ? string.Format(Resources.GpuAccelerationValue, gpuInstallation.DeviceName, gpuInstallation.Version)
                : Resources.AccelerationCpu;

            Ui.WriteArchiveInfo(
                archivePath,
                hashComputed ? archiveHash : null,
                archiveInfo.Format,
                archiveInfo.FileCount,
                archiveInfo.IsHeaderEncryption,
                archiveInfo.SupportsQuickTest,
                dictionary.DisplayPath,
                dictionaryCount,
                DisplayParallelism,
                acceleration);

            if (Mode == ExecutionMode.Gpu)
            {
                if (!RunGpu(gpuJob, gpuInstallation, archiveInfo, cursor, archiveContext))
                {
                    // hashcat 失败时字典可能已被部分消费：重置后按 CPU 重新跑完整字典。
                    // 生成源语义下重置等于重新迭代，故新建游标而非复用旧游标。
                    dictionary.Reset(onlinePassword);
                    Interlocked.Exchange(ref testedCount, 0);
                    cursor = new MaterializedCursor(dictionary);

                    var cpuPlan = planner.Plan(
                        options.SevenZipDllPath,
                        archiveInfo,
                        archivePath,
                        dictionaryCount,
                        gpuReady: false);

                    if (cpuPlan.Mode == ExecutionMode.MultiProcess)
                    {
                        RunMultiProcess(options.SevenZipDllPath, cursor, cpuPlan.WorkerCount);
                    }
                    else
                    {
                        RunThreaded(options.SevenZipDllPath, archiveInfo, cursor, cpuPlan.ThreadParallelism);
                    }
                }
            }
            else if (Mode == ExecutionMode.MultiProcess)
            {
                RunMultiProcess(options.SevenZipDllPath, cursor, WorkerCount);
            }
            else
            {
                RunThreaded(options.SevenZipDllPath, archiveInfo, cursor, ThreadParallelism);
            }

            Ui.WriteOutcome(
                !string.IsNullOrEmpty(foundPassword),
                archivePath,
                dictionary.DisplayPath,
                foundPassword,
                stopwatch.Elapsed,
                Interlocked.Read(ref testedCount));

            if (string.IsNullOrEmpty(foundPassword))
            {
                ConsoleTitle.ShowNotFound();
            }
            else
            {
                ConsoleTitle.ShowFound();
            }

            // 密码回传（默认开启）：找到即把 哈希+密码 POST 给服务端供他人共享；失败只提示
            if (!string.IsNullOrEmpty(foundPassword) && options.ReportOnline && onlineEnabled)
            {
                ComputeArchiveHash();
                Sync.ReportFoundPassword(options.OnlineServiceUrl, archiveHashHex, foundPassword);
            }

            // 破解后默认就地解压（仅主进程；Runner 即主进程路径，worker 不走这里）。
            // 解压失败不影响破解结果，仅附 ExtractError。
            if (options.ExtractEnabled && !string.IsNullOrEmpty(foundPassword))
            {
                string root = options.ExtractRoot
                    ?? Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
                string destination = Path.Combine(root, Options.ArchiveStem(archivePath));
                extractOutcome = ArchiveContext.Extract(
                    options.SevenZipDllPath,
                    archivePath,
                    foundPassword,
                    destination,
                    new ExtractOptions(options.ExtractOverwrite, SkipUnsafeMembers: !options.StrictMembers));

                if (extractOutcome.Error is not null)
                {
                    Ui.WriteWarning(string.Format(Resources.ExtractFailedLine, extractOutcome.Error));
                }
                else
                {
                    Ui.WriteNote(string.Format(
                        Resources.ExtractNoteSuccess, extractOutcome.FileCount, extractOutcome.Destination));
                }
            }

            // 结果文件需要 Base64 哈希；放在最后，只有确实要保存时才多读一遍文件
            if (saveResults)
            {
                ComputeArchiveHash();
            }

            return BuildOutcome(inspected: true);
        }

        private TestOutcome BuildOutcome(bool inspected)
        {
            return new TestOutcome(
                archivePath,
                inspected,
                archiveEncrypted,
                foundPassword,
                Interlocked.Read(ref testedCount),
                stopwatch.Elapsed,
                archiveHash,
                Error: null,
                Extract: extractOutcome);
        }

        /// <summary>
        /// 抢占一次"由我刷新进度"的资格。热路径上每个密码调用一次，
        /// 用无锁 CAS 而不是锁：到点后只有一个线程真去改 UI，其余立刻返回。
        /// </summary>
        private bool TryAcquireUiRefresh()
        {
            long now = Environment.TickCount64;
            long last = Volatile.Read(ref lastUiRefreshTicks);

            if (now - last < UiRefreshIntervalMilliseconds)
            {
                return false;
            }

            return Interlocked.CompareExchange(ref lastUiRefreshTicks, now, last) == last;
        }

        /// <summary>
        /// 计算压缩包哈希（惰性、幂等）：Base64 版给结果文件，Hex 版给在线服务。
        /// 分块 TransformBlock 计算并驱动进度条按字节推进（大文件不再黑屏干等）
        /// </summary>
        private void ComputeArchiveHash()
        {
            if (hashComputed)
            {
                return;
            }

            using var file = File.OpenRead(archivePath);
            HashAlgorithm.Initialize();
            long fileLength = Math.Max(1, file.Length);

            CreateProgress()
                .Start(ctx =>
                {
                    var hashTask = ctx.AddTask(Resources.AnalyzingArchiveInformation, maxValue: fileLength);

                    byte[] buffer = new byte[1024 * 1024];
                    int read;
                    while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        HashAlgorithm.TransformBlock(buffer, 0, read, null, 0);
                        hashTask.Increment(read);
                        ConsoleTitle.ShowProgress(Resources.TitleAnalyzing, hashTask.Value, hashTask.MaxValue);
                    }

                    HashAlgorithm.TransformFinalBlock([], 0, 0);
                    var hashBytes = HashAlgorithm.Hash!;
                    archiveHash = Convert.ToBase64String(hashBytes);
                    archiveHashHex = Convert.ToHexString(hashBytes).ToLowerInvariant();

                    // 空文件无字节可读，强制补满避免进度条停在起点
                    hashTask.Value = hashTask.MaxValue;
                });

            hashComputed = true;
        }

        /// <summary>
        /// GPU 模式：hashcat 负责密钥派生，候选密码由 7z.dll 最终确认。
        /// 返回 false 表示 GPU 会话失败（调用方需重置字典并回退 CPU）。
        /// </summary>
        private bool RunGpu(
            GpuHashJob job,
            HashcatInstallation installation,
            ArchiveInfo archiveInfo,
            ICandidateCursor cursor,
            ArchiveContext archiveContext)
        {
            stopwatch.Restart();

            HashcatRunResult result = default!;

            CreateProgress()
                .Start(ctx =>
                {
                    var testProgressBar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: dictionaryCount);

                    result = GpuPasswordTester.Run(
                        job,
                        installation,
                        archivePath,
                        archiveInfo,
                        cursor,
                        options.SevenZipDllPath,
                        archiveContext,
                        submitted =>
                        {
                            // 提交批次回调的频率取决于 hashcat 的热循环，没必要每次都动 UI
                            if (TryAcquireUiRefresh())
                            {
                                testProgressBar.Value = Math.Min(submitted, testProgressBar.MaxValue);
                                ConsoleTitle.ShowProgress(
                                    Resources.TestingPasswordProgress,
                                    testProgressBar.Value,
                                    testProgressBar.MaxValue);
                            }
                        });

                    // 字典确实耗尽且没找到时才拉满；失败/找到时保持真实进度
                    if (!result.Failed
                        && string.IsNullOrEmpty(result.Password)
                        && result.Submitted >= dictionaryCount)
                    {
                        testProgressBar.Value = testProgressBar.MaxValue;
                    }
                });

            stopwatch.Stop();

            if (result.Failed)
            {
                Ui.WriteWarning(string.Format(Resources.GpuSessionFailed, result.Error));
                return false;
            }

            if (!string.IsNullOrEmpty(result.Password))
            {
                foundPassword = result.Password;
            }

            Interlocked.Exchange(ref testedCount, result.Submitted);
            return true;
        }

        /// <summary>
        /// 多进程模式：主进程负责字典分发（去重/线程安全），密码逐批经管道送入
        /// N 个自身副本；每个副本加载独立的 7z.dll（独立全局锁），绕开 KDF 串行化。
        /// 进度条由主进程按 worker 回传的批测试计数推进
        /// </summary>
        private void RunMultiProcess(string dllPath, ICandidateCursor cursor, int workerCount)
        {
            stopwatch.Restart();

            CreateProgress()
                .Start(ctx =>
                {
                    var testProgressBar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: dictionaryCount);

                    MultiProcess.RunWorkers(
                        Environment.ProcessPath!,
                        dllPath,
                        archivePath,
                        cursor,
                        workerCount,
                        onTested: acked =>
                        {
                            long tested = Interlocked.Add(ref testedCount, acked);

                            // 每个 worker 每批 ACK 一次，大字典下就是每秒几百次回调：
                            // 计数照收，进度条与标题按 50ms 节流，否则 Spectre 内部锁同样被挤爆
                            if (TryAcquireUiRefresh())
                            {
                                testProgressBar.Value = Math.Min(tested, testProgressBar.MaxValue);
                                ConsoleTitle.ShowProgress(
                                    Resources.TestingPasswordProgress,
                                    testProgressBar.Value,
                                    testProgressBar.MaxValue);
                            }
                        },
                        onFound: password =>
                        {
                            foundPassword = password;
                            stopwatch.Stop();
                        });

                    // 只在真正跑完（字典耗尽）时才拉满：找到密码后剩余密码并未测试，
                    // 拉满会谎称 100%，而重定向输出下用户就是靠这个百分比判断进度
                    if (string.IsNullOrEmpty(foundPassword))
                    {
                        testProgressBar.Value = testProgressBar.MaxValue;
                    }
                });
        }

        /// <summary>
        /// 进程内并行模式：上下文池复用（非 header 加密）或按密码重开（header 加密），
        /// Parallel.For 消费字典，进度条随测试计数推进
        /// </summary>
        private void RunThreaded(string dllPath, ArchiveInfo archiveInfo, ICandidateCursor cursor, int parallelism)
        {
            var isFullyEncrypted = archiveInfo.IsHeaderEncryption;

            stopwatch.Restart();

            CreateProgress()
                .Start(ctx =>
                {
                    var testProgressBar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: dictionaryCount);

                    // 固定 parallelism 个长驻 worker 各自从游标拉取，直到耗尽或命中。
                    // 相比 Parallel.For(0, count)，这种结构不依赖预先知道总量，
                    // 未知总量的生成源（Total=null）也能跑；语义与逐迭代消费完全一致。
                    Parallel.For(0, parallelism, new ParallelOptions() { MaxDegreeOfParallelism = parallelism }, (_, state) =>
                    {
                        while (!state.IsStopped)
                        {
                            // 取词放在 try 之外：耗尽（null）直接 break，不计入已测数
                            string? password = cursor.Pop();
                            if (password is null)
                            {
                                break;
                            }

                            ArchiveContext? context = null;
                            try
                            {
                                if (!isFullyEncrypted)
                                {
                                    context = planner.RentOrCreate(dllPath, archivePath, archiveInfo);
                                }
                                else
                                {
                                    context = new ArchiveContext(dllPath, archivePath, password, archiveInfo);
                                }

                                // 快速测试目标（最小加密文件索引）由 ArchiveContext 打开归档时算好并缓存，
                                // 这里不再逐密码新建索引数组
                                if (context.TestPassword(password))
                                {
                                    foundPassword = password;
                                    stopwatch.Stop();
                                    state.Stop();
                                }
                            }
                            catch (ArchivePasswordException)
                            {
                                // 只吞"预期内的密码不匹配"（header 加密 / 全加密包在 Open 阶段校验密码）。
                                // 其余异常（7z.dll 加载失败、OOM、未知格式等）不再静默——
                                // 否则真实故障会被伪装成"未找到密码"
                            }
                            finally
                            {
                                if (!isFullyEncrypted && context != null)
                                {
                                    planner.Return(context);
                                }
                                else
                                {
                                    context?.Dispose();
                                }

                                long tested = Interlocked.Increment(ref testedCount);

                                // 进度是给人看的，用不着每个密码都刷新。单进程 ZIP AES 可达数万次/秒，
                                // 逐次改标题 + 推进度条会把锁竞争和字符串分配全塞进热路径；
                                // 50ms 一次已足够连续（Spectre 自身刷新约 10Hz）
                                if (TryAcquireUiRefresh())
                                {
                                    testProgressBar.Value = tested;
                                    ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, tested, testProgressBar.MaxValue);
                                }
                            }
                        }
                    });

                    // 只在真正跑完（字典耗尽）时才拉满：找到密码后 state.Stop() 提前退出，
                    // 剩余密码并未测试，拉满会谎称 100%
                    if (string.IsNullOrEmpty(foundPassword))
                    {
                        testProgressBar.Value = testProgressBar.MaxValue;
                    }
                });

            planner.DisposeAll();
        }

        /// <summary>
        /// 进度条统一样式（哈希计算与两处测密的列配置此前各写一份，且缩进都跑偏了）。
        /// 重定向/非终端环境下 Spectre 自动退化，测试安全。
        /// </summary>
        private static Progress CreateProgress() =>
            AnsiConsole.Progress()
                .AutoClear(true)
                .HideCompleted(true)
                .Columns([
                    new TaskDescriptionColumn(),
                    new ProgressBarColumn(),
                    new PercentageColumn(),
                    new ElapsedTimeColumn(),
                    new RemainingTimeColumn(),
                    new SpinnerColumn()
                ]);
    }
}
