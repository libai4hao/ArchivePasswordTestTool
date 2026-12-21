using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 单次后端执行的归一结果。<see cref="Tested"/> 始终是「本次后端实际执行的物理尝试数」，
    /// 回退重跑重复测过的候选也照样累加（与《USER_GUIDE》的“已测试是尝试数，不是去重后数量”一致）。
    /// </summary>
    internal readonly record struct BackendRun(
        string? Found, long Tested, bool TimedOut, string Engine, MultiProcessStats? Stats = null);

    /// <summary>
    /// 单阶段候选执行编排：按 <see cref="ExecutionRouter"/> 的路由选择快筛 / GPU / 多进程 / 线程后端，
    /// 并归一为 <see cref="StageOutcome"/>。执行期一次性状态（快筛提示、hashcat 导出缓存、GPU 提示）
    /// 在本实例生命周期内只触发一次；流程编排、续跑、结果与解压仍由外层负责。
    /// 各执行后端的实现在 <c>Services/Execution/</c>，进度呈现由 <see cref="IStageProgress"/> 注入。
    /// </summary>
    internal sealed class CandidateExecutionService : IDisposable
    {
        private readonly Options options;
        private readonly PasswordDictionary? dictionary;
        private readonly string archivePath;
        private readonly IPasswordProbe? fastProbe;
        private readonly Planner planner = new();
        private readonly IStageProgress progress;
        private readonly GpuDownloadConsentFlow gpuConsent = new();
        private readonly GpuExportResolver exportResolver;
        private readonly FastFilterStageRunner fastFilterRunner;
        private readonly GpuStageRunner gpuRunner;
        private readonly CpuStageRunner cpuRunner;

        private bool hashcatUnavailableNoted;
        private bool gpuBelowThresholdNoted;

        public CandidateExecutionService(Options options, PasswordDictionary? dictionary, string archivePath, IPasswordProbe? fastProbe)
            : this(options, dictionary, archivePath, fastProbe, new SpectreStageProgress())
        {
        }

        internal CandidateExecutionService(
            Options options,
            PasswordDictionary? dictionary,
            string archivePath,
            IPasswordProbe? fastProbe,
            IStageProgress progress)
        {
            this.options = options;
            this.dictionary = dictionary;
            this.archivePath = archivePath;
            this.fastProbe = fastProbe;
            this.progress = progress;

            var verifier = new CandidateVerifier(options, planner, archivePath);
            exportResolver = new GpuExportResolver(archivePath);
            fastFilterRunner = new FastFilterStageRunner(verifier);
            gpuRunner = new GpuStageRunner(options, dictionary, verifier, progress);
            cpuRunner = new CpuStageRunner(options, planner, archivePath, progress);
        }

        public void Dispose() => planner.DisposeAll();

        /// <summary>
        /// 执行一个阶段：选模式（GPU/多进程/线程）→ 跑 → 归一为 StageOutcome。
        /// GPU 仅对「原样字典」与「掩码」阶段启用；默认快筛优先，-UseHashcat 时字典阶段 GPU 先于快筛。
        /// GPU 仅「到点」（调用方 CancellationToken 触发）记 Timeout；退出码 4（显存/运行错误）与
        /// 不可用/复核失败一律回退 CPU；是否下载 hashcat 只由 GpuDownloadConsentFlow 按规则决定。
        /// </summary>
        public StageOutcome ExecuteStage(LadderStage stage, ArchiveInfo info, ArchiveContext context, StageLimits limits, double? remaining)
        {
            var watch = Stopwatch.StartNew();
            long? total = stage.Total;
            long countForPlan = total ?? long.MaxValue;
            long attempts = 0;

            bool wordlistStage = stage.FastFilterEligible && stage.Mask is null;
            bool maskStage = stage.Mask is not null;
            bool gpuBudgetOk = ResourceLimits.GpuBudgetAllows(remaining);
            bool singleSourceDictionary = dictionary is { Sources.Count: 1 };
            bool gpuThresholdMet = wordlistStage
                ? singleSourceDictionary && Planner.GpuWouldBeUsed(info, dictionary!.WordCount)
                : maskStage && stage.Total is long keyspace && Planner.GpuWouldBeUsed(info, keyspace);

            StageRouting routing = ExecutionRouter.DecideStage(
                options.UseHashcat,
                options.HashcatDisabled,
                gpuBudgetOk,
                wordlistStage,
                maskStage,
                singleSourceDictionary,
                gpuThresholdMet);

            // 快筛：只替换「原样字典」这一级（FastFilterEligible）。
            // 命中者一律交 7-Zip 权威确认，签名匹配本身从不作为「找到密码」的依据；
            // 全被签名否决时默认就此停止（不付整份字典的解密代价），但结论必须标成
            // 「不确定」（ExhaustedBySignature），不能与真正逐条解过的 Exhausted 混为一谈；
            // 要彻底复核时加 -FallbackFullDecode。
            // -UseHashcat 时 GPU 先于快筛：这一级不走快筛，直接交给 hashcat。
            long fastFilterTested = 0;
            bool fastFilterFallback = false;
            if (ExecutionRouter.ShouldRunFastFilter(fastProbe is not null, stage.FastFilterEligible, routing.SkipFastFilter))
            {
                FastFilterStageRunner.FastFilterRunResult fastRun = fastFilterRunner.Run(stage, info, fastProbe!, total, progress);
                fastFilterTested = fastRun.Tested;
                if (fastRun.Found is not null)
                {
                    watch.Stop();
                    return new StageOutcome(stage.Name, StageStatus.Found, fastRun.Tested, watch.Elapsed, fastRun.Found, "fastfilter",
                        stage.StageId, stage.InputFingerprint,
                        FastFilterTested: fastRun.Tested, FullDecodeTested: fastRun.Confirmed);
                }

                if (!options.FallbackFullDecode)
                {
                    watch.Stop();
                    Ui.WriteWarning(Resources.FastFilterExhausted);
                    return new StageOutcome(stage.Name, StageStatus.ExhaustedBySignature, fastRun.Tested, watch.Elapsed, null, "fastfilter",
                        stage.StageId, stage.InputFingerprint,
                        FastFilterTested: fastRun.Tested, FullDecodeTested: fastRun.Confirmed);
                }

                Ui.WriteNote(Resources.FastFilterFallback);
                attempts = fastRun.Tested;
                fastFilterFallback = true;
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

            if (routing.GpuCandidate)
            {
                export = exportResolver.Resolve(info);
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
                    allowDownload = gpuConsent.DecideGpuDownload(routing.ExplicitGpu, out gpuReason);
                    gpuReady = HashcatInstallLocator.Locate().Success || allowDownload;
                    if (!gpuReady && string.IsNullOrEmpty(gpuReason))
                    {
                        gpuReason = Resources.HashcatNotInstalled;
                    }
                }
            }

            // 格式可加速但字典低于阈值：整包只提示一次，避免用户误以为 GPU 坏了
            // （掩码阶段不比「字典行数」，不打印这句话，否则会把键空间说成字典）
            if (!options.HashcatDisabled && wordlistStage && !routing.ExplicitGpu
                && singleSourceDictionary && FormatCapabilities.For(info.Type).SupportsHashcatExport && dictionary is not null
                && dictionary.WordCount < Planner.GpuMinPasswordsFor(info) && !gpuBelowThresholdNoted)
            {
                Ui.WriteNote(string.Format(Resources.GpuBelowThreshold, dictionary.WordCount, Planner.GpuMinPasswordsFor(info)));
                gpuBelowThresholdNoted = true;
            }

            if (!gpuReady && routing.GpuCandidate && !string.IsNullOrEmpty(gpuReason) && !hashcatUnavailableNoted)
            {
                Ui.WriteNote(gpuReason);
                hashcatUnavailableNoted = true;
            }

            var (mode, workerCount, threadParallelism, _) = planner.Plan(
                options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady, routing.ExplicitGpu);

            using ICandidateCursor cursor = stage.Factory();
            string? found = null;
            bool timedOut = false;
            string engine = "threads";
            MultiProcessStats mpStats = MultiProcessStats.Empty;

            if (mode == ExecutionMode.Gpu && export is not null)
            {
                HashcatSessionResult result = stage.Mask is MaskSpec mask
                    ? gpuRunner.RunMask(export, info, mask, context, total, cts.Token, allowDownload)
                    : gpuRunner.RunDictionary(export, info, context, total, cts.Token, allowDownload);

                BackendRun gpuRun = ResolveGpuRun(result, () =>
                {
                    Ui.WriteWarning(string.Format(Resources.HashcatFailedFallback, result.Error ?? Resources.HashcatFailedGeneric));
                    using ICandidateCursor cpuCursor = stage.Factory();
                    var cpuPlan = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady: false);
                    if (ExecutionRouter.ResolveCpuBackend(cpuPlan.Mode == ExecutionMode.MultiProcess) == CpuBackend.WorkerProcesses)
                    {
                        var (cpuFound, cpuTested, cpuTimedOut, cpuStats) = cpuRunner.RunMultiProcess(
                            cpuCursor, total, cpuPlan.WorkerCount, cts.Token);
                        return new BackendRun(cpuFound, cpuTested, cpuTimedOut, "multiprocess", cpuStats);
                    }

                    var (threadFound, threadTested, threadTimedOut, _) = cpuRunner.RunThreaded(
                        info, cpuCursor, total, cpuPlan.ThreadParallelism, cts.Token);
                    return new BackendRun(threadFound, threadTested, threadTimedOut, "threads");
                });

                found = gpuRun.Found;
                attempts += gpuRun.Tested;
                timedOut = gpuRun.TimedOut;
                engine = gpuRun.Engine;
                mpStats = gpuRun.Stats ?? MultiProcessStats.Empty;
            }
            else if (mode == ExecutionMode.MultiProcess)
            {
                var (mpFound, mpTested, mpTimedOut, mpRunStats) = cpuRunner.RunMultiProcess(
                    cursor, total, workerCount, cts.Token);
                found = mpFound;
                attempts += mpTested;
                timedOut = mpTimedOut;
                mpStats = mpRunStats;
                engine = "multiprocess";
            }
            else
            {
                var (threadFound, threadTested, threadTimedOut, _) = cpuRunner.RunThreaded(
                    info, cursor, total, threadParallelism, cts.Token);
                found = threadFound;
                attempts += threadTested;
                timedOut = threadTimedOut;
                engine = "threads";
            }

            watch.Stop();
            StageStatus status = ExecutionRouter.ResolveStageStatus(found is not null, timedOut);
            return new StageOutcome(stage.Name, status, attempts, watch.Elapsed, found, engine,
                stage.StageId, stage.InputFingerprint, mpStats.WorkerFailures, mpStats.RequeuedBatches, mpStats.RequeuedPasswords,
                FastFilterTested: fastFilterTested,
                FullDecodeTested: fastFilterFallback ? attempts - fastFilterTested : 0,
                FastFilterFallback: fastFilterFallback);
        }

        /// <summary>
        /// GPU 尝试与 CPU 回退的统一归并：尝试数按「物理尝试次数」累加，
        /// GPU 已执行一部分后失败回退时保留 GPU 的计数（不覆盖），再叠加 CPU 重跑的计数。
        /// 超时（调用方取消）不回退 CPU；命中复核失败/不可用/运行失败才回退。
        /// </summary>
        internal static BackendRun ResolveGpuRun(HashcatSessionResult result, Func<BackendRun> runCpuFallback)
        {
            if (result.Attempt == HashcatAttempt.TimedOut)
            {
                return new BackendRun(result.Password, result.Tested, true, "gpu");
            }

            if (result.Attempt is HashcatAttempt.Failed or HashcatAttempt.Unavailable)
            {
                BackendRun cpu = runCpuFallback();
                return cpu with { Tested = result.Tested + cpu.Tested };
            }

            return new BackendRun(result.Password, result.Tested, false, "gpu");
        }
    }
}