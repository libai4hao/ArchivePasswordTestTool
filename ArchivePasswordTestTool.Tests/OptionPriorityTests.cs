namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 选项优先级表：把分散在 Options.Parse 里的开关组合规则钉成可读的真值表。
/// </summary>
public sealed class OptionPriorityTests
{
    [Theory]
    [InlineData(false, false, false, false, false, false, false)] // 默认允许 GPU（是否实际用由 Planner 决定）
    [InlineData(false, false, false, true, true, false, false)]   // APTT_GPU=0 禁用
    [InlineData(false, false, true, false, false, false, true)]   // -UseHashcat 开启
    [InlineData(false, false, true, true, false, false, true)]    // -UseHashcat 压过 APTT_GPU=0
    [InlineData(true, false, true, false, true, false, false)]    // -NoGpu 压过 -UseHashcat
    [InlineData(false, true, true, false, true, true, false)]     // -NoHashcat 压过 -UseHashcat
    [InlineData(true, true, true, true, true, true, false)]       // 两个禁用开关同时给出
    [InlineData(true, false, false, false, true, false, false)]   // 仅 -NoGpu
    [InlineData(false, true, false, false, true, true, false)]    // 仅 -NoHashcat
    public void GpuFlagPrecedenceTable(
        bool noGpuFlag,
        bool noHashcatFlag,
        bool useHashcatFlag,
        bool environmentDisabled,
        bool expectNoGpu,
        bool expectNoHashcat,
        bool expectUseHashcat)
    {
        GpuPolicy policy = OptionPolicies.ResolveGpu(noGpuFlag, noHashcatFlag, useHashcatFlag, environmentDisabled);

        Assert.Equal(expectNoGpu, policy.NoGpu);
        Assert.Equal(expectNoHashcat, policy.NoHashcat);
        Assert.Equal(expectUseHashcat, policy.UseHashcat);
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)] // 默认全部关闭
    [InlineData(true, false, false, false, true, false)]   // 只查询
    [InlineData(false, false, true, false, false, true)]   // 只回传
    [InlineData(true, false, true, false, true, true)]     // 查询 + 回传
    [InlineData(true, true, true, true, false, false)]     // 显式关闭压过显式开启
    [InlineData(true, true, true, false, false, true)]     // -NoQuery 只关查询
    [InlineData(true, false, true, true, true, false)]     // -NoReport 只关回传
    public void OnlineFlagPrecedenceTable(
        bool onlineLookup,
        bool noQuery,
        bool shareFoundPassword,
        bool noReport,
        bool expectQuery,
        bool expectReport)
    {
        OnlinePolicy policy = OptionPolicies.ResolveOnline(onlineLookup, noQuery, shareFoundPassword, noReport);

        Assert.Equal(expectQuery, policy.QueryOnline);
        Assert.Equal(expectReport, policy.ReportOnline);
    }

    [Theory]
    [InlineData(false, null, true)]
    [InlineData(false, "1", true)]
    [InlineData(false, "0", false)] // 环境变量关闭
    [InlineData(true, null, false)] // CLI 关闭
    [InlineData(true, "1", false)]
    public void ExtractFlagPrecedenceTable(bool noExtractFlag, string? env, bool expected) =>
        Assert.Equal(expected, OptionPolicies.ResolveExtractEnabled(noExtractFlag, env));

    [Fact]
    public void ExcludePatternsPreferCliThenConfigThenEmpty()
    {
        Assert.Equal(["cli"], OptionPolicies.ResolveExcludePatterns(["cli"], ["cfg"]));
        Assert.Equal(["cfg"], OptionPolicies.ResolveExcludePatterns([], ["cfg"]));
        Assert.Empty(OptionPolicies.ResolveExcludePatterns([], null));
        Assert.Empty(OptionPolicies.ResolveExcludePatterns([], []));
    }

    [Fact]
    public void ExtensionsPreferCliThenConfigThenDefaultNull()
    {
        Assert.Equal([".zip"], OptionPolicies.ResolveExtensions(["zip"], "rar"));
        Assert.Equal([".rar"], OptionPolicies.ResolveExtensions([], "rar"));
        Assert.Null(OptionPolicies.ResolveExtensions([], null));
        Assert.Null(OptionPolicies.ResolveExtensions([], string.Empty));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void StrictExitCodesAreEnabledByCliOrConfig(bool cli, bool config, bool expected) =>
        Assert.Equal(expected, OptionPolicies.ResolveStrictExitCodes(cli, config));
}