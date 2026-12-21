using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;

namespace ArchivePasswordTestTool
{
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
            long testedOffset = 0;

            bool wordlistStage = stage.FastFilterEligible && stage.Mask is null;
            bool maskStage = stage.Mask is not null;
            bool gpuBudgetOk = remaining is null || remaining >= 30;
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
            // 全被签名否决时默认就此认定字典里没有（与上游同口径，理由是完整复核要付
            // 整个字典的解密代价），要彻底复核时加 -FallbackFullDecode。
            // -UseHashcat 时 GPU 先于快筛：这一级不走快筛，直接交给 hashcat。
            if (ExecutionRouter.ShouldRunFastFilter(fastProbe is not null, stage.FastFilterEligible, routing.SkipFastFilter))
            {
                (string? fastFound, long fastTested) = fastFilterRunner.Run(stage, info, fastProbe!, total, progress);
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
                && singleSourceDictionary && IsHashcatFormat(info) && dictionary is not null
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
            long tested = 0;
            bool timedOut = false;
            string engine = "threads";

            if (mode == ExecutionMode.Gpu && export is not null)
            {
                HashcatSessionResult result = stage.Mask is MaskSpec mask
                    ? gpuRunner.RunMask(export, info, mask, context, total, cts.Token, allowDownload)
                    : gpuRunner.RunDictionary(export, info, context, total, cts.Token, allowDownload);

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
                    if (ExecutionRouter.ResolveCpuBackend(cpuPlan.Mode == ExecutionMode.MultiProcess) == CpuBackend.WorkerProcesses)
                    {
                        (found, tested, timedOut) = cpuRunner.RunMultiProcess(cpuCursor, total, cpuPlan.WorkerCount, cts.Token);
                        engine = "multiprocess";
                    }
                    else
                    {
                        (found, tested, timedOut) = cpuRunner.RunThreaded(info, cpuCursor, total, cpuPlan.ThreadParallelism, cts.Token);
                        engine = "threads";
                    }
                }
            }
            else if (mode == ExecutionMode.MultiProcess)
            {
                (found, tested, timedOut) = cpuRunner.RunMultiProcess(cursor, total, workerCount, cts.Token);
                engine = "multiprocess";
            }
            else
            {
                (found, tested, timedOut) = cpuRunner.RunThreaded(info, cursor, total, threadParallelism, cts.Token);
                engine = "threads";
            }

            watch.Stop();
            StageStatus status = ExecutionRouter.ResolveStageStatus(found is not null, timedOut);
            return new StageOutcome(stage.Name, status, tested + testedOffset, watch.Elapsed, found, engine, stage.StageId, stage.InputFingerprint);
        }

        /// <summary>归档能否走 hashcat 导出（8 模式格式集；是否真有可验证流由导出器判定）</summary>
        private static bool IsHashcatFormat(ArchiveInfo info) =>
            info.Type == SevenZipGuids.CLSID_CFormat7z
            || info.Type == SevenZipGuids.CLSID_CFormatZip
            || info.Type == SevenZipGuids.CLSID_CFormatRar
            || info.Type == SevenZipGuids.CLSID_CFormatRar5;
    }
}