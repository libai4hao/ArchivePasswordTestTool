namespace ArchivePasswordTestTool
{
    /// <summary>GPU / hashcat 相关开关的最终判定结果。</summary>
    internal readonly record struct GpuPolicy(bool NoGpu, bool NoHashcat, bool UseHashcat);

    /// <summary>在线查询 / 回传开关的最终判定结果。</summary>
    internal readonly record struct OnlinePolicy(bool QueryOnline, bool ReportOnline);

    /// <summary>
    /// 命令行选项优先级表（纯函数，便于单测）：
    /// CLI 开关 &gt; 环境变量 / 配置文件 &gt; 默认值；显式关闭开关优先于同组开启开关。
    /// </summary>
    internal static class OptionPolicies
    {
        /// <summary>
        /// GPU 优先级：-NoGpu / -NoHashcat &gt; -UseHashcat &gt; APTT_GPU=0。
        /// 任一禁用开关都会压过 -UseHashcat；未显式 -UseHashcat 时环境变量 APTT_GPU=0 等价于禁用。
        /// </summary>
        internal static GpuPolicy ResolveGpu(bool noGpuFlag, bool noHashcatFlag, bool useHashcatFlag, bool environmentDisabled)
        {
            bool disabledByFlag = noGpuFlag || noHashcatFlag;
            bool useHashcat = useHashcatFlag && !disabledByFlag;
            return new GpuPolicy(
                NoGpu: disabledByFlag || (!useHashcat && environmentDisabled),
                NoHashcat: noHashcatFlag,
                UseHashcat: useHashcat);
        }

        /// <summary>
        /// 在线功能必须显式 opt-in；-NoQuery / -NoReport 优先关闭对应请求。
        /// </summary>
        internal static OnlinePolicy ResolveOnline(
            bool onlineLookupFlag,
            bool noQueryFlag,
            bool shareFoundPasswordFlag,
            bool noReportFlag) =>
            new(
                QueryOnline: onlineLookupFlag && !noQueryFlag,
                ReportOnline: shareFoundPasswordFlag && !noReportFlag);

        /// <summary>解压默认开启；-NoExtract 或 APTT_EXTRACT=0 关闭。</summary>
        internal static bool ResolveExtractEnabled(bool noExtractFlag, string? extractEnv) =>
            !noExtractFlag && extractEnv != "0";

        /// <summary>目录扫描排除项：CLI 给出任一项时覆盖配置，否则回落配置。</summary>
        internal static IReadOnlyList<string> ResolveExcludePatterns(
            IReadOnlyList<string> cliPatterns,
            IReadOnlyList<string>? configPatterns) =>
            cliPatterns.Count > 0 ? cliPatterns : configPatterns ?? [];

        /// <summary>目录扫描扩展名白名单：CLI 优先，其次配置（单字符串），都缺省返回 null 用默认表。</summary>
        internal static IReadOnlyList<string>? ResolveExtensions(
            IReadOnlyList<string> cliRaw,
            string? configExtension) =>
            cliRaw.Count > 0
                ? ArchiveSelection.ParseExtensions(cliRaw)
                : configExtension is { Length: > 0 }
                    ? ArchiveSelection.ParseExtensions([configExtension])
                    : null;

        /// <summary>细分退出码：CLI 开关或配置文件任一开启即生效。</summary>
        internal static bool ResolveStrictExitCodes(bool cliFlag, bool configValue) =>
            cliFlag || configValue;
    }
}