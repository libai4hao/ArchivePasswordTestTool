namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 进程外部配置（环境变量）的唯一读取入口。变量名与取值语义属外部契约（见 README「环境变量」），
    /// 不随内部重构改名。业务模块读取配置一律通过本类；优先级判断等纯逻辑仍在
    /// <see cref="OptionPolicies"/>、<see cref="ParallelismLimit"/> 等纯函数中，本类只负责读取与基础类型化。
    /// <para>
    /// 每次访问都实时读取环境变量（不缓存），保留「进程内改变量立即生效」的既有语义。
    /// </para>
    /// </summary>
    internal static class AppEnvironment
    {
        internal const string EffortVariable = "APTT_EFFORT";
        internal const string ForceEmbeddedSevenZipVariable = "APTT_FORCE_EMBEDDED_7Z";
        internal const string GpuVariable = "APTT_GPU";
        internal const string ExtractVariable = "APTT_EXTRACT";
        internal const string NoFastFilterVariable = "APTT_NO_FAST_FILTER";
        internal const string GpuMinVariable = "APTT_GPU_MIN";
        internal const string WorkersVariable = "APTT_WORKERS";
        internal const string ParallelismVariable = "APTT_PARALLELISM";
        internal const string NoUpgradeCheckVariable = "APTT_NO_UPGRADE_CHECK";
        internal const string HashcatCacheVariable = "APTT_HASHCAT_CACHE";
        internal const string HashcatStatusLogVariable = "APTT_HASHCAT_STATUS_LOG";
        internal const string TraceVariable = "APTT_TRACE";
        internal const string GitHubTokenVariable = "APTT_GITHUB_TOKEN";
        internal const string FallbackGitHubTokenVariable = "GITHUB_TOKEN";
        internal const string ContinuousIntegrationVariable = "CI";

        /// <summary>原始读取；未设置返回 <see langword="null"/></summary>
        internal static string? Get(string name) => Environment.GetEnvironmentVariable(name);

        /// <summary>正整数解析：未设置、非法或非正数返回 <see langword="null"/>（APTT_WORKERS / APTT_PARALLELISM 语义）</summary>
        internal static int? PositiveInt(string name) =>
            int.TryParse(Get(name), out int value) && value > 0 ? value : null;

        /// <summary>非负整数解析：未设置或非法返回 <see langword="null"/>（APTT_GPU_MIN 语义，0 有效）</summary>
        internal static int? NonNegativeInt(string name) =>
            int.TryParse(Get(name), out int value) && value >= 0 ? value : null;

        /// <summary>值恰好为 "1" 时为真（诊断/关闭开关的既有语义）</summary>
        internal static bool IsSetToOne(string name) => Get(name) == "1";

        internal static string? Effort => Get(EffortVariable);
        internal static bool ForceEmbeddedSevenZip => IsSetToOne(ForceEmbeddedSevenZipVariable);
        internal static bool GpuDisabled => Get(GpuVariable) == "0";
        internal static string? Extract => Get(ExtractVariable);
        internal static bool FastFilterDisabled => IsSetToOne(NoFastFilterVariable);
        internal static int? GpuMinPasswords => NonNegativeInt(GpuMinVariable);
        internal static int? Workers => PositiveInt(WorkersVariable);
        internal static int? Parallelism => PositiveInt(ParallelismVariable);
        internal static bool UpgradeCheckDisabled => IsSetToOne(NoUpgradeCheckVariable);
        internal static string? HashcatCacheRoot => Get(HashcatCacheVariable);
        internal static string? HashcatStatusLogPath => Get(HashcatStatusLogVariable);
        internal static bool TraceEnabled => IsSetToOne(TraceVariable);
        internal static string? GitHubToken => Get(GitHubTokenVariable);
        internal static string? FallbackGitHubToken => Get(FallbackGitHubTokenVariable);
        internal static bool IsContinuousIntegration => !string.IsNullOrEmpty(Get(ContinuousIntegrationVariable));
    }
}