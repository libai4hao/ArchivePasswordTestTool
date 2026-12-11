using ArchivePasswordTestTool.Tests.Infrastructure;
using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Scan 只读扫描：只回答「这是什么包」，不测密码；账本给 status=scanned，
/// 严格退出码下扫描错误返回 3（扫描没有「命中」概念）。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ScanTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttScan{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (int ExitCode, string Output) RunTool(string arguments) =>
        TestProcessRunner.RunTool(arguments, output);

    [Fact]
    public void ScanReportsProbeWithoutTestingPasswords()
    {
        var (exitCode, text) = RunTool($"-Scan -F \"{fx.Archive("Secret.7z")}\"");

        Assert.Equal(0, exitCode);
        // 控制台文案随界面语言变化，只锁语言无关的部分；格式/加密断言放在账本用例里
        Assert.Contains("[scan]", text);
        Assert.Contains("Secret.7z", text);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, text);
    }

    [Fact]
    public void ScanWritesLedgerWithScannedStatus()
    {
        Directory.CreateDirectory(_dir);
        string ledger = Path.Combine(_dir, "scan.json");

        var (exitCode, _) = RunTool(
            $"-Scan -F \"{fx.Archive("Secret.7z")}\" -Json \"{ledger}\"");

        Assert.Equal(0, exitCode);
        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(ledger));
        JsonElement root = parsed.RootElement;
        Assert.Equal(1, root.GetProperty("counts").GetProperty("scanned").GetInt32());

        JsonElement target = root.GetProperty("targets")[0];
        Assert.Equal("scanned", target.GetProperty("status").GetString());
        Assert.Equal("7z", target.GetProperty("probe").GetProperty("format").GetString());
        Assert.True(target.GetProperty("probe").GetProperty("encrypted").GetBoolean());
    }

    [Fact]
    public void ScanWritesRunLog()
    {
        Directory.CreateDirectory(_dir);
        string log = Path.Combine(_dir, "scan.log");

        var (exitCode, _) = RunTool(
            $"-Scan -F \"{fx.Archive("Secret.7z")}\" -Log \"{log}\"");

        Assert.Equal(0, exitCode);
        string text = File.ReadAllText(log);
        Assert.Contains("scanned", text);
        Assert.Contains("scan=True", text);
    }

    [Fact]
    public void ScanStrictExitCodeIsThreeForBrokenArchive()
    {
        Directory.CreateDirectory(_dir);
        string broken = Path.Combine(_dir, "broken.7z");
        File.WriteAllText(broken, "definitely not an archive");

        var (exitCode, text) = RunTool($"-Scan -F \"{broken}\" -StrictExitCodes");

        Assert.Equal(3, exitCode);
        Assert.Contains("[scan]", text);
    }

    [Fact]
    public void ScanWithoutStrictExitCodeStillReturnsZeroOnError()
    {
        Directory.CreateDirectory(_dir);
        string broken = Path.Combine(_dir, "broken.7z");
        File.WriteAllText(broken, "definitely not an archive");

        var (exitCode, _) = RunTool($"-Scan -F \"{broken}\"");

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void ScanDoesNotRequireDictionary()
    {
        var (exitCode, text) = RunTool($"-Scan -F \"{fx.Archive("SecretZip.zip")}\"");

        Assert.Equal(0, exitCode);
        Assert.Contains("[scan]", text);
    }
}
