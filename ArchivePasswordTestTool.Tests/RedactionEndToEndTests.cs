using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -RedactPasswords 端到端行为：落盘产物（账本 / 运行日志 / 失败清单）与 -Resume 续跑输出
/// 都不出现命中密码明文，控制台仍显示密码；不加开关时保持旧版明文落盘行为。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class RedactionEndToEndTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttRedactE2E{Guid.NewGuid():N}");

    private string Workspace
    {
        get
        {
            Directory.CreateDirectory(_dir);
            return _dir;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (int ExitCode, string Output) RunTool(string arguments) =>
        TestProcessRunner.RunTool(arguments, output);

    /// <summary>
    /// 首轮：控制台仍能看到命中密码，但账本与运行日志里只有占位符；
    /// 续跑：从脱敏账本整包跳过时输出同样只有占位符，不回显明文。
    /// </summary>
    [Fact]
    public void RedactPasswordsKeepsPlaintextOutOfArtifactsAndResumeOutput()
    {
        string ledger = Path.Combine(Workspace, "ledger.json");
        string log = Path.Combine(Workspace, "run.log");
        string archive = fx.Archive("Secret.7z");
        string args = $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -NoExtract -RedactPasswords -Json \"{ledger}\" -Log \"{log}\"";

        var (exitCode, firstOutput) = RunTool(args);
        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, firstOutput);

        string ledgerText = File.ReadAllText(ledger);
        string logText = File.ReadAllText(log);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, ledgerText, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, logText, StringComparison.Ordinal);
        // 账本是 JSON：System.Text.Json 默认把 < > 转义成 \u003C \u003E，匹配占位符词本身即可
        Assert.Contains("redacted", ledgerText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(SecretRedaction.Marker, logText, StringComparison.Ordinal);

        var (resumeExit, resumeOutput) = RunTool(args + " -Resume");
        Assert.Equal(0, resumeExit);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, resumeOutput, StringComparison.Ordinal);
        Assert.Contains(SecretRedaction.Marker, resumeOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, File.ReadAllText(ledger), StringComparison.Ordinal);
    }

    /// <summary>-Expect 不一致会写失败清单（含命中密码）：开启脱敏后失败清单同样不得含明文。</summary>
    [Fact]
    public void RedactPasswordsMasksFailureListPasswordOnMismatch()
    {
        string failureLog = Path.Combine(Workspace, "failures.jsonl");
        string archive = fx.Archive("Secret.7z");

        var (exitCode, text) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -NoExtract -Expect DefinitelyWrong -RedactPasswords -FailureLog \"{failureLog}\"");

        // 期望不符：非严格退出码模式下统一为 1（见 ExitCodes）
        Assert.Equal(1, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.True(File.Exists(failureLog), "未写出失败清单");

        string jsonl = File.ReadAllText(failureLog);
        Assert.Contains("password-mismatch", jsonl, StringComparison.Ordinal);
        Assert.DoesNotContain(TestDataFixture.CorrectPassword, jsonl, StringComparison.Ordinal);
        Assert.Contains("redacted", jsonl, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>正向对照：不加 -RedactPasswords 时维持旧版行为（账本明文记录密码）。</summary>
    [Fact]
    public void WithoutFlagPlaintextIsStillStored()
    {
        string ledger = Path.Combine(Workspace, "ledger.json");
        string archive = fx.Archive("Secret.7z");

        var (exitCode, _) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -NoExtract -Json \"{ledger}\"");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, File.ReadAllText(ledger), StringComparison.Ordinal);
    }
}