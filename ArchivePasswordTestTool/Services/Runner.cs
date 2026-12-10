using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>单个压缩包的测试任务：归档路径 + 可复用的字典（生成源-only 时为 null）+ 本轮选项</summary>
    internal sealed record TestJob(string ArchivePath, PasswordDictionary? Dictionary, Options Options);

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
        ExtractOutcome? Extract = null,
        string Stage = "",
        IReadOnlyList<StageOutcome>? Stages = null,
        StageStatus Status = StageStatus.Exhausted)
    {
        public static TestOutcome Failed(string archivePath, string error) =>
            new(archivePath, false, true, null, 0, TimeSpan.Zero, string.Empty, error);
    }

    /// <summary>
    /// 单个压缩包的测试主流程（S4 回退阶梯）：打开归档 → 在线密码 stage-0 → 按 effort 走阶段表
    /// （每阶段一个游标 × 一组预算）→ 命中即止 → 输出/回传/解压。
    /// 批量循环、参数解析、结果保存与下一轮交互由 BatchRunner 负责。
    /// </summary>
    internal sealed class Runner(TestJob job)
    {
        private static readonly SHA256 HashAlgorithm = SHA256.Create();

        private readonly Options options = job.Options;
        private readonly PasswordDictionary? dictionary = job.Dictionary;
        private readonly string archivePath = job.ArchivePath;
        private readonly Planner planner = new();

        private string archiveHash = string.Empty;
        private string archiveHashHex = string.Empty;
        private bool hashComputed;
        private bool archiveEncrypted = true;

        private long testedCount;
        private string? foundPassword;
        private ExtractOutcome? extractOutcome;
        private string foundStage = string.Empty;
        private StageStatus ladderStatus = StageStatus.Exhausted;
        private IReadOnlyList<StageOutcome> stageOutcomes = [];
        private TimeSpan ladderElapsed;
        private bool gpuBelowThresholdNoted;

        private const long UiRefreshIntervalMilliseconds = 50;
        private long lastUiRefreshTicks;

        public TestOutcome Run(bool saveResults)
        {
            try
            {
                return RunCore(saveResults);
            }
            catch (Exception ex)
            {
                return TestOutcome.Failed(archivePath, ex.Message);
            }
            finally
            {
                planner.DisposeAll();
            }
        }

        private TestOutcome RunCore(bool saveResults)
        {
            bool onlineEnabled = Sync.IsConfigured(options.OnlineServiceUrl);

            // 分卷断档必须在开测前拦下：缺中间卷时 7-Zip 对每个候选都报数据错误，
            // 最终输出「未找到正确的解压密码」（退出码 0），把「包不完整」误报成「字典里没这个词」。
            IReadOnlyList<string> missingVolumes = VolumeSet.FindMissing(archivePath);
            if (missingVolumes.Count > 0)
            {
                throw new InvalidOperationException(
                    string.Format(Resources.ArchiveVolumesMissing, string.Join(", ", missingVolumes)));
            }

            // 文件被截断 / 尾卷缺失：7z 仍能 Open 但条目数为 0，会被当成 header 加密，
            // 于是每个密码都被判错。7z 的明文起始头能精确算出应有的总长度，直接比对。
            ArchiveTruncation.Result truncation = ArchiveTruncation.Inspect(archivePath);
            if (truncation.IsTruncated)
            {
                throw new InvalidOperationException(string.Format(
                    Resources.ArchiveTruncated, truncation.ExpectedBytes, truncation.ActualBytes));
            }

            // ZIP 同理：EOCD 声明的结尾落后于实际字节数，或结束记录整个消失（尾部被切掉），
            // 也会被当成 header 加密——每个密码都判错。
            ZipTruncation.Result zipTruncation = ZipTruncation.Inspect(archivePath);
            if (zipTruncation.IsTruncated)
            {
                throw new InvalidOperationException(zipTruncation.EndRecordMissing
                    ? Resources.ArchiveEndRecordMissing
                    : string.Format(Resources.ArchiveTruncated, zipTruncation.ExpectedBytes, zipTruncation.ActualBytes));
            }

            // RAR 没有「应有总长」字段，只能顺块链走：块跨过末尾即残缺。
            RarTruncation.Result rarTruncation = RarTruncation.Inspect(archivePath);
            if (rarTruncation.IsTruncated)
            {
                throw new InvalidOperationException(string.Format(Resources.ArchiveRarTruncated, rarTruncation.Offset));
            }

            using var archiveContext = new ArchiveContext(options.SevenZipDllPath, archivePath, password: null);
            var archiveInfo = archiveContext.Info;

            // 显式要求时把归档部分单独拷出来。放在加密判断之前：
            // 「这个文件里哪部分才是归档」与加不加密无关，未加密的包同样值得导出一份
            if (options.SeparateArchive)
            {
                TrySeparateArchive();
            }

            if (!archiveInfo.IsEncrypted)
            {
                archiveEncrypted = false;
                AnsiConsole.WriteLine(string.Format(Resources.ArchiveNotEncrypted, archivePath));
                if (saveResults)
                {
                    ComputeArchiveHash();
                }
                ladderStatus = StageStatus.Skipped;
                return BuildOutcome(inspected: true);
            }

            // 在线共享密码：作为独立 stage-0 最先测一次（不注入后续阶段）
            string? onlinePassword = null;
            if (options.QueryOnline)
            {
                if (onlineEnabled)
                {
                    ComputeArchiveHash();
                }
                onlinePassword = Sync.RequestOnlinePassword(options.OnlineServiceUrl, archiveHashHex);
            }

            if (archiveInfo.IsHeaderEncryption)
            {
                Ui.WriteWarning(Resources.FullyEncryptedArchiveWarning);
            }

            // 非 UTF-8 字典提示（仅字典路径）
            if (dictionary is not null)
            {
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
            }

            var stages = Ladder.Build(options, archiveInfo, dictionary, archivePath);
            if (stages.Count == 0)
            {
                throw new InvalidOperationException(Resources.NoCandidateSource);
            }

            var outcomes = new List<StageOutcome>();
            var ladderWatch = Stopwatch.StartNew();
            long totalAttempts = 0;
            bool budgetHit = false;
            bool lastTimedOut = false;
            string? error = null;

            // stage-0：在线密码
            if (!string.IsNullOrEmpty(onlinePassword))
            {
                StageOutcome online = TestOnline(onlinePassword, archiveInfo, archiveContext);
                outcomes.Add(online);
                totalAttempts += online.Attempts;
                if (online.Status == StageStatus.Found)
                {
                    foundPassword = online.Password;
                    foundStage = online.Name;
                    ladderStatus = StageStatus.Found;
                }
            }

            // 阶梯阶段
            if (foundPassword is null)
            {
                foreach (LadderStage stage in stages)
                {
                    double? remaining = null;
                    if (options.BudgetSeconds is double budget)
                    {
                        remaining = budget - ladderWatch.Elapsed.TotalSeconds;
                        if (remaining <= 0)
                        {
                            budgetHit = true;
                            break;
                        }
                    }

                    StageLimits limits = stage.Limits;
                    if (remaining is double r)
                    {
                        double seconds = limits.TimeLimit is TimeSpan t ? Math.Min(t.TotalSeconds, r) : r;
                        limits = limits with { TimeLimit = TimeSpan.FromSeconds(seconds) };
                    }

                    Ui.WriteNote(string.Format(Resources.StageStarting, stage.Name));
                    StageOutcome outcome = ExecuteStage(stage, archiveInfo, archiveContext, limits, remaining);
                    outcomes.Add(outcome);
                    totalAttempts += outcome.Attempts;

                    if (outcome.Status == StageStatus.Found)
                    {
                        foundPassword = outcome.Password;
                        foundStage = stage.Name;
                        ladderStatus = StageStatus.Found;
                        break;
                    }
                    if (outcome.Status == StageStatus.Error)
                    {
                        ladderStatus = StageStatus.Error;
                        error = string.Format(Resources.StageFailed, stage.Name);
                        foundStage = stage.Name;
                        break;
                    }
                    if (outcome.Status == StageStatus.Timeout && options.BudgetSeconds is not null)
                    {
                        budgetHit = ladderWatch.Elapsed.TotalSeconds >= options.BudgetSeconds.Value;
                        if (budgetHit)
                        {
                            break;
                        }
                    }
                    lastTimedOut = outcome.Status == StageStatus.Timeout;
                }

                if (foundPassword is null && error is null)
                {
                    ladderStatus = (budgetHit || lastTimedOut) ? StageStatus.Timeout : StageStatus.Exhausted;
                    foundStage = outcomes.Count > 0 ? outcomes[^1].Name : string.Empty;
                }
            }

            ladderWatch.Stop();
            ladderElapsed = ladderWatch.Elapsed;
            testedCount = totalAttempts;
            stageOutcomes = outcomes;

            // -Expect / -ExpectFile 校验：不一致记 PasswordMismatch，仍如实输出实际密码
            string? expect = ResolveExpect();
            if (expect is not null && foundPassword is not null
                && !string.Equals(foundPassword, expect, StringComparison.Ordinal))
            {
                ladderStatus = StageStatus.PasswordMismatch;
            }

            Ui.WriteOutcome(
                !string.IsNullOrEmpty(foundPassword),
                archivePath,
                dictionary?.DisplayPath ?? "(generated)",
                foundPassword,
                ladderWatch.Elapsed,
                testedCount);

            if (string.IsNullOrEmpty(foundPassword))
            {
                ConsoleTitle.ShowNotFound();
            }
            else
            {
                ConsoleTitle.ShowFound();
            }

            if (!string.IsNullOrEmpty(foundPassword) && options.ReportOnline && onlineEnabled)
            {
                ComputeArchiveHash();
                Sync.ReportFoundPassword(options.OnlineServiceUrl, archiveHashHex, foundPassword);
            }

            if (options.ExtractEnabled && !string.IsNullOrEmpty(foundPassword))
            {
                string root = options.ExtractRoot ?? Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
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
                    Ui.WriteNote(string.Format(Resources.ExtractNoteSuccess, extractOutcome.FileCount, extractOutcome.Destination));
                }
            }

            if (saveResults)
            {
                ComputeArchiveHash();
            }

            return BuildOutcome(inspected: true);
        }

        /// <summary>stage-0：单独测试在线密码（header 加密需按密码重开）</summary>
        private StageOutcome TestOnline(string password, ArchiveInfo info, ArchiveContext context)
        {
            var watch = Stopwatch.StartNew();
            bool ok;
            try
            {
                if (info.IsHeaderEncryption)
                {
                    using var reopened = new ArchiveContext(options.SevenZipDllPath, archivePath, password, info);
                    ok = reopened.TestPassword(password);
                }
                else
                {
                    ok = context.TestPassword(password);
                }
            }
            catch (ArchivePasswordException)
            {
                ok = false;
            }
            watch.Stop();
            return new StageOutcome("online", ok ? StageStatus.Found : StageStatus.Exhausted, 1, watch.Elapsed, ok ? password : null);
        }

        /// <summary>解析期望答案：-Expect 优先，其次 -ExpectFile 中匹配本包文件名的一行</summary>
        private string? ResolveExpect()
        {
            if (options.Expect is not null)
            {
                return options.Expect;
            }
            if (options.ExpectFile is string path && File.Exists(path))
            {
                string fileName = Path.GetFileName(archivePath);
                foreach (string line in File.ReadLines(path))
                {
                    int sep = line.IndexOfAny([' ', '\t']);
                    if (sep <= 0)
                    {
                        continue;
                    }
                    string name = line[..sep].Trim();
                    string pw = line[(sep + 1)..].Trim();
                    if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase) && pw.Length > 0)
                    {
                        return pw;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 执行一个阶段：选模式（GPU/多进程/线程）→ 跑 → 归一为 StageOutcome。
        /// GPU 失败（非到点）回退 CPU 时新建游标重跑；到点（退出码 4）记 Timeout 不回退。
        /// </summary>
        private StageOutcome ExecuteStage(LadderStage stage, ArchiveInfo info, ArchiveContext context, StageLimits limits, double? remaining)
        {
            var watch = Stopwatch.StartNew();
            long? total = stage.Total;
            long countForPlan = total ?? long.MaxValue;

            using var cts = new CancellationTokenSource();
            if (limits.TimeLimit is TimeSpan tl)
            {
                cts.CancelAfter(tl);
            }

            // 剩余预算 < 30s 不启 GPU（预热会吃光预算）
            bool gpuAllowed = !options.NoGpu && (remaining is null || remaining >= 30);
            bool gpuEligible = gpuAllowed && Planner.GpuWouldBeUsed(info, countForPlan);
            GpuHashJob job = default!;
            HashcatInstallation installation = default!;
            string gpuReason = string.Empty;
            bool gpuReady = false;

            if (gpuEligible)
            {
                gpuReady = GpuPasswordTester.TryPrepare(options, archivePath, info, out job, out installation, out gpuReason);
            }
            // 格式可加速但字典低于阈值：整包只提示一次，避免用户误以为 GPU 坏了
            if (!options.NoGpu && GpuPasswordTester.IsCandidateFormat(info)
                && countForPlan < Planner.GpuMinPasswordsFor(info) && !gpuBelowThresholdNoted)
            {
                Ui.WriteNote(string.Format(Resources.GpuBelowThreshold, countForPlan, Planner.GpuMinPasswordsFor(info)));
                gpuBelowThresholdNoted = true;
            }
            if (!gpuReady && !options.NoGpu && GpuPasswordTester.IsCandidateFormat(info) && !string.IsNullOrEmpty(gpuReason))
            {
                Ui.WriteNote(gpuReason);
            }

            var (mode, workerCount, threadParallelism, _) = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady);

            using ICandidateCursor cursor = stage.Factory();
            string? found = null;
            long tested = 0;
            bool timedOut = false;
            bool failed = false;

            if (mode == ExecutionMode.Gpu)
            {
                int? runtime = limits.TimeLimit is TimeSpan t ? (int)Math.Max(1, Math.Ceiling(t.TotalSeconds)) : null;
                HashcatRunResult result = RunGpu(job, installation, info, cursor, context, total, runtime);
                found = result.Password;
                tested = result.Submitted;
                timedOut = result.TimedOut;
                failed = result.Failed;

                if (failed)
                {
                    Ui.WriteWarning(string.Format(Resources.GpuSessionFailed, result.Error));
                    using ICandidateCursor cpuCursor = stage.Factory();
                    var cpuPlan = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady: false);
                    if (cpuPlan.Mode == ExecutionMode.MultiProcess)
                    {
                        (found, tested, timedOut) = RunMultiProcess(cpuCursor, total, cpuPlan.WorkerCount, cts.Token);
                    }
                    else
                    {
                        (found, tested, timedOut) = RunThreaded(info, cpuCursor, total, cpuPlan.ThreadParallelism, cts.Token);
                    }
                    failed = false;
                }
            }
            else if (mode == ExecutionMode.MultiProcess)
            {
                (found, tested, timedOut) = RunMultiProcess(cursor, total, workerCount, cts.Token);
            }
            else
            {
                (found, tested, timedOut) = RunThreaded(info, cursor, total, threadParallelism, cts.Token);
            }

            watch.Stop();
            StageStatus status = found is not null ? StageStatus.Found
                : failed ? StageStatus.Error
                : timedOut ? StageStatus.Timeout
                : StageStatus.Exhausted;
            return new StageOutcome(stage.Name, status, tested, watch.Elapsed, found);
        }

        /// <summary>
        /// 把归档数据单独拷成 <c>&lt;名称&gt;[clean]&lt;扩展名&gt;</c>（<c>-SeparateArchive</c>）。
        /// <para>
        /// 三种情形明确拒绝而不是尽力而为：分卷（多个文件拼成的流，切出单文件既不符合格式也不符合预期）、
        /// 终点算不出来（该格式尾部无法从结构上确认）、本来就没有夹带数据（写一份等大副本纯属浪费磁盘）。
        /// </para>
        /// </summary>
        private void TrySeparateArchive()
        {
            try
            {
                if (VolumeSet.EnumerateSequence(archivePath).Count > 1)
                {
                    Ui.WriteWarning(Resources.SeparateArchiveMultiVolume);
                    return;
                }

                if (!ArchiveExtent.TryGet(archivePath, out long start, out long end))
                {
                    Ui.WriteWarning(Resources.SeparateArchiveUnknownEnd);
                    return;
                }

                long length = new FileInfo(archivePath).Length;
                if (start == 0 && end >= length)
                {
                    Ui.WriteWarning(Resources.SeparateArchiveNotNeeded);
                    return;
                }

                string target = ArchiveExtent.BuildTargetPath(archivePath);
                ArchiveExtent.Write(archivePath, start, end, target);
                Ui.WriteNote(string.Format(Resources.SeparateArchiveWritten, target));
            }
            catch (Exception ex)
            {
                Ui.WriteWarning(string.Format(Resources.SeparateArchiveFailed, ex.Message));
            }
        }

        private TestOutcome BuildOutcome(bool inspected)
        {
            return new TestOutcome(
                archivePath,
                inspected,
                archiveEncrypted,
                foundPassword,
                testedCount,
                ladderElapsed,
                archiveHash,
                Error: null,
                Extract: extractOutcome,
                Stage: foundStage,
                Stages: stageOutcomes,
                Status: ladderStatus);
        }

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

        private void ComputeArchiveHash()
        {
            if (hashComputed)
            {
                return;
            }

            using var file = File.OpenRead(archivePath);
            HashAlgorithm.Initialize();
            long fileLength = Math.Max(1, file.Length);

            CreateProgress().Start(ctx =>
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
                hashTask.Value = hashTask.MaxValue;
            });

            hashComputed = true;
        }

        /// <summary>GPU 模式：hashcat 派生密钥，7z.dll 最终确认。返回结果含 TimedOut（退出码 4）。</summary>
        private HashcatRunResult RunGpu(
            GpuHashJob job, HashcatInstallation installation, ArchiveInfo info,
            ICandidateCursor cursor, ArchiveContext context, long? total, int? runtimeSeconds)
        {
            HashcatRunResult result = default!;
            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = GpuPasswordTester.Run(job, installation, archivePath, info, cursor,
                    options.SevenZipDllPath, context,
                    submitted =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(submitted, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    runtimeSeconds);

                if (!result.Failed && string.IsNullOrEmpty(result.Password) && total is long tt && result.Submitted >= tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });
            return result;
        }

        /// <summary>多进程模式：主进程分发，worker 测密。外部 token 到点停止派发（软超时）。</summary>
        private (string? Found, long Tested, bool TimedOut) RunMultiProcess(
            ICandidateCursor cursor, long? total, int workerCount, CancellationToken token)
        {
            long tested = 0;
            string? found = null;

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                MultiProcess.RunWorkers(Environment.ProcessPath!, options.SevenZipDllPath, archivePath, cursor, workerCount,
                    onTested: acked =>
                    {
                        long current = Interlocked.Add(ref tested, acked);
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(current, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    onFound: password => found = password,
                    externalToken: token);

                if (found is null && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });

            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null);
        }

        /// <summary>进程内并行：固定 worker 拉取游标，token 到点或耗尽即止。</summary>
        private (string? Found, long Tested, bool TimedOut) RunThreaded(
            ArchiveInfo info, ICandidateCursor cursor, long? total, int parallelism, CancellationToken token)
        {
            bool isFullyEncrypted = info.IsHeaderEncryption;
            long tested = 0;
            string? found = null;

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                Parallel.For(0, parallelism, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, (_, state) =>
                {
                    while (!state.IsStopped)
                    {
                        if (token.IsCancellationRequested)
                        {
                            state.Stop();
                            break;
                        }

                        string? password = cursor.Pop();
                        if (password is null)
                        {
                            break;
                        }

                        ArchiveContext? context = null;
                        try
                        {
                            context = isFullyEncrypted
                                ? new ArchiveContext(options.SevenZipDllPath, archivePath, password, info)
                                : planner.RentOrCreate(options.SevenZipDllPath, archivePath, info);

                            if (context.TestPassword(password))
                            {
                                found = password;
                                state.Stop();
                            }
                        }
                        catch (ArchivePasswordException)
                        {
                            // 预期内的密码不匹配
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

                            long current = Interlocked.Increment(ref tested);
                            if (TryAcquireUiRefresh() && total is long t)
                            {
                                bar.Value = Math.Min(current, t);
                                ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, current, bar.MaxValue);
                            }
                        }
                    }
                });

                if (found is null && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });

            planner.DisposeAll();
            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null);
        }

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