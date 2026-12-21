using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 结构化账本（-Json）：状态口径、计数、字段映射、原子落盘与逐包重写。
/// <para>
/// 账本是无人值守场景唯一可信的机器可读结果，因此测试直接锁定 JSON 字段名
/// （camelCase）——改字段名等于破坏所有下游 jq 脚本。
/// </para>
/// </summary>
public sealed class LedgerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttLedger{Guid.NewGuid():N}");

    public LedgerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static TestOutcome Outcome(
        string name = "Secret.7z",
        string? password = "pw",
        bool encrypted = true,
        string? error = null,
        StageStatus status = StageStatus.Exhausted,
        ArchiveProbe? probe = null,
        ExtractOutcome? extract = null,
        IReadOnlyList<StageOutcome>? stages = null,
        string stage = "wordlist",
        bool inconclusive = false) =>
        new(Path.Combine("C:\\archives", name), true, encrypted, password, 42, TimeSpan.FromSeconds(1.5),
            "hash", error, extract, stage, stages, status,
            probe ?? new ArchiveProbe("7z", encrypted, false, 3, 1, 2048),
            Inconclusive: inconclusive);

    // ---- 状态口径 ----

    [Theory]
    [InlineData(true, "pw", null, "Found", "found")]
    [InlineData(true, null, null, "Exhausted", "not-found")]
    [InlineData(false, null, null, "Skipped", "skipped")]
    [InlineData(true, "pw", null, "PasswordMismatch", "password-mismatch")]
    [InlineData(true, null, "boom", "Exhausted", "error")]
    public void StatusUsesResultNotFailureKind(
        bool encrypted, string? password, string? error, string status, string expected)
    {
        // Theory 数据只能用公共类型：StageStatus 是 internal，按名字解析
        var parsed = Enum.Parse<StageStatus>(status);
        Assert.Equal(expected, Ledger.StatusOf(Outcome(password: password, encrypted: encrypted, error: error, status: parsed)));
    }

    /// <summary>未加密的包状态是 skipped，不是 not-found——「没有密码」与「没找到密码」不能混</summary>
    [Fact]
    public void UnencryptedIsSkippedEvenWithEmptyPassword()
    {
        TestOutcome outcome = Outcome(password: null, encrypted: false, status: StageStatus.Skipped);
        Assert.Equal("skipped", Ledger.StatusOf(outcome));
    }

    // ---- 文档构建 ----

    [Fact]
    public void BuildAggregatesCountsAndMapsEveryField()
    {
        var options = new Options
        {
            DictionaryPaths = ["C:\\dicts\\a.txt", "C:\\dicts\\b.txt"],
            Effort = Effort.Quick,
            BudgetSeconds = 600,
            StrictExitCodes = true,
        };
        var started = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(8));
        var stages = new List<StageOutcome>
        {
            new("wordlist", StageStatus.Exhausted, 10, TimeSpan.FromSeconds(0.5), null),
            new("mask-6", StageStatus.Found, 32, TimeSpan.FromSeconds(1), "pw"),
        };
        var extract = new ExtractOutcome("C:\\out\\Secret", 4, 900, ["../evil"], null);

        LedgerDocument document = Ledger.Build(
            [
                Outcome(stages: stages, stage: "mask-6", extract: extract),
                Outcome(name: "Other.7z", password: null),
                Outcome(name: "Plain.zip", password: null, encrypted: false, status: StageStatus.Skipped),
            ],
            options,
            started,
            started.AddSeconds(12.5));

        Assert.Equal("ArchivePasswordTestTool", document.Tool);
        Assert.Equal(Program.VersionText, document.Version);
        Assert.Equal("quick", document.Effort);
        Assert.Equal(600, document.BudgetSeconds);
        Assert.True(document.StrictExitCodes);
        Assert.Equal(2, document.Dictionaries.Count);
        Assert.Equal(12.5, document.ElapsedSeconds);

        Assert.Equal(1, document.Counts.Found);
        Assert.Equal(1, document.Counts.NotFound);
        Assert.Equal(1, document.Counts.Skipped);
        Assert.Equal(0, document.Counts.Error);
        Assert.Equal(0, document.Counts.Mismatch);

        LedgerTarget first = document.Targets[0];
        Assert.Equal("Secret.7z", first.Name);
        Assert.Equal("found", first.Status);
        Assert.Equal("pw", first.Password);
        Assert.Equal(42, first.Attempts);
        Assert.Equal(1.5, first.ElapsedSeconds);
        Assert.Equal("7z", first.Probe!.Format);
        Assert.Equal(3u, first.Probe.Members);
        Assert.Equal(2, first.Stages.Count);
        Assert.Equal("mask-6", first.Stages[1].Name);
        Assert.True(first.Extract!.Ok);
        Assert.Equal(4, first.Extract.FileCount);
        Assert.Equal(1, first.Extract.Skipped);
    }

    [Fact]
    public void FailedOutcomeCarriesReasonAndNoProbe()
    {
        TestOutcome failed = TestOutcome.Failed("C:\\archives\\Broken.7z", "格式不识别");
        LedgerDocument document = Ledger.Build([failed], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);

        Assert.Equal("error", document.Targets[0].Status);
        Assert.Equal("格式不识别", document.Targets[0].Reason);
        Assert.Null(document.Targets[0].Probe);
        Assert.Equal(1, document.Counts.Error);
    }

    /// <summary>-Scan 的目标既不是命中也不是未找到：状态与计数都必须单独成类</summary>
    [Fact]
    public void ScannedOutcomeHasOwnStatusAndCount()
    {
        var scanned = new TestOutcome(
            "C:\\archives\\Scan.7z", true, true, null, 0, TimeSpan.Zero, "",
            null, null, "", null, StageStatus.Scanned, new ArchiveProbe("7z", true, false, 2, 1, 100));

        LedgerDocument document = Ledger.Build([scanned], new Options { Scan = true }, DateTimeOffset.Now, DateTimeOffset.Now);

        Assert.Equal("scanned", document.Targets[0].Status);
        Assert.Equal(1, document.Counts.Scanned);
        Assert.Equal(0, document.Counts.Found);
        Assert.Equal(0, document.Counts.NotFound);
    }

    /// <summary>阶段执行器（engine）是排查「为什么这包慢」的第一线索，必须进账本</summary>
    [Fact]
    public void StageEngineIsMappedIntoLedger()
    {
        var stages = new List<StageOutcome>
        {
            new("online", StageStatus.Exhausted, 1, TimeSpan.FromMilliseconds(5), null, "online"),
            new("wordlist", StageStatus.Found, 100, TimeSpan.FromSeconds(2), "pw", "fastfilter"),
            new("mask-6", StageStatus.Exhausted, 1000, TimeSpan.FromSeconds(3), null, "multiprocess"),
        };

        LedgerDocument document = Ledger.Build(
            [Outcome(stages: stages)], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);

        Assert.Equal("fastfilter", document.Targets[0].Stages[1].Engine);
        Assert.Equal("multiprocess", document.Targets[0].Stages[2].Engine);
    }

    // ---- 落盘 ----

    [Fact]
    public void WriteIsAtomicAndCamelCased()
    {
        string path = Path.Combine(_dir, "nested", "ledger.json");
        LedgerDocument document = Ledger.Build([Outcome()], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);

        Ledger.Write(path, document);

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));

        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = parsed.RootElement;
        Assert.Equal("ArchivePasswordTestTool", root.GetProperty("tool").GetString());
        Assert.Equal(1, root.GetProperty("counts").GetProperty("found").GetInt32());

        JsonElement target = root.GetProperty("targets")[0];
        Assert.Equal("found", target.GetProperty("status").GetString());
        Assert.Equal("7z", target.GetProperty("probe").GetProperty("format").GetString());
        Assert.Equal(3, target.GetProperty("probe").GetProperty("members").GetInt32());
        Assert.Equal("pw", target.GetProperty("password").GetString());
    }

    [Fact]
    public void WriteOverwritesPreviousDocumentWithoutLeftoverTemp()
    {
        string path = Path.Combine(_dir, "ledger.json");
        Ledger.Write(path, Ledger.Build([Outcome()], new Options(), DateTimeOffset.Now, DateTimeOffset.Now));
        Ledger.Write(path, Ledger.Build([Outcome(), Outcome(name: "b.7z")], new Options(), DateTimeOffset.Now, DateTimeOffset.Now));

        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(2, parsed.RootElement.GetProperty("targets").GetArrayLength());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void WriterRewritesAfterEachTarget()
    {
        string path = Path.Combine(_dir, "ledger.json");
        var writer = new LedgerWriter(path, new Options());

        writer.Add(Outcome());
        using (JsonDocument first = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(1, first.RootElement.GetProperty("targets").GetArrayLength());
        }

        writer.Add(Outcome(name: "Second.7z", password: null));
        using JsonDocument second = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(2, second.RootElement.GetProperty("targets").GetArrayLength());
        Assert.Equal(1, second.RootElement.GetProperty("counts").GetProperty("notFound").GetInt32());
    }

    // ---- -Json 参数校验 ----

    [Fact]
    public void JsonFlagWithoutValueThrows() =>
        Assert.Throws<ArgumentException>(() => Options.ParseJsonPath(["-Json"]));

    [Fact]
    public void JsonFlagPointingAtDirectoryThrows() =>
        Assert.Throws<ArgumentException>(() => Options.ParseJsonPath(["-Json", _dir]));

    [Fact]
    public void JsonFlagAcceptsFilePathWithQuotes()
    {
        string path = Path.Combine(_dir, "out.json");
        Assert.Equal(path, Options.ParseJsonPath(["-Json", $"\"{path}\""]));
    }

    [Fact]
    public void MissingJsonFlagIsNull() =>
        Assert.Null(Options.ParseJsonPath(["-D", "x.txt"]));

    // ---- M10 可观测性字段（可选，兼容旧账本） ----

    [Fact]
    public void RunIdIsOptionalAndSerializedWhenProvided()
    {
        LedgerDocument without = Ledger.Build([Outcome()], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);
        Assert.Null(without.RunId);

        string path = Path.Combine(_dir, "with-run-id.json");
        Ledger.Write(path, Ledger.Build(
            [Outcome()], new Options(), DateTimeOffset.Now, DateTimeOffset.Now, runId: "run-abc123"));
        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("run-abc123", parsed.RootElement.GetProperty("runId").GetString());

        string legacyPath = Path.Combine(_dir, "without-run-id.json");
        Ledger.Write(legacyPath, Ledger.Build([Outcome()], new Options(), DateTimeOffset.Now, DateTimeOffset.Now));
        using JsonDocument legacy = JsonDocument.Parse(File.ReadAllText(legacyPath));
        Assert.False(legacy.RootElement.TryGetProperty("runId", out _));
    }

    [Fact]
    public void StageWorkerCountersAreOptionalAndMappedIntoJson()
    {
        var stages = new List<StageOutcome>
        {
            new("wordlist", StageStatus.Exhausted, 100, TimeSpan.FromSeconds(1), null, "multiprocess"),
            new("mask-6", StageStatus.Exhausted, 200, TimeSpan.FromSeconds(2), null, "multiprocess",
                WorkerFailures: 2, RequeuedBatches: 3, RequeuedPasswords: 17),
        };

        string path = Path.Combine(_dir, "counters.json");
        Ledger.Write(path, Ledger.Build([Outcome(stages: stages)], new Options(), DateTimeOffset.Now, DateTimeOffset.Now));

        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement stage0 = parsed.RootElement.GetProperty("targets")[0].GetProperty("stages")[0];
        Assert.False(stage0.TryGetProperty("workerFailures", out _));
        Assert.False(stage0.TryGetProperty("requeuedBatches", out _));
        Assert.False(stage0.TryGetProperty("requeuedPasswords", out _));

        JsonElement stage1 = parsed.RootElement.GetProperty("targets")[0].GetProperty("stages")[1];
        Assert.Equal(2, stage1.GetProperty("workerFailures").GetInt32());
        Assert.Equal(3, stage1.GetProperty("requeuedBatches").GetInt32());
        Assert.Equal(17, stage1.GetProperty("requeuedPasswords").GetInt32());
    }

    [Fact]
    public void LedgerWriterCarriesRunIdIntoEveryRewrite()
    {
        string path = Path.Combine(_dir, "writer-run-id.json");
        var writer = new LedgerWriter(path, new Options(), runId: "run-writer-1");

        writer.Add(Outcome());
        using (JsonDocument first = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal("run-writer-1", first.RootElement.GetProperty("runId").GetString());
        }

        writer.Add(Outcome(name: "Second.7z"));
        using JsonDocument second = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("run-writer-1", second.RootElement.GetProperty("runId").GetString());
    }

    // ---- H1：快筛不确定语义（inconclusive / ExhaustedBySignature / 计数） ----

    [Fact]
    public void InconclusiveOutcomeKeepsNotFoundStatusButIsMarkedSeparately()
    {
        var stages = new List<StageOutcome>
        {
            new("wordlist", StageStatus.ExhaustedBySignature, 41, TimeSpan.FromSeconds(0.2), null,
                "fastfilter", "stage-wordlist", "fp-1", FastFilterTested: 41),
        };

        TestOutcome inconclusiveOutcome = Outcome(password: null, stages: stages, status: StageStatus.ExhaustedBySignature, inconclusive: true);
        Assert.Equal("not-found", Ledger.StatusOf(inconclusiveOutcome));

        string path = Path.Combine(_dir, "inconclusive.json");
        Ledger.Write(path, Ledger.Build(
            [inconclusiveOutcome, Outcome(name: "Confirmed.7z", password: null)],
            new Options(), DateTimeOffset.Now, DateTimeOffset.Now));

        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = parsed.RootElement;
        Assert.Equal(2, root.GetProperty("counts").GetProperty("notFound").GetInt32());
        Assert.Equal(1, root.GetProperty("counts").GetProperty("inconclusive").GetInt32());

        JsonElement first = root.GetProperty("targets")[0];
        Assert.Equal("not-found", first.GetProperty("status").GetString());
        Assert.True(first.GetProperty("inconclusive").GetBoolean());
        JsonElement stage = first.GetProperty("stages")[0];
        Assert.Equal("ExhaustedBySignature", stage.GetProperty("status").GetString());
        Assert.Equal(41, stage.GetProperty("fastFilterTested").GetInt64());
        Assert.False(stage.TryGetProperty("fullDecodeTested", out _));
        Assert.False(stage.TryGetProperty("fastFilterFallback", out _));

        JsonElement second = root.GetProperty("targets")[1];
        Assert.False(second.TryGetProperty("inconclusive", out _));
    }

    [Fact]
    public void ConfirmedNotFoundDoesNotIncrementInconclusiveCount()
    {
        LedgerDocument document = Ledger.Build(
            [Outcome(password: null)], new Options(), DateTimeOffset.Now, DateTimeOffset.Now);

        Assert.Equal(1, document.Counts.NotFound);
        Assert.Equal(0, document.Counts.Inconclusive);
        string path = Path.Combine(_dir, "confirmed.json");
        Ledger.Write(path, document);
        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(parsed.RootElement.GetProperty("counts").TryGetProperty("inconclusive", out _));
    }

    [Fact]
    public void FastFilterFallbackCountersAreMappedIntoJsonWhenPresent()
    {
        var stages = new List<StageOutcome>
        {
            new("wordlist", StageStatus.Found, 80, TimeSpan.FromSeconds(2), "pw", "multiprocess",
                FastFilterTested: 40, FullDecodeTested: 40, FastFilterFallback: true),
        };

        string path = Path.Combine(_dir, "fallback-counters.json");
        Ledger.Write(path, Ledger.Build([Outcome(stages: stages)], new Options(), DateTimeOffset.Now, DateTimeOffset.Now));

        using JsonDocument parsed = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement stage = parsed.RootElement.GetProperty("targets")[0].GetProperty("stages")[0];
        Assert.Equal(40, stage.GetProperty("fastFilterTested").GetInt64());
        Assert.Equal(40, stage.GetProperty("fullDecodeTested").GetInt64());
        Assert.True(stage.GetProperty("fastFilterFallback").GetBoolean());
    }

    // ---- H7：大批次账本节流 ----

    [Fact]
    public void LargeBatchThrottlesWritesAndFlushesOnBatchAndInterval()
    {
        string path = Path.Combine(_dir, "throttled.json");
        DateTimeOffset clock = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var writer = new LedgerWriter(path, new Options(), expectedTargets: 1000, clock: () => clock);

        Assert.True(writer.Throttled);

        // 前 24 个目标只攒不写
        for (int i = 0; i < 24; i++)
        {
            writer.Add(Outcome(name: $"t{i}.7z"));
        }
        Assert.False(File.Exists(path), "大批次模式不应每完成一个目标就整体重写");

        // 第 25 个触发一次落盘
        writer.Add(Outcome(name: "t24.7z"));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(25, doc.RootElement.GetProperty("targets").GetArrayLength());
        }

        // 下一个目标未满批、未超时：文件里仍是 25 个
        writer.Add(Outcome(name: "t25.7z"));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(25, doc.RootElement.GetProperty("targets").GetArrayLength());
        }

        // 距上次落盘超过 5 秒：下一个目标强制落盘
        clock = clock.AddSeconds(6);
        writer.Add(Outcome(name: "t26.7z"));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(27, doc.RootElement.GetProperty("targets").GetArrayLength());
        }

        // 收尾 Flush 把最后未落盘的目标补上（这里没有新增但调用必须安全）
        writer.Flush();
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(27, doc.RootElement.GetProperty("targets").GetArrayLength());
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        writer.Add(Outcome(name: "t27.7z"));
        writer.Flush();
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(28, doc.RootElement.GetProperty("targets").GetArrayLength());
        }
    }

    [Fact]
    public void SmallBatchKeepsWritingAfterEveryTarget()
    {
        string path = Path.Combine(_dir, "small-batch.json");
        var writer = new LedgerWriter(path, new Options(), expectedTargets: LedgerWriter.ThrottleTargetThreshold);

        Assert.False(writer.Throttled);
        writer.Add(Outcome(name: "only.7z"));

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, doc.RootElement.GetProperty("targets").GetArrayLength());
    }
}
