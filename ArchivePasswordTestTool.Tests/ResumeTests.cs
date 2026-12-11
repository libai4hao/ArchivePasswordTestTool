using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Resume 阶段级断点：账本读取、整包跳过、已完成阶段过滤、字典指纹与轨迹合并。
/// <para>
/// 这里锁定的是「哪些情况敢跳过」——跳错一次就等于漏测一个密码，
/// 所以每条边界（Timeout/Error 不跳、字典换了不跳、账本坏了降级）都要有断言。
/// </para>
/// </summary>
public sealed class ResumeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttResume{Guid.NewGuid():N}");

    public ResumeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string LedgerPath => Path.Combine(_dir, "ledger.json");

    private static LedgerDocument Document(params LedgerTarget[] targets) => new()
    {
        Targets = [.. targets],
        DictionaryFingerprint = "abc123",
    };

    private void WriteLedger(LedgerDocument document) => Ledger.Write(LedgerPath, document);

    private static LedgerTarget Target(
        string path, string status, string? password = null,
        string stage = "wordlist", long attempts = 42,
        params LedgerStage[] stages) => new()
    {
        Path = path,
        Name = Path.GetFileName(path),
        Status = status,
        Password = password,
        Stage = stage,
        Attempts = attempts,
        ElapsedSeconds = 1.5,
        Stages = [.. stages],
    };

    // ---- 读取与降级 ----

    [Fact]
    public void MissingLedgerDegradesWithReason()
    {
        Assert.False(ResumePlan.TryLoad(Path.Combine(_dir, "nope.json"), "abc123", out _, out string problem));
        Assert.Equal(Properties.Resources.ResumeNoLedger, problem);
    }

    [Fact]
    public void BrokenLedgerDegradesWithReason()
    {
        File.WriteAllText(LedgerPath, "{ not json");
        Assert.False(ResumePlan.TryLoad(LedgerPath, "abc123", out _, out string problem));
        Assert.Equal(Properties.Resources.ResumeLedgerInvalid, problem);
    }

    [Fact]
    public void LoadCountsFoundTargets()
    {
        WriteLedger(Document(
            Target(@"C:\a.7z", "found", "pw"),
            Target(@"C:\b.7z", "not-found"),
            Target(@"C:\c.zip", "found", "pw2")));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        Assert.Equal(2, plan.FoundCount);
        Assert.True(plan.StagesUsable);
    }

    // ---- 整包跳过 ----

    [Fact]
    public void FoundTargetIsSkippedAsWhole()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "found", "pw", "mask-6", 90,
            new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 42, ElapsedSeconds = 0.5, Engine = "gpu" },
            new LedgerStage { Name = "mask-6", Status = "Found", Attempts = 48, ElapsedSeconds = 1 })));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        Assert.True(plan.TryGetFound(path, out LedgerTarget previous));

        TestOutcome outcome = ResumePlan.ToFoundOutcome(path, previous);
        Assert.Equal("pw", outcome.Password);
        Assert.Equal(90, outcome.Tested);
        Assert.Equal("mask-6", outcome.Stage);
        Assert.Equal(StageStatus.Found, outcome.Status);
        Assert.True(outcome.Resumed);
        Assert.Equal(2, outcome.Stages!.Count);
    }

    /// <summary>not-found 的目标不能被当成「已找到」跳过</summary>
    [Fact]
    public void NotFoundTargetIsNotSkippedAsWhole()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found")));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        Assert.False(plan.TryGetFound(path, out _));
    }

    // ---- 阶段过滤 ----

    [Fact]
    public void OnlyExhaustedStagesAreCompleted()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found",
            stages:
            [
                new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 100 },
                new LedgerStage { Name = "mask-6", Status = "Timeout", Attempts = 10 },
                new LedgerStage { Name = "incremental-4", Status = "Error", Attempts = 0 },
            ])));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        IReadOnlyCollection<string> completed = plan.CompletedStages(path);
        Assert.Equal(["wordlist"], completed);
    }

    /// <summary>指纹变了（同路径换字典）：阶段跳过整体失效，否则「已耗尽」是错的</summary>
    [Fact]
    public void ChangedDictionaryDisablesStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found",
            stages: [new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 100 }])));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "different", out ResumePlan plan, out _));
        Assert.False(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path));
    }

    /// <summary>上一轮是 error：可能崩在某个阶段中间，阶段一律重跑</summary>
    [Fact]
    public void ErrorTargetDoesNotSkipStages()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "error",
            stages: [new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 100 }])));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        Assert.Empty(plan.CompletedStages(path));
    }

    // ---- 轨迹合并 ----

    [Fact]
    public void MergeRestoresSkippedStagesAndKeepsAttempts()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found", null, "wordlist", 100,
            new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 100, ElapsedSeconds = 2, Engine = "threads" })));

        Assert.True(ResumePlan.TryLoad(LedgerPath, "abc123", out ResumePlan plan, out _));
        Assert.True(plan.TryGetTarget(path, out LedgerTarget previous));

        var current = new TestOutcome(
            path, true, true, null, 30, TimeSpan.FromSeconds(1), "hash", null, null, "mask-6",
            [new StageOutcome("mask-6", StageStatus.Exhausted, 30, TimeSpan.FromSeconds(1), null)], StageStatus.Exhausted);

        TestOutcome merged = ResumePlan.MergePrevious(path, current, ["wordlist"], previous);

        Assert.Equal(["wordlist", "mask-6"], merged.Stages!.Select(stage => stage.Name));
        Assert.Equal(130, merged.Tested);
        Assert.True(merged.Resumed);
        // 未命中时阶段名保留最后一轮实际跑的那个
        Assert.Equal("mask-6", merged.Stage);
    }

    // ---- 指纹 ----

    [Fact]
    public void FingerprintTracksContentSizeAndIsStable()
    {
        string dict = Path.Combine(_dir, "d.txt");
        File.WriteAllText(dict, "a\nb\n");
        string? first = ResumePlan.Fingerprint([dict]);
        Assert.NotNull(first);
        Assert.Equal(first, ResumePlan.Fingerprint([dict]));

        File.WriteAllText(dict, "a\nb\nc\n");
        Assert.NotEqual(first, ResumePlan.Fingerprint([dict]));
    }

    [Fact]
    public void FingerprintIsNullWithoutFiles()
    {
        Assert.Null(ResumePlan.Fingerprint([]));
        Assert.Null(ResumePlan.Fingerprint([Path.Combine(_dir, "missing.txt")]));
    }

    // ---- 账本字段 ----

    [Fact]
    public void LedgerWritesFingerprintAndResumedFlag()
    {
        var options = new Options { DictionaryPaths = ["C:\\dicts\\a.txt"] };
        var outcome = new TestOutcome(
            @"C:\archives\Secret.7z", true, true, "pw", 5, TimeSpan.FromSeconds(1), "hash", null, null,
            "wordlist", null, StageStatus.Found, null, Resumed: true);

        LedgerDocument document = Ledger.Build([outcome], options, DateTimeOffset.Now, DateTimeOffset.Now, "abc123");
        string json = JsonSerializer.Serialize(document, LedgerJsonContext.Default.LedgerDocument);

        Assert.Contains("\"dictionaryFingerprint\": \"abc123\"", json);
        Assert.Contains("\"resumed\": true", json);
    }

    [Fact]
    public void LedgerOmitsResumedWhenFalseAndFingerprintWhenNull()
    {
        var options = new Options();
        var outcome = new TestOutcome(
            @"C:\archives\Secret.7z", true, true, null, 5, TimeSpan.FromSeconds(1), "hash", null, null,
            "wordlist", null, StageStatus.Exhausted);

        LedgerDocument document = Ledger.Build([outcome], options, DateTimeOffset.Now, DateTimeOffset.Now);
        string json = JsonSerializer.Serialize(document, LedgerJsonContext.Default.LedgerDocument);

        Assert.DoesNotContain("resumed", json);
        Assert.DoesNotContain("dictionaryFingerprint", json);
    }

    // ---- 参数校验 ----

    [Fact]
    public void ResumeWithoutJsonIsRejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => Options.Parse(["-F", @"C:\archives\Secret.7z", "-Resume"]));
        Assert.Equal(Properties.Resources.ResumeRequiresJson, exception.Message);
    }

    [Fact]
    public void ResumeWithJsonParses()
    {
        string dict = Path.Combine(_dir, "d.txt");
        File.WriteAllText(dict, "a\nb\n");
        string archive = Path.Combine(_dir, "a.7z");
        File.WriteAllBytes(archive, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);
        Options options = Options.Parse(["-F", archive, "-D", dict, "-Resume", "-Json", LedgerPath]);
        Assert.True(options.Resume);
        Assert.Equal(Path.GetFullPath(LedgerPath), options.JsonPath);
    }
}
