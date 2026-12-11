using System.Text.Json;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Resume 的端到端行为：真跑两次进程，看账本里「哪些目标/阶段被跳过了」。
/// <para>
/// 断言点放在账本而不是控制台文案上：文案随语言变，账本是契约。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ResumeEndToEndTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttResumeE2E{Guid.NewGuid():N}");

    private string Workspace
    {
        get
        {
            Directory.CreateDirectory(_dir);
            return _dir;
        }
    }

    private string LedgerPath => Path.Combine(Workspace, "ledger.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (int ExitCode, string Output) RunTool(string arguments) =>
        TestProcessRunner.RunTool(arguments, output);

    private JsonElement ReadTarget(string archivePath)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(LedgerPath));
        foreach (JsonElement target in document.RootElement.GetProperty("targets").EnumerateArray())
        {
            if (string.Equals(target.GetProperty("path").GetString(), archivePath, StringComparison.OrdinalIgnoreCase))
            {
                return target.Clone();
            }
        }

        throw new Xunit.Sdk.XunitException($"账本里没有 {archivePath}");
    }

    private static long Attempts(JsonElement target) => target.GetProperty("attempts").GetInt64();

    private static int StageCount(JsonElement target) => target.GetProperty("stages").GetArrayLength();

    /// <summary>已找到的目标：第二次带 -Resume 不再测，账本标 resumed 且密码原样保留</summary>
    [Fact]
    public void FoundTargetIsSkippedOnResume()
    {
        string archive = fx.Archive("Secret.7z");
        string first = $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(first);
        Assert.Equal(0, exitCode);
        JsonElement initially = ReadTarget(archive);
        Assert.Equal("found", initially.GetProperty("status").GetString());

        var (secondExit, secondOutput) = RunTool(first + " -Resume");

        Assert.Equal(0, secondExit);
        JsonElement resumed = ReadTarget(archive);
        Assert.Equal("found", resumed.GetProperty("status").GetString());
        Assert.True(resumed.TryGetProperty("resumed", out JsonElement flag) && flag.GetBoolean());
        Assert.Equal(TestDataFixture.CorrectPassword, resumed.GetProperty("password").GetString());
        // 真正跳过时不会有单包测密输出；出现 "Resume"/"续跑" 提示即说明走的是跳过分支
        Assert.True(
            secondOutput.Contains("Resume", StringComparison.OrdinalIgnoreCase)
            || secondOutput.Contains("续跑", StringComparison.Ordinal),
            secondOutput);
    }

    /// <summary>未找到且字典未变：已耗尽阶段不再重跑，尝试数与阶段轨迹在账本里保留下来</summary>
    [Fact]
    public void CompletedStagesAreSkippedWhenDictionaryUnchanged()
    {
        string archive = fx.Archive("Secret.7z");
        string args = $"-D \"{fx.Dict("Dict7.txt")}\" -F \"{archive}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(args);
        Assert.Equal(0, exitCode);
        JsonElement first = ReadTarget(archive);
        Assert.Equal("not-found", first.GetProperty("status").GetString());
        long firstAttempts = Attempts(first);
        int firstStages = StageCount(first);
        Assert.True(firstAttempts > 0);

        var (secondExit, secondOutput) = RunTool(args + " -Resume");

        Assert.Equal(0, secondExit);
        // 确实走了阶段跳过分支（否则这个用例只是「又跑了一遍」）
        Assert.True(
            secondOutput.Contains("Resume", StringComparison.OrdinalIgnoreCase)
            || secondOutput.Contains("续跑", StringComparison.Ordinal),
            secondOutput);
        JsonElement second = ReadTarget(archive);
        Assert.Equal("not-found", second.GetProperty("status").GetString());
        // 阶段轨迹不丢（合并回来的 + 本轮新跑的），尝试数不会比第一轮少
        Assert.True(StageCount(second) >= firstStages);
        Assert.True(Attempts(second) >= firstAttempts);
        // 账本仍带字典指纹，下一次续跑才认得出「字典没变」
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(LedgerPath));
        Assert.True(document.RootElement.TryGetProperty("dictionaryFingerprint", out JsonElement fingerprint));
        Assert.False(string.IsNullOrEmpty(fingerprint.GetString()));
    }

    /// <summary>字典内容变了：「已耗尽」不再成立，阶段必须重跑</summary>
    [Fact]
    public void ChangedDictionaryDisablesStageSkipping()
    {
        string archive = fx.Archive("Secret.7z");
        string dict = Path.Combine(Workspace, "d.txt");
        File.WriteAllLines(dict, ["wrong1", "wrong2"]);
        string args = $"-D \"{dict}\" -F \"{archive}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(args);
        Assert.Equal(0, exitCode);

        // 内容变了（行数/长度都不同）：指纹必然不同
        File.WriteAllLines(dict, ["wrong1", "wrong2", "wrong3", "wrong4"]);
        var (secondExit, _) = RunTool(args + " -Resume");

        Assert.Equal(0, secondExit);
        JsonElement target = ReadTarget(archive);
        Assert.Equal("not-found", target.GetProperty("status").GetString());
        // 阶段全跑意味着没有合并回来的轨迹，账本不该标 resumed
        Assert.False(target.TryGetProperty("resumed", out _));
    }
}
