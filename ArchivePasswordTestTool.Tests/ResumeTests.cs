using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Resume（Manifest v2）计划层：账本读取、整包跳过、已完成阶段过滤、轨迹合并与账本字段。
/// <para>
/// 这里锁定的是「哪些情况敢跳过」——跳错一次就等于漏测一个密码。
/// v2 起所有跳过都必须有内容级指纹支撑，缺失/不一致一律 fail-closed。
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

    private static readonly ResumeContext Context = new("plan-abc", "dict-fp-abc", HasDictionary: true);

    private static readonly ArchiveIdentity IdentityA = new("identity-A", [new LedgerVolume { Name = "Secret.7z", Length = 100 }]);

    private static LedgerManifest Manifest(ResumeContext? context = null)
    {
        ResumeContext ctx = context ?? Context;
        return new LedgerManifest
        {
            StageCatalogVersion = ResumeManifest.StageCatalogVersion,
            CandidatePlanFingerprint = ctx.CandidatePlanFingerprint,
            DictionarySetFingerprint = ctx.DictionarySetFingerprint,
        };
    }

    private static LedgerDocument Document(params LedgerTarget[] targets) => new()
    {
        SchemaVersion = ResumeManifest.SchemaVersion,
        Manifest = Manifest(),
        Targets = [.. targets],
        DictionaryFingerprint = "abc123",
    };

    private void WriteLedger(LedgerDocument document) => Ledger.Write(LedgerPath, document);

    private static LedgerTarget Target(
        string path, string status, string? password = null,
        string stage = "wordlist", long attempts = 42,
        string targetIdentity = "identity-A",
        params LedgerStage[] stages) => new()
    {
        Path = path,
        Name = Path.GetFileName(path),
        Status = status,
        Password = password,
        Stage = stage,
        Attempts = attempts,
        ElapsedSeconds = 1.5,
        TargetIdentity = targetIdentity,
        Stages = [.. stages],
    };

    private static LedgerStage Stage(
        string id, string status = "Exhausted", long attempts = 100, string fingerprint = "fp-" + "id") => new()
    {
        Name = id,
        StageId = id,
        Status = status,
        Attempts = attempts,
        InputFingerprint = fingerprint,
    };

    private bool Load(out ResumePlan plan, ResumeContext? context = null) =>
        ResumePlan.TryLoad(LedgerPath, context ?? Context, out plan, out _);

    // ---- 读取与降级 ----

    [Fact]
    public void MissingLedgerDegradesWithReason()
    {
        Assert.False(ResumePlan.TryLoad(Path.Combine(_dir, "nope.json"), Context, out _, out string problem));
        Assert.Equal(Properties.Resources.ResumeNoLedger, problem);
    }

    [Fact]
    public void BrokenLedgerDegradesWithReason()
    {
        File.WriteAllText(LedgerPath, "{ not json");
        Assert.False(ResumePlan.TryLoad(LedgerPath, Context, out _, out string problem));
        Assert.Equal(Properties.Resources.ResumeLedgerInvalid, problem);
    }

    /// <summary>
    /// 语法有效但结构非法的账本（null 集合、null 目标/阶段项、空目标、未知 schema 版本）：
    /// 必须按「账本无效」降级为新批次，绝不允许异常逃出续跑入口（否则整批任务直接崩溃）。
    /// </summary>
    [Theory]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":null}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"}}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[]}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[null]}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[{"path":"C:/archives/Secret.7z","status":"found","password":"pw","targetIdentity":"identity-A","stages":null}]}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[{"path":"C:/archives/Secret.7z","status":"not-found","targetIdentity":"identity-A","stages":null}]}
        """)]
    [InlineData("""
        {"schemaVersion":2,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[{"path":"C:/archives/Secret.7z","status":"not-found","targetIdentity":"identity-A","stages":[null]}]}
        """)]
    [InlineData("""
        {"schemaVersion":3,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[{"path":"C:/archives/Secret.7z","status":"found","password":"pw","targetIdentity":"identity-A","stages":[{"name":"wordlist","stageId":"wordlist","status":"Exhausted","attempts":100,"inputFingerprint":"fp-w"}]}]}
        """)]
    [InlineData("""
        {"schemaVersion":-1,"manifest":{"stageCatalogVersion":"stage-catalog-2","candidatePlanFingerprint":"plan-abc","dictionarySetFingerprint":"dict-fp-abc"},"targets":[{"path":"C:/archives/Secret.7z","status":"not-found","stages":[]}]}
        """)]
    public void StructurallyBrokenLedgerDegradesInsteadOfThrowing(string json)
    {
        File.WriteAllText(LedgerPath, json);

        Exception? exception = Record.Exception(() =>
        {
            Assert.False(ResumePlan.TryLoad(LedgerPath, Context, out _, out string problem));
            Assert.Equal(Properties.Resources.ResumeLedgerInvalid, problem);
        });

        Assert.Null(exception);
    }

    /// <summary>旧版无 manifest 账本（schemaVersion 0/1）仍可按历史记录只读加载，但不得跳过任何目标或阶段</summary>
    [Fact]
    public void LegacySchemaWithoutManifestLoadsReadOnly()
    {
        File.WriteAllText(LedgerPath, """
            {"schemaVersion":1,"targets":[{"path":"C:/archives/Secret.7z","status":"found","password":"pw","targetIdentity":"identity-A","stages":[]}]}
            """);

        Assert.True(ResumePlan.TryLoad(LedgerPath, Context, out ResumePlan plan, out _));
        Assert.True(plan.Legacy);
        Assert.False(plan.StagesUsable);
        Assert.False(plan.TryGetFound("C:/archives/Secret.7z", IdentityA, out _));
    }

    [Fact]
    public void LoadCountsFoundTargets()
    {
        WriteLedger(Document(
            Target(@"C:\a.7z", "found", "pw"),
            Target(@"C:\b.7z", "not-found"),
            Target(@"C:\c.zip", "found", "pw2")));

        Assert.True(Load(out ResumePlan plan));
        Assert.Equal(2, plan.FoundCount);
        Assert.True(plan.StagesUsable);
        Assert.False(plan.Legacy);
    }

    // ---- 整包跳过（必须归档身份一致） ----

    [Fact]
    public void FoundTargetIsSkippedAsWhole()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "found", "pw", "mask-6", 90,
            stages:
            [
                Stage("wordlist", "Exhausted", 42, "fp-wordlist"),
                Stage("mask-6", "Found", 48, "fp-mask"),
            ])));

        Assert.True(Load(out ResumePlan plan));
        Assert.True(plan.TryGetFound(path, IdentityA, out LedgerTarget previous));

        TestOutcome outcome = ResumePlan.ToFoundOutcome(path, previous);
        Assert.Equal("pw", outcome.Password);
        Assert.Equal(90, outcome.Tested);
        Assert.Equal("mask-6", outcome.Stage);
        Assert.Equal(StageStatus.Found, outcome.Status);
        Assert.True(outcome.Resumed);
        Assert.Equal(2, outcome.Stages!.Count);
        Assert.Equal("identity-A", outcome.TargetIdentity);
        // 阶段身份随轨迹保留：下一次续跑仍认得出阶段输入
        Assert.Equal("fp-wordlist", outcome.Stages![0].InputFingerprint);
    }

    /// <summary>not-found 的目标不能被当成「已找到」跳过</summary>
    [Fact]
    public void NotFoundTargetIsNotSkippedAsWhole()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found")));

        Assert.True(Load(out ResumePlan plan));
        Assert.False(plan.TryGetFound(path, IdentityA, out _));
    }

    /// <summary>同路径但归档身份变了：不得复用旧密码（报告 3.1 反例 1）</summary>
    [Fact]
    public void ChangedArchiveIdentityDoesNotReuseFoundPassword()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "found", "pw")));

        Assert.True(Load(out ResumePlan plan));
        Assert.False(plan.TryGetFound(path, new ArchiveIdentity("identity-B", [new LedgerVolume { Name = "Secret.7z", Length = 100 }]), out _));
    }

    /// <summary>目标缺 TargetIdentity（例如身份计算失败时写入的账本）：不得跳过（反例 9）</summary>
    [Fact]
    public void MissingTargetIdentityFailsClosed()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "found", "pw", targetIdentity: "")));

        Assert.True(Load(out ResumePlan plan));
        Assert.False(plan.TryGetFound(path, IdentityA, out _));
    }

    /// <summary>旧版账本（无 schemaVersion 2 / 无 manifest）：只读历史，不跳过任何目标或阶段（反例 9）</summary>
    [Fact]
    public void LegacyLedgerIsReadOnlyHistory()
    {
        var path = @"C:\archives\Secret.7z";
        var legacy = new LedgerDocument
        {
            DictionaryFingerprint = "abc123",
            Targets =
            [
                Target(path, "found", "pw", targetIdentity: ""),
                Target(@"C:\archives\Other.7z", "not-found",
                    stages: [new LedgerStage { Name = "wordlist", Status = "Exhausted", Attempts = 100 }]),
            ],
        };
        WriteLedger(legacy);

        Assert.True(Load(out ResumePlan plan));
        Assert.True(plan.Legacy);
        Assert.False(plan.StagesUsable);
        Assert.False(plan.TryGetFound(path, IdentityA, out _));
        Assert.Empty(plan.CompletedStages(@"C:\archives\Other.7z", IdentityA));
    }

    // ---- 阶段过滤 ----

    [Fact]
    public void OnlyExhaustedStagesWithIdentityAndFingerprintAreCompleted()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found",
            stages:
            [
                Stage("wordlist", "Exhausted", 100, "fp-w"),
                Stage("mask-6", "Timeout", 10, "fp-m"),
                Stage("incremental-4", "Error", 0, "fp-i"),
                // 缺 StageId / 输入指纹的旧式阶段：不得跳过
                new LedgerStage { Name = "pin-4", Status = "Exhausted", Attempts = 1 },
                new LedgerStage { Name = "pin-6", StageId = "pin-6", Status = "Exhausted", Attempts = 1 },
            ])));

        Assert.True(Load(out ResumePlan plan));
        IReadOnlyDictionary<string, string> completed = plan.CompletedStages(path, IdentityA);
        Assert.Equal(["wordlist"], completed.Keys);
        Assert.Equal("fp-w", completed["wordlist"]);
    }

    /// <summary>
    /// H1：快筛按签名否决整份字典的阶段同样算「跑完」，续跑时不应再重跑；
    /// 若本轮改用 -FallbackFullDecode，候选计划指纹变化会让整个阶段表失效（另有测试守着）。
    /// </summary>
    [Fact]
    public void ExhaustedBySignatureStageIsTreatedAsCompleted()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found",
            stages: [Stage("wordlist", "ExhaustedBySignature", 41, "fp-w")])));

        Assert.True(Load(out ResumePlan plan));
        IReadOnlyDictionary<string, string> completed = plan.CompletedStages(path, IdentityA);
        Assert.Equal("fp-w", completed["wordlist"]);
    }

    /// <summary>字典内容指纹变了（同路径换字典）：阶段跳过整体失效，否则「已耗尽」是错的</summary>
    [Fact]
    public void ChangedDictionaryDisablesStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")])));

        Assert.True(Load(out ResumePlan plan, new ResumeContext("plan-abc", "different", HasDictionary: true)));
        Assert.False(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path, IdentityA));
    }

    /// <summary>有字典却算不出内容指纹（文件消失/不可读）：fail-closed</summary>
    [Fact]
    public void UnhashableDictionaryFailsClosed()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")])));

        Assert.True(Load(out ResumePlan plan, new ResumeContext("plan-abc", null, HasDictionary: true)));
        Assert.False(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path, IdentityA));
    }

    /// <summary>候选计划（掩码/范围/规则/内置库…）变了：阶段跳过整体失效</summary>
    [Fact]
    public void ChangedCandidatePlanDisablesStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found", stages: [Stage("mask-llll", "Exhausted", 100, "fp-m")])));

        Assert.True(Load(out ResumePlan plan, new ResumeContext("plan-OTHER", "dict-fp-abc", HasDictionary: true)));
        Assert.False(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path, IdentityA));
    }

    /// <summary>阶段目录版本变了（阶段定义升级）：阶段跳过整体失效</summary>
    [Fact]
    public void ChangedStageCatalogDisablesStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        LedgerDocument document = Document(Target(path, "not-found", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")]));
        document.Manifest!.StageCatalogVersion = "stage-catalog-old";
        WriteLedger(document);

        Assert.True(Load(out ResumePlan plan));
        Assert.False(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path, IdentityA));
    }

    /// <summary>归档身份变了：阶段一并不跳（反例 1/2/3 的计划层保障）</summary>
    [Fact]
    public void ChangedTargetIdentityDisablesStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")])));

        Assert.True(Load(out ResumePlan plan));
        Assert.True(plan.StagesUsable);
        Assert.Empty(plan.CompletedStages(path, new ArchiveIdentity("identity-B", [])));
        Assert.Empty(plan.CompletedStages(path, identity: null));
    }

    /// <summary>上一轮是 error：可能崩在某个阶段中间，阶段一律重跑</summary>
    [Fact]
    public void ErrorTargetDoesNotSkipStages()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "error", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")])));

        Assert.True(Load(out ResumePlan plan));
        Assert.Empty(plan.CompletedStages(path, IdentityA));
    }

    /// <summary>完全相同任务：阶段跳过仍可用（反例 10 的计划层保障）</summary>
    [Fact]
    public void MatchingManifestAndIdentityStillAllowStageSkipping()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(path, "not-found", stages: [Stage("wordlist", "Exhausted", 100, "fp-w")])));

        Assert.True(Load(out ResumePlan plan));
        Assert.True(plan.StagesUsable);
        Assert.Equal("fp-w", plan.CompletedStages(path, IdentityA)["wordlist"]);
    }

    // ---- 轨迹合并 ----

    [Fact]
    public void MergeRestoresSkippedStagesAndKeepsAttempts()
    {
        var path = @"C:\archives\Secret.7z";
        WriteLedger(Document(Target(
            path, "not-found", null, "wordlist", 100, "identity-A",
            Stage("wordlist", "Exhausted", 100, "fp-w"))));

        Assert.True(Load(out ResumePlan plan));
        Assert.True(plan.TryGetTarget(path, out LedgerTarget previous));

        var current = new TestOutcome(
            path, true, true, null, 30, TimeSpan.FromSeconds(1), "hash", null, null, "mask-6",
            [new StageOutcome("mask-6", StageStatus.Exhausted, 30, TimeSpan.FromSeconds(1), null, "threads", "mask-6", "fp-m")],
            StageStatus.Exhausted, TargetIdentity: "identity-A", SkippedStageIds: ["wordlist"]);

        TestOutcome merged = ResumePlan.MergePrevious(path, current, ["wordlist"], previous);

        Assert.Equal(["wordlist", "mask-6"], merged.Stages!.Select(stage => stage.Name));
        Assert.Equal(130, merged.Tested);
        Assert.True(merged.Resumed);
        // 未命中时阶段名保留最后一轮实际跑的那个；合并回来的阶段保留 StageId 与输入指纹
        Assert.Equal("mask-6", merged.Stage);
        Assert.Equal("wordlist", merged.Stages![0].StageId);
        Assert.Equal("fp-w", merged.Stages![0].InputFingerprint);
    }

    // ---- 旧版短指纹（兼容字段） ----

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

        LedgerDocument document = Ledger.Build(
            [outcome], options, DateTimeOffset.Now, DateTimeOffset.Now, "abc123", Manifest());
        string json = JsonSerializer.Serialize(document, LedgerJsonContext.Default.LedgerDocument);

        Assert.Contains("\"dictionaryFingerprint\": \"abc123\"", json);
        Assert.Contains("\"resumed\": true", json);
        Assert.Contains($"\"schemaVersion\": {ResumeManifest.SchemaVersion}", json);
        Assert.Contains("\"candidatePlanFingerprint\": \"plan-abc\"", json);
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

    [Fact]
    public void LedgerMapsIdentityAndStageFingerprints()
    {
        var outcome = new TestOutcome(
            @"C:\archives\Secret.7z", true, true, null, 5, TimeSpan.FromSeconds(1), "hash", null, null,
            "wordlist",
            [new StageOutcome("wordlist", StageStatus.Exhausted, 5, TimeSpan.FromSeconds(1), null, "threads", "wordlist", "fp-w")],
            StageStatus.Exhausted,
            TargetIdentity: "identity-A",
            Volumes: [new LedgerVolume { Name = "Secret.7z", Length = 100 }]);

        LedgerDocument document = Ledger.Build([outcome], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);
        string json = JsonSerializer.Serialize(document, LedgerJsonContext.Default.LedgerDocument);

        Assert.Equal("identity-A", document.Targets[0].TargetIdentity);
        Assert.Single(document.Targets[0].Volumes!);
        Assert.Equal("wordlist", document.Targets[0].Stages[0].StageId);
        Assert.Equal("fp-w", document.Targets[0].Stages[0].InputFingerprint);
        Assert.Contains("\"targetIdentity\": \"identity-A\"", json);
        Assert.Contains("\"inputFingerprint\": \"fp-w\"", json);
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