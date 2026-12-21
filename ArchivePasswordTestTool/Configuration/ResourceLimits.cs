namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 并发与 GPU 资源上限策略（M12）：把环境变量覆盖、CPU 拓扑默认值与 GPU 预算判定收敛到一处。
    /// <para>
    /// 只负责「默认上限怎么算、用户覆盖怎么收紧」，不创建线程/进程/GPU 任务，也不引入全局调度器；
    /// 当前 <c>BatchRunner</c> 逐包串行，不存在多归档并发，真的需要跨任务预算时再升级为对象。
    /// </para>
    /// <para>
    /// 外部契约：<c>APTT_PARALLELISM</c> 是总并发上限（只收紧不放大，非法/未设置/非正数视为无上限）；
    /// <c>APTT_WORKERS</c> 显式进程数同样受它截断；<c>APTT_GPU_MIN</c> 覆盖格式默认阈值（0 有效）；
    /// GPU 阶段剩余时间预算不足 <see cref="GpuMinRemainingSeconds"/> 秒时不启用。
    /// </para>
    /// </summary>
    internal static class ResourceLimits
    {
        internal const string EnvVar = AppEnvironment.ParallelismVariable;

        /// <summary>GPU 阶段启用所需的最小剩余预算（秒）</summary>
        internal const int GpuMinRemainingSeconds = 30;

        /// <summary>用户指定的并发上限；未设置、非法或非正数时返回 <see langword="null"/></summary>
        internal static int? UserCap => AppEnvironment.Parallelism;

        /// <summary>进程内线程模式默认并行度：按物理核数取默认，再受 APTT_PARALLELISM 收紧</summary>
        internal static int ThreadParallelism => Apply(Math.Max(1, CpuTopology.PhysicalCoreCount));

        /// <summary>快筛/自检展示用的逻辑核并行度：按逻辑核数取默认，再受 APTT_PARALLELISM 收紧</summary>
        internal static int LogicalParallelism => Apply(Math.Max(1, Environment.ProcessorCount));

        /// <summary>多进程 worker 数：APTT_WORKERS 显式值优先，否则逻辑核数，二者都受 APTT_PARALLELISM 收紧</summary>
        internal static int WorkerCount => ResolveWorkerCount(Environment.ProcessorCount, AppEnvironment.Workers, UserCap);

        /// <summary>把上限施加到默认并行度上：只收紧，不放大</summary>
        internal static int Apply(int parallelism) => ApplyCap(parallelism, UserCap);

        /// <summary>纯函数：把上限施加到给定并行度上（非法上限按无上限处理）</summary>
        internal static int ApplyCap(int baseline, int? cap) =>
            cap is { } value && value > 0 ? Math.Min(baseline, value) : baseline;

        /// <summary>纯函数：worker 数优先级（显式 APTT_WORKERS 优先，默认逻辑核），最后受总并发上限截断</summary>
        internal static int ResolveWorkerCount(int logicalCores, int? explicitWorkers, int? cap)
        {
            int baseline = explicitWorkers is { } workers ? workers : logicalCores;
            return ApplyCap(Math.Max(1, baseline), cap);
        }

        /// <summary>GPU 启用阈值：APTT_GPU_MIN 覆盖优先，否则用格式能力表默认值</summary>
        internal static int GpuMinPasswordsFor(int formatDefault) =>
            ResolveGpuMinPasswords(formatDefault, AppEnvironment.GpuMinPasswords);

        /// <summary>纯函数：GPU 阈值覆盖（允许 0 强制小字典走 GPU）</summary>
        internal static int ResolveGpuMinPasswords(int formatDefault, int? overrideValue) =>
            overrideValue ?? formatDefault;

        /// <summary>剩余预算是否足够启用 GPU（无时间限制时始终允许）</summary>
        internal static bool GpuBudgetAllows(double? remainingSeconds) =>
            remainingSeconds is null || remainingSeconds.Value >= GpuMinRemainingSeconds;
    }
}