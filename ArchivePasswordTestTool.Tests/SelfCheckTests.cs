using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Check 自检输出（纯渲染函数，不启动 hashcat / 不碰真实环境）。
/// 行序与 [check] 前缀是给脚本 grep 的契约；本地化只改文案，不改前缀。
/// </summary>
public sealed class SelfCheckTests
{
    private static HashcatLocateResult Gpu(bool available, string reason = "GPU tools missing.") =>
        available
            ? new HashcatLocateResult(
                HashcatLocateStatus.Found,
                "C:\\tools\\hashcat\\hashcat.exe",
                "8.1.0",
                FromCache: false)
            : new HashcatLocateResult(HashcatLocateStatus.NotInstalled, Error: reason);

    private static CheckEnvironment Environment(
        string? dll = "C:\\Program Files\\7-Zip\\7z.dll",
        bool loadable = true,
        bool embedded = true,
        HashcatLocateResult? hashcat = null) =>
        new(
            "2.6.9-Release",
            dll,
            loadable,
            embedded,
            "C:\\Users\\u\\AppData\\Local\\ArchivePasswordTestTool\\native",
            hashcat ?? Gpu(true),
            16,
            8,
            "zh-CN");

    [Fact]
    public void HealthyEnvironmentHasNoWarnings()
    {
        var lines = SelfCheck.BuildLines(Environment());

        Assert.Equal(Resources.CheckHeader, lines[0]);
        Assert.Equal(string.Format(Resources.CheckVersion, "2.6.9-Release"), lines[1]);
        Assert.Equal(string.Format(Resources.CheckSevenZipUsable, "C:\\Program Files\\7-Zip\\7z.dll"), lines[2]);
        Assert.Contains(string.Format(Resources.CheckHashcat, "C:\\tools\\hashcat\\hashcat.exe", "8.1.0", "manual"), lines);
        Assert.Contains(string.Format(Resources.CheckCpu, 16, 8), lines);
        Assert.Contains(string.Format(Resources.CheckLanguage, "zh-CN"), lines);
        Assert.Equal(Resources.CheckDone, lines[^1]);
        Assert.DoesNotContain(Resources.CheckSevenZipEmbedded, lines);
        Assert.DoesNotContain(Resources.CheckSevenZipMissing, lines);

        Assert.All(lines.Skip(1), line => Assert.StartsWith("[check]", line, StringComparison.Ordinal));
    }

    [Fact]
    public void UnloadableDllFallsBackToEmbeddedHint()
    {
        var lines = SelfCheck.BuildLines(Environment(loadable: false, embedded: true));

        Assert.Contains(string.Format(Resources.CheckSevenZipUnusable, "C:\\Program Files\\7-Zip\\7z.dll"), lines);
        Assert.Contains(
            string.Format(Resources.CheckSevenZipEmbedded, "C:\\Users\\u\\AppData\\Local\\ArchivePasswordTestTool\\native"),
            lines);
    }

    [Fact]
    public void MissingDllWithoutEmbeddedReportsMissing()
    {
        var lines = SelfCheck.BuildLines(Environment(dll: null, loadable: false, embedded: false));

        Assert.Contains(Resources.CheckSevenZipMissing, lines);
        Assert.DoesNotContain(Resources.CheckSevenZipEmbedded, lines);
    }

    [Fact]
    public void UnavailableHashcatReportsReasonOnOneLine()
    {
        var lines = SelfCheck.BuildLines(Environment(hashcat: Gpu(false, "line1\r\nline2")));

        string line = Assert.Single(lines, l => l.Contains("hashcat", StringComparison.Ordinal));
        Assert.Equal(string.Format(Resources.CheckHashcatUnavailable, "line1  line2"), line);
        Assert.DoesNotContain("\n", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-Check")]
    [InlineData("-check")]
    [InlineData("-CHECK")]
    public void RequestedIsCaseInsensitive(string arg) =>
        Assert.True(SelfCheck.IsRequested(["-D", "x.txt", arg]));

    [Fact]
    public void NotRequestedWhenAbsent() =>
        Assert.False(SelfCheck.IsRequested(["-D", "x.txt"]));
}
