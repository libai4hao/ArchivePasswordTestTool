namespace ArchivePasswordTestTool.Core
{
    /// <summary>GPU 失败/不可用后的 CPU 回退后端。</summary>
    internal enum CpuBackend
    {
        InProcessThreads,
        WorkerProcesses,
    }

    /// <summary>
    /// 单个阶段的 GPU 路由结果。<see cref="ExplicitGpu"/> 表示 -UseHashcat 且 GPU 未被禁用；
    /// <see cref="GpuCandidate"/> 表示格式资格、时间预算与规模阈值都满足；
    /// <see cref="SkipFastFilter"/> 表示合格的原样字典 GPU 阶段要跳过快筛（GPU 先于快筛）。
    /// </summary>
    internal readonly record struct StageRouting(
        bool ExplicitGpu,
        bool GpuCandidate,
        bool SkipFastFilter);

    /// <summary>
    /// 执行路由纯策略：决定一个阶段能否走 GPU、是否跳过快筛、GPU 失败后回退哪个 CPU 后端、
    /// hashcat 缺失时是否弹下载提议，以及阶段状态如何按「命中/超时」归一。
    /// <para>
    /// 不读磁盘/环境变量/控制台，也不启动进程；所有执行动作由调用方完成，
    /// 因此组合可以在单元测试里直接穷举（见 ExecutionRouterTests）。
    /// </para>
    /// </summary>
    internal static class ExecutionRouter
    {
        /// <summary>
        /// 当前阶段是否允许交给 hashcat。字典型阶段必须同时是<b>单个字典来源</b>——
        /// hashcat 一次只吃一个字典文件，多字典合并在内存里，交出去会静默漏掉其余来源；
        /// 掩码阶段不依赖字典来源。显式 <c>-UseHashcat</c> 可绕过规模阈值。
        /// </summary>
        public static bool IsGpuStageEligible(
            bool wordlistStage,
            bool maskStage,
            bool singleDictionarySource,
            bool explicitGpu,
            bool thresholdMet)
        {
            bool supportedStage = (wordlistStage && singleDictionarySource) || maskStage;
            return supportedStage && (explicitGpu || thresholdMet);
        }

        /// <summary>
        /// 计算单个阶段的 GPU 路由：
        /// 时间预算不足 30 秒、-NoHashcat/-NoGpu、格式/阈值不满足都不会走 GPU；
        /// 只有显式 -UseHashcat 且 GPU 阶段合格的原样字典阶段才跳过快筛（GPU 先于快筛）。
        /// </summary>
        public static StageRouting DecideStage(
            bool useHashcat,
            bool hashcatDisabled,
            bool gpuBudgetOk,
            bool wordlistStage,
            bool maskStage,
            bool singleSourceDictionary,
            bool gpuThresholdMet)
        {
            bool explicitGpu = useHashcat && !hashcatDisabled;
            bool gpuCandidate = !hashcatDisabled
                && gpuBudgetOk
                && IsGpuStageEligible(wordlistStage, maskStage, singleSourceDictionary, explicitGpu, gpuThresholdMet);
            bool skipFastFilter = explicitGpu && gpuCandidate && wordlistStage;
            return new StageRouting(explicitGpu, gpuCandidate, skipFastFilter);
        }

        /// <summary>有探针、阶段可快筛且未被 GPU 路由跳过时才跑快筛。</summary>
        public static bool ShouldRunFastFilter(bool hasProbe, bool fastFilterEligible, bool skipFastFilter) =>
            hasProbe && fastFilterEligible && !skipFastFilter;

        /// <summary>GPU 失败/不可用后的 CPU 回退后端：7z 多进程可用则多进程，否则线程。</summary>
        public static CpuBackend ResolveCpuBackend(bool multiProcessEligible) =>
            multiProcessEligible ? CpuBackend.WorkerProcesses : CpuBackend.InProcessThreads;

        /// <summary>
        /// 是否弹「下载 hashcat」提议：只在未显式 -UseHashcat、完全未安装、尚未问过、
        /// 进程内未回答过、且是交互终端时问一次（输入/输出重定向与 CI 绝不弹提议）。
        /// </summary>
        public static bool ShouldOfferGpuDownload(
            bool explicitGpu,
            bool notInstalled,
            bool alreadyAsked,
            bool consentAnswered,
            bool interactiveTerminal) =>
            !explicitGpu && notInstalled && !alreadyAsked && !consentAnswered && interactiveTerminal;

        /// <summary>-UseHashcat 显式允许下载；否则只有用户同意过才允许。</summary>
        public static bool AllowGpuDownload(bool explicitGpu, bool consentApproved) =>
            explicitGpu || consentApproved;

        /// <summary>
        /// 阶段状态归一：命中优先；否则仅「到点」（调用方 token 触发）记 Timeout；
        /// 其余（耗尽或 GPU 失败回退 CPU 后未命中）按 Exhausted 上报。
        /// </summary>
        public static StageStatus ResolveStageStatus(bool found, bool timedOut) =>
            found ? StageStatus.Found : timedOut ? StageStatus.Timeout : StageStatus.Exhausted;
    }
}