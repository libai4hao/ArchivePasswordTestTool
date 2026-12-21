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

    /// <summary>账本结构损坏（targets: null）时 -Resume 必须降级为新批次并照常测出密码，而不是崩溃</summary>
    [Fact]
    public void StructurallyBrokenLedgerDegradesAndStillFinds()
    {
        string archive = fx.Archive("Secret.7z");
        Directory.CreateDirectory(Workspace);
        File.WriteAllText(LedgerPath, """
            {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"x"},"targets":null}
            """);

        var (exitCode, output) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -Json \"{LedgerPath}\" -Resume -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        JsonElement target = ReadTarget(archive);
        Assert.Equal("found", target.GetProperty("status").GetString());
        Assert.Equal(TestDataFixture.CorrectPassword, target.GetProperty("password").GetString());
        Assert.DoesNotContain("NullReferenceException", output, StringComparison.Ordinal);
    }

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

    /// <summary>
    /// 反例：字典同路径、同长度、同修改时间，只改内容——旧版元信息指纹看不出，v2 内容摘要必须识别并重跑
    /// </summary>
    [Fact]
    public void SameLengthDictionaryChangeWithPreservedTimestampReRunsStages()
    {
        string archive = fx.Archive("Secret.7z");
        string dict = Path.Combine(Workspace, "d.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");
        DateTime stamp = File.GetLastWriteTimeUtc(dict);
        string args = $"-D \"{dict}\" -F \"{archive}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(args);
        Assert.Equal(0, exitCode);
        JsonElement first = ReadTarget(archive);
        long firstAttempts = Attempts(first);

        File.WriteAllText(dict, "wrong3\nwrong4\n");
        File.SetLastWriteTimeUtc(dict, stamp);

        var (secondExit, _) = RunTool(args + " -Resume");
        Assert.Equal(0, secondExit);
        JsonElement second = ReadTarget(archive);
        Assert.Equal("not-found", second.GetProperty("status").GetString());
        Assert.False(second.TryGetProperty("resumed", out _));
        // 阶段确实重跑了：尝试数与首轮一致（不是合并回来的延续值）
        Assert.Equal(firstAttempts, Attempts(second));
    }

    /// <summary>反例：同路径归档被替换（内容不同）——旧密码不得复用</summary>
    [Fact]
    public void ReplacedArchiveAtSamePathDoesNotReuseFoundPassword()
    {
        string archive = Path.Combine(Workspace, "package.7z");
        File.Copy(fx.Archive("Secret.7z"), archive);
        string args = $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{archive}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(args);
        Assert.Equal(0, exitCode);
        JsonElement first = ReadTarget(archive);
        Assert.Equal("found", first.GetProperty("status").GetString());
        string firstIdentity = first.GetProperty("targetIdentity").GetString()!;
        Assert.False(string.IsNullOrEmpty(firstIdentity));

        var (resumeExit, _) = RunTool(args + " -Resume");
        Assert.Equal(0, resumeExit);
        JsonElement skipped = ReadTarget(archive);
        Assert.True(skipped.TryGetProperty("resumed", out JsonElement flag) && flag.GetBoolean());

        // 同路径换成另一份归档（内容/大小都不同）
        File.Copy(fx.Archive("SecretZip.zip"), archive, overwrite: true);
        var (secondExit, _) = RunTool(args + " -Resume");
        Assert.Equal(0, secondExit);
        JsonElement second = ReadTarget(archive);
        Assert.False(second.TryGetProperty("resumed", out _));
        Assert.NotEqual(firstIdentity, second.GetProperty("targetIdentity").GetString());
    }

    /// <summary>反例：分卷集合里替换一卷——整包身份必须变化，旧 found 不得复用</summary>
    [Fact]
    public void ReplacedVolumeInSplitArchiveDoesNotReuseFoundPassword()
    {
        string[] sourceParts = Directory.GetFiles(fx.TestDataDir, "SecretSplit.7z.*")
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.True(sourceParts.Length >= 2, "夹具缺少多卷样本");

        string firstVolume = Path.Combine(Workspace, Path.GetFileName(sourceParts[0]));
        foreach (string part in sourceParts)
        {
            File.Copy(part, Path.Combine(Workspace, Path.GetFileName(part)));
        }
        string args = $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{firstVolume}\" -Json \"{LedgerPath}\" -NoQuery -NoExtract";

        var (exitCode, _) = RunTool(args);
        Assert.Equal(0, exitCode);
        JsonElement first = ReadTarget(firstVolume);
        Assert.Equal("found", first.GetProperty("status").GetString());
        Assert.Equal(sourceParts.Length, first.GetProperty("volumes").GetArrayLength());

        // 替换第二卷内容（保持文件名与长度，看内容身份是否生效）
        string secondVolume = Path.Combine(Workspace, Path.GetFileName(sourceParts[1]));
        byte[] original = File.ReadAllBytes(secondVolume);
        byte[] tampered = [.. original];
        tampered[^1] ^= 0xFF;
        File.WriteAllBytes(secondVolume, tampered);

        var (secondExit, _) = RunTool(args + " -Resume");
        Assert.Equal(0, secondExit);
        JsonElement second = ReadTarget(firstVolume);
        Assert.False(second.TryGetProperty("resumed", out _));
        Assert.NotEqual(
            first.GetProperty("targetIdentity").GetString(),
            second.GetProperty("targetIdentity").GetString());
    }

    /// <summary>反例：显式数字范围参数变了（0-3 → 0-9）——阶段输入指纹变化，必须重跑</summary>
    [Fact]
    public void ChangedRangeParameterRerunsStage()
    {
        string archive = fx.Archive("Secret.7z");
        string firstArgs = $"-F \"{archive}\" -Range 0 3 -NoFallback -Json \"{LedgerPath}\" -NoQuery -NoExtract -Effort Quick";

        var (exitCode, _) = RunTool(firstArgs);
        Assert.Equal(0, exitCode);

        string secondArgs = $"-F \"{archive}\" -Range 0 9 -NoFallback -Json \"{LedgerPath}\" -NoQuery -NoExtract -Effort Quick";
        var (secondExit, _) = RunTool(secondArgs + " -Resume");
        Assert.Equal(0, secondExit);

        JsonElement target = ReadTarget(archive);
        Assert.False(target.TryGetProperty("resumed", out _));
        JsonElement stage = target.GetProperty("stages").EnumerateArray()
            .Single(element => element.GetProperty("name").GetString() == "range:0-9");
        Assert.Equal(10, stage.GetProperty("attempts").GetInt64());
    }
}
