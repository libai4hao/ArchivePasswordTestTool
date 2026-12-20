using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 单阶段候选执行：按 Planner 选择 FastFilter / GPU / 多进程 / 线程，并归一为 StageOutcome。
    /// 只负责执行与执行期的一次性状态（快筛探针、hashcat 导出、GPU 提示与进度节流），
    /// 流程编排、续跑、结果与解压仍由外层负责。
    /// </summary>
    internal sealed class CandidateExecutionService : IDisposable
    {
        private readonly Options options;
        private readonly PasswordDictionary? dictionary;
        private readonly string archivePath;
        private readonly IPasswordProbe? fastProbe;
        private readonly Planner planner = new();

        private bool fastFilterNoted;
        private HashcatExport? hashcatExport;
        private bool hashcatExportResolved;
        private bool hashcatUnavailableNoted;
        private bool gpuOfferAsked;
        private bool gpuBelowThresholdNoted;

        private const long UiRefreshIntervalMilliseconds = 50;
        private long lastUiRefreshTicks;

        public CandidateExecutionService(Options options, PasswordDictionary? dictionary, string archivePath, IPasswordProbe? fastProbe)
        {
            this.options = options;
            this.dictionary = dictionary;
            this.archivePath = archivePath;
            this.fastProbe = fastProbe;
        }

        public void Dispose() => planner.DisposeAll();

        /// <summary>
        /// 执行一个阶段：选模式（GPU/多进程/线程）→ 跑 → 归一为 StageOutcome。
        /// GPU 仅对「原样字典」与「掩码」阶段启用；默认快筛优先，-UseHashcat 时字典阶段 GPU 先于快筛。
        /// GPU 仅「到点」（调用方 CancellationToken 触发）记 Timeout；退出码 4（显存/运行错误）与
        /// 不可用/复核失败一律回退 CPU；是否下载 hashcat 只由本方法按规则决定（重定向/CI 绝不下载）。
        /// </summary>
        public StageOutcome ExecuteStage(LadderStage stage, ArchiveInfo info, ArchiveContext context, StageLimits limits, double? remaining)
        {
            var watch = Stopwatch.StartNew();
            long? total = stage.Total;
            long countForPlan = total ?? long.MaxValue;
            long testedOffset = 0;

            bool wordlistStage = stage.FastFilterEligible && stage.Mask is null;
            bool maskStage = stage.Mask is not null;
            bool explicitGpu = options.UseHashcat && !options.HashcatDisabled;

            bool gpuBudgetOk = remaining is null || remaining >= 30;
            bool singleSourceDictionary = dictionary is { Sources.Count: 1 };
            bool gpuThresholdMet = wordlistStage
                ? singleSourceDictionary && Planner.GpuWouldBeUsed(info, dictionary!.WordCount)
                : maskStage && stage.Total is long keyspace && Planner.GpuWouldBeUsed(info, keyspace);
            bool gpuCandidate = !options.HashcatDisabled
                && gpuBudgetOk
                && Planner.IsGpuStageEligible(wordlistStage, maskStage, singleSourceDictionary, explicitGpu, gpuThresholdMet);

            // 快筛：只替换「原样字典」这一级（FastFilterEligible）。
            // 命中者一律交 7-Zip 权威确认，签名匹配本身从不作为「找到密码」的依据；
            // 全被签名否决时默认就此认定字典里没有（与上游同口径，理由是完整复核要付
            // 整个字典的解密代价），要彻底复核时加 -FallbackFullDecode。
            // -UseHashcat 时 GPU 先于快筛：这一级不走快筛，直接交给 hashcat。
            bool skipFastFilter = explicitGpu && gpuCandidate && wordlistStage;
            if (fastProbe is not null && stage.FastFilterEligible && !skipFastFilter)
            {
                (string? fastFound, long fastTested) = RunFastFilter(stage, info, fastProbe, total);
                if (fastFound is not null)
                {
                    watch.Stop();
                    return new StageOutcome(stage.Name, StageStatus.Found, fastTested, watch.Elapsed, fastFound, "fastfilter", stage.StageId, stage.InputFingerprint);
                }

                if (!options.FallbackFullDecode)
                {
                    watch.Stop();
                    Ui.WriteWarning(Resources.FastFilterExhausted);
                    return new StageOutcome(stage.Name, StageStatus.Exhausted, fastTested, watch.Elapsed, null, "fastfilter", stage.StageId, stage.InputFingerprint);
                }

                Ui.WriteNote(Resources.FastFilterFallback);
                testedOffset = fastTested;
            }

            using var cts = new CancellationTokenSource();
            if (limits.TimeLimit is TimeSpan tl)
            {
                cts.CancelAfter(tl);
            }

            HashcatExport? export = null;
            bool gpuReady = false;
            bool allowDownload = false;
            string gpuReason = string.Empty;

            if (gpuCandidate)
            {
                export = ResolveHashcatExport(info);
                if (!export.IsSupported)
                {
                    if (!hashcatUnavailableNoted)
                    {
                        Ui.WriteNote(string.Format(Resources.HashcatExplicitUnavailable, export.Detail ?? export.Reason.ToString()));
                        hashcatUnavailableNoted = true;
                    }
                }
                else
                {
                    allowDownload = DecideGpuDownload(explicitGpu, out gpuReason);
                    gpuReady = HashcatInstallLocator.Locate().Success || allowDownload;
                    if (!gpuReady && string.IsNullOrEmpty(gpuReason))
                    {
                        gpuReason = Resources.HashcatNotInstalled;
                    }
                }
            }

            // 格式可加速但字典低于阈值：整包只提示一次，避免用户误以为 GPU 坏了
            // （掩码阶段不比「字典行数」，不打印这句话，否则会把键空间说成字典）
            if (!options.HashcatDisabled && wordlistStage && !explicitGpu
                && singleSourceDictionary && IsHashcatFormat(info) && dictionary is not null
                && dictionary.WordCount < Planner.GpuMinPasswordsFor(info) && !gpuBelowThresholdNoted)
            {
                Ui.WriteNote(string.Format(Resources.GpuBelowThreshold, dictionary.WordCount, Planner.GpuMinPasswordsFor(info)));
                gpuBelowThresholdNoted = true;
            }

            if (!gpuReady && gpuCandidate && !string.IsNullOrEmpty(gpuReason) && !hashcatUnavailableNoted)
            {
                Ui.WriteNote(gpuReason);
                hashcatUnavailableNoted = true;
            }

            var (mode, workerCount, threadParallelism, _) = planner.Plan(
                options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady, explicitGpu);

            using ICandidateCursor cursor = stage.Factory();
            string? found = null;
            long tested = 0;
            bool timedOut = false;
            bool failed = false;
            string engine = "threads";

            if (mode == ExecutionMode.Gpu && export is not null)
            {
                HashcatSessionResult result = stage.Mask is MaskSpec mask
                    ? RunGpuMask(export, info, mask, context, total, cts.Token, allowDownload)
                    : RunGpu(export, info, context, total, cts.Token, allowDownload);

                found = result.Password;
                tested = result.Tested;
                engine = "gpu";

                if (result.Attempt == HashcatAttempt.TimedOut)
                {
                    timedOut = true;
                }
                else if (result.Attempt is HashcatAttempt.Failed or HashcatAttempt.Unavailable)
                {
                    Ui.WriteWarning(string.Format(Resources.HashcatFailedFallback, result.Error ?? Resources.HashcatFailedGeneric));
                    using ICandidateCursor cpuCursor = stage.Factory();
                    var cpuPlan = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady: false);
                    if (cpuPlan.Mode == ExecutionMode.MultiProcess)
                    {
                        (found, tested, timedOut) = RunMultiProcess(cpuCursor, total, cpuPlan.WorkerCount, cts.Token);
                        engine = "multiprocess";
                    }
                    else
                    {
                        (found, tested, timedOut) = RunThreaded(info, cpuCursor, total, cpuPlan.ThreadParallelism, cts.Token);
                        engine = "threads";
                    }
                }
            }
            else if (mode == ExecutionMode.MultiProcess)
            {
                (found, tested, timedOut) = RunMultiProcess(cursor, total, workerCount, cts.Token);
                engine = "multiprocess";
            }
            else
            {
                (found, tested, timedOut) = RunThreaded(info, cursor, total, threadParallelism, cts.Token);
                engine = "threads";
            }

            watch.Stop();
            StageStatus status = found is not null ? StageStatus.Found
                : failed ? StageStatus.Error
                : timedOut ? StageStatus.Timeout
                : StageStatus.Exhausted;
            return new StageOutcome(stage.Name, status, tested + testedOffset, watch.Elapsed, found, engine, stage.StageId, stage.InputFingerprint);
        }

        /// <summary>归档能否走 hashcat 导出（8 模式格式集；是否真有可验证流由导出器判定）</summary>
        private static bool IsHashcatFormat(ArchiveInfo info) =>
            info.Type == SevenZipGuids.CLSID_CFormat7z
            || info.Type == SevenZipGuids.CLSID_CFormatZip
            || info.Type == SevenZipGuids.CLSID_CFormatRar
            || info.Type == SevenZipGuids.CLSID_CFormatRar5;

        /// <summary>
        /// 是否允许本次运行下载 hashcat，以及决定是否弹一次下载提议。
        /// 规则：-UseHashcat 显式允许；已定位到可用 hashcat 不弹新提议；仅「尚无可用 hashcat
        /// （NotInstalled）+ 交互终端 + 有硬件显卡 + 进程内尚未回答过」才弹一次（默认 N）；
        /// 输入/输出重定向与 CI 绝不下载。旧手动版本过旧/缺模式不自动提议（可见报错后回退 CPU）。
        /// </summary>
        private bool DecideGpuDownload(bool explicitGpu, out string reason)
        {
            reason = string.Empty;
            HashcatLocateResult located = HashcatInstallLocator.Locate();
            if (located.Success)
            {
                return false;
            }

            if (explicitGpu)
            {
                // 显式 -UseHashcat：允许走安装器（下载失败时由后端返回可见原因）
                return true;
            }

            if (located.Status == HashcatLocateStatus.NotInstalled
                && !gpuOfferAsked
                && !HashcatDownloadConsent.Answered
                && IsInteractiveTerminal())
            {
                gpuOfferAsked = true;
                HashcatDeviceInfo device = SafeDetectDevice();
                if (device.HasHardwareAdapter)
                {
                    Ui.WriteNote(string.Format(Resources.HashcatOfferDetail, device.Name));
                    bool approved = InteractivePrompts.ConfirmSingleKey(Resources.HashcatOfferPrompt, defaultYes: false);
                    HashcatDownloadConsent.Record(approved);
                }
            }

            if (HashcatDownloadConsent.Approved)
            {
                return true;
            }

            reason = located.Error ?? Resources.HashcatNotInstalled;
            return false;
        }

        private static bool IsInteractiveTerminal() =>
            !Console.IsInputRedirected
            && !Console.IsOutputRedirected
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

        private static HashcatDeviceInfo SafeDetectDevice()
        {
            try
            {
                return HashcatDeviceProbe.Detect();
            }
            catch (Exception)
            {
                return HashcatDeviceInfo.None;
            }
        }

        private HashcatExport ResolveHashcatExport(ArchiveInfo info)
        {
            if (!hashcatExportResolved)
            {
                hashcatExportResolved = true;
                try
                {
                    hashcatExport = HashcatExporter.TryExport(VolumeSet.CollectPaths(archivePath), info);
                }
                catch (Exception ex)
                {
                    hashcatExport = HashcatExport.Unsupported(HashcatUnsupportedReason.StructureUnreadable, ex.Message);
                }
            }

            return hashcatExport!;
        }

        /// <summary>命中候选的权威复核：普通加密直接复用上下文；header 加密必须按候选重开上下文。</summary>
        private Func<string, bool> CreateConfirm(ArchiveInfo info, ArchiveContext context)
        {
            return candidate =>
            {
                if (!info.IsHeaderEncryption)
                {
                    return context.TestPassword(candidate);
                }

                try
                {
                    using var fresh = new ArchiveContext(options.SevenZipDllPath, archivePath, candidate, info);
                    return fresh.TestPassword(candidate);
                }
                catch (ArchivePasswordException)
                {
                    return false;
                }
            };
        }
        /// <summary>
        /// 快筛整个「原样字典」阶段：逐候选只做格式签名判定（ZipCrypto 档是解 12 字节头 +
        /// 16 字节明文比对魔数），通过的候选再逐个交 7-Zip 完整解包确认。
        /// <para>
        /// 与完整测密共用同一份游标：被判错的密码不会在后续步骤重测，因此这里的
        /// 「已测条数」包含签名否决的那些（它们确实被测试过，只是用了更便宜的判据）。
        /// </para>
        /// <para>
        /// 单轮最多收集 <c>FastFilter.MaxCandidates</c> 个候选（防止筛选逻辑本身出 bug 时
        /// 把整个字典都变成待确认候选）；候选被判否后继续扫剩余部分，直到字典真的扫完。
        /// </para>
        /// </summary>
        private (string? Found, long Tested) RunFastFilter(
            LadderStage stage, ArchiveInfo info, IPasswordProbe probe, long? total)
        {
            if (!fastFilterNoted)
            {
                // 说明「为什么这次跑得快」：用户看到「已测试 2500000 / 2 秒」时需要一句解释，
                // 否则会怀疑程序没真测
                Ui.WriteNote(string.Format(Resources.FastFilterStarting, probe.ContentFormat));
                fastFilterNoted = true;
            }

            // 快筛是纯 CPU 的密钥派生，SMT 有效：用逻辑核数（与上游实测一致），
            // 仍受 APTT_PARALLELISM 总并发上限约束
            int parallelism = ParallelismLimit.Apply(Math.Max(1, Environment.ProcessorCount));
            long tested = 0;
            string? found = null;

            using ICandidateCursor cursor = stage.Factory();
            ProgressFactory.Create().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                while (found is null)
                {
                    FastFilterResult result = FastFilter.Run(probe, cursor, parallelism, delta =>
                    {
                        long current = Interlocked.Add(ref tested, delta);

                        // 与完整测密同一套节流：回调来自多个工作线程，界面按固定节奏刷新
                        if (TryAcquireUiRefresh())
                        {
                            bar.Value = Math.Min(current, bar.MaxValue);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, current, bar.MaxValue);
                        }
                    });

                    // 超长/非 ASCII 密码走不了快速路径，与命中候选一起交给 7-Zip 权威确认
                    foreach (string candidate in result.Candidates
                        .Concat(result.Unsupported)
                        .Distinct(StringComparer.Ordinal))
                    {
                        if (ConfirmCandidate(info, candidate))
                        {
                            found = candidate;
                            break;
                        }
                    }

                    if (found is null && result.Completed)
                    {
                        bar.Value = bar.MaxValue;
                        break;
                    }
                }
            });

            return (found, Interlocked.Read(ref tested));
        }

        /// <summary>用一次真实的 7-Zip 解包确认候选（探针只覆盖非 header 加密的包）</summary>
        private bool ConfirmCandidate(ArchiveInfo info, string candidate)
        {
            ArchiveContext? context = null;
            try
            {
                context = planner.RentOrCreate(options.SevenZipDllPath, archivePath, info);
                return context.TestPassword(candidate);
            }
            catch (ArchivePasswordException)
            {
                return false;
            }
            finally
            {
                if (context is not null)
                {
                    planner.Return(context);
                }
            }
        }

        /// <summary>GPU 字典模式：hashcat 派生密钥，7z.dll 最终确认。</summary>
        private HashcatSessionResult RunGpu(
            HashcatExport export, ArchiveInfo info, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            string dictionaryPath = Path.GetFullPath(dictionary!.Sources[0].Path);
            Func<string, bool> confirm = CreateConfirm(info, context);

            ProgressFactory.Create().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = HashcatBackend.RunDictionary(
                    options.SevenZipDllPath,
                    export,
                    dictionaryPath,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(guessed.Done, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    token);

                if ((result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted) && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });
            return result;
        }

        /// <summary>GPU 掩码模式：hashcat -a 3 生成候选（透传 -Charset1..4 → -1..-4），7z.dll 最终确认。</summary>
        private HashcatSessionResult RunGpuMask(
            HashcatExport export, ArchiveInfo info, MaskSpec mask, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            Func<string, bool> confirm = CreateConfirm(info, context);

            ProgressFactory.Create().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = HashcatBackend.RunMask(
                    options.SevenZipDllPath,
                    export,
                    mask.Mask,
                    mask.CustomSets,
                    total ?? 0,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(guessed.Done, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    token);

                if ((result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted) && total is long tt)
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

            ProgressFactory.Create().Start(ctx =>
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

            ProgressFactory.Create().Start(ctx =>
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
    }
}
