using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// Manifest v2 的内容级指纹反例集（报告 §3.1 的 10 条反例中可在单元层覆盖的部分）：
/// 任何「同样路径/同样长度/同样时间戳，但内容或候选参数变了」的情况都必须让身份/指纹变化；
/// 完全相同的输入必须稳定。
/// </summary>
public sealed class ResumeIdentityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttIdentity{Guid.NewGuid():N}");

    public ResumeIdentityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Write(string name, byte[] bytes, DateTime? lastWriteUtc = null)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        if (lastWriteUtc is { } time)
        {
            File.SetLastWriteTimeUtc(path, time);
        }
        return path;
    }

    // ---- 归档身份：内容、长度、分卷集合 ----

    [Fact]
    public void SameArchiveIsStable()
    {
        string path = Write("a.7z", [1, 2, 3, 4]);

        ArchiveIdentity? first = ArchiveIdentity.TryCompute(path);
        ArchiveIdentity? second = ArchiveIdentity.TryCompute(path);

        Assert.NotNull(first);
        Assert.Equal(first!.Fingerprint, second!.Fingerprint);
        Assert.Single(first.Volumes);
        Assert.Equal(4, first.Volumes[0].Length);
    }

    /// <summary>反例 1：同路径、同长度、同修改时间，只有内容一个字节不同 → 身份必须变</summary>
    [Fact]
    public void SameLengthAndTimestampButDifferentBytesChangesIdentity()
    {
        DateTime stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        string path = Write("a.7z", [1, 2, 3, 4], stamp);
        string before = ArchiveIdentity.TryCompute(path)!.Fingerprint;

        File.WriteAllBytes(path, [1, 2, 3, 5]);
        File.SetLastWriteTimeUtc(path, stamp);
        string after = ArchiveIdentity.TryCompute(path)!.Fingerprint;

        Assert.NotEqual(before, after);
    }

    /// <summary>反例 2：分卷集合里替换中间一卷内容 → 身份必须变，卷清单跟着变</summary>
    [Fact]
    public void ReplacedVolumeChangesIdentity()
    {
        string first = Write("Secret.7z.001", [1, 2, 3, 4]);
        Write("Secret.7z.002", [5, 6, 7, 8]);
        ArchiveIdentity before = ArchiveIdentity.TryCompute(first)!;
        Assert.Equal(2, before.Volumes.Count);
        Assert.Equal("Secret.7z.002", before.Volumes[1].Name);

        Write("Secret.7z.002", [5, 6, 7, 9]);
        ArchiveIdentity after = ArchiveIdentity.TryCompute(first)!;

        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
    }

    /// <summary>反例 3：分卷缺一卷（尾部整卷消失）→ 身份必须变</summary>
    [Fact]
    public void MissingVolumeChangesIdentity()
    {
        string first = Write("Secret.7z.001", [1, 2, 3, 4]);
        string second = Write("Secret.7z.002", [5, 6, 7, 8]);
        ArchiveIdentity before = ArchiveIdentity.TryCompute(first)!;

        File.Delete(second);
        ArchiveIdentity after = ArchiveIdentity.TryCompute(first)!;

        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        Assert.Single(after.Volumes);
    }

    [Fact]
    public void MissingArchiveHasNoIdentity()
    {
        Assert.Null(ArchiveIdentity.TryCompute(Path.Combine(_dir, "missing.7z")));
    }

    /// <summary>
    /// 目录枚举失败时不能只凭首卷算出一个「看似有效」的身份：必须返回 null，
    /// 让续跑侧 fail-closed（重跑而不是跳过）。
    /// </summary>
    [Fact]
    public void DirectoryEnumerationFailureHasNoIdentity()
    {
        string first = Write("Fault.7z.001", [1, 2, 3, 4]);
        Write("Fault.7z.002", [5, 6, 7, 8]);

        ArchiveIdentity? identity = ArchiveIdentity.TryCompute(
            first, _ => throw new UnauthorizedAccessException("directory listing denied"));

        Assert.Null(identity);
    }

    /// <summary>分卷序列存在内部缺口（.001 + .003）说明集合不完整，不生成身份</summary>
    [Fact]
    public void InternalVolumeGapHasNoIdentity()
    {
        string first = Write("Gap.7z.001", [1, 2, 3, 4]);
        Write("Gap.7z.003", [5, 6, 7, 8]);

        Assert.Null(ArchiveIdentity.TryCompute(first));
    }

    [Fact]
    public void RarInternalPartGapHasNoIdentity()
    {
        string first = Write("Gap.part1.rar", [1, 2, 3, 4]);
        Write("Gap.part3.rar", [5, 6, 7, 8]);

        Assert.Null(ArchiveIdentity.TryCompute(first));
    }

    // ---- 字典内容摘要：同样长度/时间只改内容也要变 ----

    [Fact]
    public void DictionaryContentChangeWithSameLengthAndTimestampIsDetected()
    {
        DateTime stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        string dict = Write("d.txt", "a\nb\n"u8.ToArray(), stamp);
        string? metadataBefore = ResumePlan.Fingerprint([dict]);
        string? contentBefore = ResumePlan.ContentFingerprint([dict]);

        File.WriteAllBytes(dict, "a\nc\n"u8.ToArray());
        File.SetLastWriteTimeUtc(dict, stamp);

        // 旧版元信息短指纹看不出变化（正是 v2 要修的问题）
        Assert.Equal(metadataBefore, ResumePlan.Fingerprint([dict]));
        // 内容摘要必须变
        Assert.NotEqual(contentBefore, ResumePlan.ContentFingerprint([dict]));
    }

    [Fact]
    public void DictionaryContentFingerprintIsOrderSensitiveAndNullOnFailure()
    {
        string a = Write("a.txt", "one\n"u8.ToArray());
        string b = Write("b.txt", "two\n"u8.ToArray());

        string? ab = ResumePlan.ContentFingerprint([a, b]);
        string? ba = ResumePlan.ContentFingerprint([b, a]);
        Assert.NotNull(ab);
        Assert.NotEqual(ab, ba);
        Assert.Null(ResumePlan.ContentFingerprint([]));
        Assert.Null(ResumePlan.ContentFingerprint([a, Path.Combine(_dir, "missing.txt")]));
    }

    // ---- 候选计划指纹：任一显式候选参数变化必须变化 ----

    private static string Plan(Options options) => ResumeManifest.CandidatePlanFingerprint(options);

    [Fact]
    public void IdenticalOptionsProduceSamePlanFingerprint()
    {
        var a = new Options { Mask = "?l?l?l", LiteralPasswords = ["x", "y"], Effort = Effort.Standard };
        var b = new Options { Mask = "?l?l?l", LiteralPasswords = ["x", "y"], Effort = Effort.Standard };
        Assert.Equal(Plan(a), Plan(b));
    }

    public static TheoryData<string> PlanVariations => new()
    {
        "mask", "custom charset", "range end", "range step", "range width",
        "incremental max length", "incremental charset", "rules", "builtin list",
        "effort", "fallback full decode", "no fallback", "literals",
    };

    private static (Options A, Options B) BuildVariation(string label) => label switch
    {
        "mask" => (new Options { Mask = "?l?l?l?l" }, new Options { Mask = "?l?l?l?d" }),
        "custom charset" => (
            new Options { Mask = "?1?1?1", CustomCharsets = ["abc", null, null, null] },
            new Options { Mask = "?1?1?1", CustomCharsets = ["abcd", null, null, null] }),
        "range end" => (
            new Options { Range = new Options.RangeSpec(1, 100, null, 1) },
            new Options { Range = new Options.RangeSpec(1, 200, null, 1) }),
        "range step" => (
            new Options { Range = new Options.RangeSpec(1, 100, null, 1) },
            new Options { Range = new Options.RangeSpec(1, 100, null, 2) }),
        "range width" => (
            new Options { Range = new Options.RangeSpec(1, 100, 3, 1) },
            new Options { Range = new Options.RangeSpec(1, 100, 4, 1) }),
        "incremental max length" => (
            new Options { IncrementalMaxLen = 4 },
            new Options { IncrementalMaxLen = 5 }),
        "incremental charset" => (
            new Options { IncrementalMaxLen = 4, IncrementalCharset = "abc" },
            new Options { IncrementalMaxLen = 4, IncrementalCharset = "abcd" }),
        "rules" => (
            new Options { Rules = ["lower"] },
            new Options { Rules = ["upper"] }),
        "builtin list" => (
            new Options { Builtins = ["common"] },
            new Options { Builtins = ["common", "keyboard"] }),
        "effort" => (
            new Options { Effort = Effort.Quick },
            new Options { Effort = Effort.Standard }),
        "fallback full decode" => (
            new Options { FallbackFullDecode = false },
            new Options { FallbackFullDecode = true }),
        "no fallback" => (
            new Options { NoFallback = false },
            new Options { NoFallback = true }),
        "literals" => (
            new Options { LiteralPasswords = ["a", "b"] },
            new Options { LiteralPasswords = ["b", "a"] }),
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, null),
    };

    [Theory]
    [MemberData(nameof(PlanVariations))]
    public void PlanFingerprintChangesWithEveryCandidateParameter(string label)
    {
        var (a, b) = BuildVariation(label);
        Assert.False(string.IsNullOrEmpty(Plan(a)), label);
        Assert.NotEqual(Plan(a), Plan(b));
    }

    // ---- 阶段输入指纹：同 StageId 下参数变化必须变化 ----

    [Fact]
    public void MaskCharsetChangeChangesStageInput()
    {
        string baseline = ResumeManifest.StageInputFingerprint("mask-llll", new MaskSource("?l?l?l?l"));
        string custom = ResumeManifest.StageInputFingerprint("mask-llll", new MaskSource("?l?l?l?l", new Dictionary<int, string> { [1] = "abc" }));

        Assert.NotEqual(baseline, custom);
        Assert.Equal(baseline, ResumeManifest.StageInputFingerprint("mask-llll", new MaskSource("?l?l?l?l")));
    }

    [Fact]
    public void RangeStepChangeChangesStageInput()
    {
        string a = ResumeManifest.StageInputFingerprint("pin-4", new NumericRangeSource(0, 9999, width: 4, step: 1));
        string b = ResumeManifest.StageInputFingerprint("pin-4", new NumericRangeSource(0, 9999, width: 4, step: 2));
        string c = ResumeManifest.StageInputFingerprint("pin-4", new NumericRangeSource(0, 9998, width: 4, step: 1));

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void IncrementalCharsetChangeChangesStageInput()
    {
        string a = ResumeManifest.StageInputFingerprint("incremental-4", new IncrementalSource("abc", 1, 4));
        string b = ResumeManifest.StageInputFingerprint("incremental-4", new IncrementalSource("abcd", 1, 4));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void RulesContentChangeChangesStageInput()
    {
        var word = new LiteralSource(["password"]);
        string a = ResumeManifest.StageInputFingerprint("wordlist-rules", new RulesSource(word, ["lower"], includeOriginal: false));
        string b = ResumeManifest.StageInputFingerprint("wordlist-rules", new RulesSource(word, ["upper"], includeOriginal: false));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void LiteralOrderChangeChangesStageInput()
    {
        string a = ResumeManifest.StageInputFingerprint("literals", new LiteralSource(["a", "b"]));
        string b = ResumeManifest.StageInputFingerprint("literals", new LiteralSource(["b", "a"]));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void BuiltinLibraryChangeChangesStageInput()
    {
        string a = ResumeManifest.StageInputFingerprint("common", BuiltinLibraries.AsSource("common"));
        string b = ResumeManifest.StageInputFingerprint("common", BuiltinLibraries.AsSource("common-zh"));
        string again = ResumeManifest.StageInputFingerprint("common", BuiltinLibraries.AsSource("common"));

        Assert.NotEqual(a, b);
        Assert.Equal(a, again);
    }

    [Fact]
    public void DictionaryContentChangeChangesDictionaryStageInput()
    {
        string a = ResumeManifest.DictionaryStageInputFingerprint("wordlist", "dict-fp-1");
        string b = ResumeManifest.DictionaryStageInputFingerprint("wordlist", "dict-fp-2");

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void StageIdIsPartOfStageInput()
    {
        var source = new MaskSource("?l?l?l?l");
        string mask = ResumeManifest.StageInputFingerprint("mask:?l?l?l?l", source);
        string ladder = ResumeManifest.StageInputFingerprint("mask-llll", source);

        Assert.NotEqual(mask, ladder);
    }
}