namespace ArchivePasswordTestTool
{
    /// <summary>
    /// <c>APTT_PARALLELISM</c>：并发上限（环境变量属外部契约，名字不随代码风格改）。
    /// <para>
    /// 两个消费点共用同一解释：<see cref="Planner"/>（进程内线程数）与
    /// <see cref="MultiProcess.ResolveWorkerCount"/>（工作进程数）。各自手写一遍解析时，
    /// 任何一处漏判都会让「用户限制了并发」在一条路径上静默失效——
    /// 例如把 <c>APTT_PARALLELISM=2</c> 当线程上限、却当成进程数的默认值。
    /// </para>
    /// <para>
    /// 语义只有两条：① 非法/未设置/非正数一律视为「没有上限」；
    /// ② 只收紧、不放大——用户给的上限永远只能把默认并行度压小。
    /// </para>
    /// </summary>
    internal static class ParallelismLimit
    {
        internal const string EnvVar = "APTT_PARALLELISM";

        /// <summary>用户指定的上限；未设置、非法或非正数时返回 <see langword="null"/></summary>
        internal static int? UserCap =>
            int.TryParse(Environment.GetEnvironmentVariable(EnvVar), out int value) && value > 0
                ? value
                : null;

        /// <summary>把上限施加到默认并行度上：只收紧，不放大</summary>
        internal static int Apply(int parallelism) =>
            UserCap is { } cap ? Math.Min(parallelism, cap) : parallelism;
    }
}
