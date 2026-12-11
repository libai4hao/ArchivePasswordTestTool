using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>S4 阶梯构建：档位阶段表、NoFallback、显式候选优先、wordlist-rules 不带原词。</summary>
public sealed class LadderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttLadder{Guid.NewGuid():N}");

    public LadderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private PasswordDictionary MakeDict()
    {
        string path = Path.Combine(_dir, "d.txt");
        File.WriteAllText(path, "a\nb\n");
        return new PasswordDictionary(path);
    }

    private static ArchiveInfo Info7z() => new() { Type = SevenZipGuids.CLSID_CFormat7z };

    private static List<string> Names(List<LadderStage> stages) => stages.Select(s => s.Name).ToList();

    [Fact]
    public void NoFallbackWithoutSourcesIsEmpty()
    {
        var options = new Options { NoFallback = true };
        Assert.Empty(Ladder.Build(options, Info7z(), null, "x"));
    }

    [Fact]
    public void NoFallbackWithLiteralOnlyRunsLiteral()
    {
        var options = new Options { NoFallback = true, LiteralPasswords = ["x"] };
        Assert.Equal(new[] { "literals" }, Names(Ladder.Build(options, Info7z(), null, "x")));
    }

    [Fact]
    public void QuickWithoutDictionaryHasBuiltinsOnly()
    {
        var options = new Options { Effort = Effort.Quick };
        Assert.Equal(new[] { "common", "common-zh", "keyboard" }, Names(Ladder.Build(options, Info7z(), null, "x")));
    }

    [Fact]
    public void QuickWithDictionaryPrependsWordlistStages()
    {
        using var dict = MakeDict();
        var options = new Options { Effort = Effort.Quick };
        Assert.Equal(
            new[] { "wordlist", "wordlist-rules", "common", "common-zh", "keyboard" },
            Names(Ladder.Build(options, Info7z(), dict, "x")));
    }

    [Fact]
    public void StandardAddsDatesPinsAndMask()
    {
        var options = new Options { Effort = Effort.Standard };
        Assert.Equal(
            new[] { "common", "common-zh", "keyboard", "dates", "pin-4", "mask-llll", "pin-6" },
            Names(Ladder.Build(options, Info7z(), null, "x")));
    }

    [Fact]
    public void DeepAddsHeavyStages()
    {
        var options = new Options { Effort = Effort.Deep };
        var names = Names(Ladder.Build(options, Info7z(), null, "x"));
        Assert.Equal(new[] { "mask-dddddd", "mask-word-dd", "incremental-4" }, names[^3..]);
    }

    [Fact]
    public void ExplicitSourcesRunFirst()
    {
        var options = new Options { Effort = Effort.Quick, LiteralPasswords = ["x"] };
        Assert.Equal(
            new[] { "literals", "common", "common-zh", "keyboard" },
            Names(Ladder.Build(options, Info7z(), null, "x")));
    }

    [Fact]
    public void WordlistRulesExcludesOriginalSoTotalIsBaseTimesFour()
    {
        using var dict = MakeDict(); // 2 words
        var options = new Options { Effort = Effort.Quick };
        var stages = Ladder.Build(options, Info7z(), dict, "x");
        LadderStage rules = stages.Single(s => s.Name == "wordlist-rules");
        // include_original=false → 4 规则 × 2 词 = 8（不含原词）
        Assert.Equal(8, rules.Total);
    }

    [Theory]
    [InlineData("quick", "Quick")]
    [InlineData("STANDARD", "Standard")]
    [InlineData("deep", "Deep")]
    public void ParseEffortAcceptsKnown(string text, string expected)
    {
        Assert.Equal(Enum.Parse<Effort>(expected), Ladder.ParseEffort(text));
    }

    [Fact]
    public void ParseEffortRejectsUnknown()
    {
        Assert.ThrowsAny<ArgumentException>(() => Ladder.ParseEffort("bogus"));
    }

    [Fact]
    public void ExplicitRulesReplaceDefaultRuleSet()
    {
        using var dict = MakeDict(); // 2 words
        var options = new Options { Effort = Effort.Quick, Rules = ["leet"] };
        var stages = Ladder.Build(options, Info7z(), dict, "x");
        LadderStage rules = stages.Single(s => s.Name == "wordlist-rules");
        // -Rules leet → 只有 1 条规则，include_original=false → 2 词 × 1 = 2
        Assert.Equal(2, rules.Total);
        using ICandidateCursor cursor = rules.Factory();
        Assert.Equal("4", cursor.Pop()); // a → 4（leet 生效）
    }

    [Fact]
    public void UnknownRuleFailsAtLadderBuild()
    {
        using var dict = MakeDict();
        var options = new Options { Effort = Effort.Quick, Rules = ["bogus"] };
        Assert.ThrowsAny<ArgumentException>(() => Ladder.Build(options, Info7z(), dict, "x"));
    }

    [Fact]
    public void MaskStagesCarryMaskSpec()
    {
        var options = new Options { Effort = Effort.Deep };
        var stages = Ladder.Build(options, Info7z(), null, "x");

        // 掩码阶段整条可以交给 hashcat -a 3：必须带上掩码本身
        var expected = new Dictionary<string, string>
        {
            ["mask-llll"] = "?l?l?l?l",
            ["mask-dddddd"] = "?d?d?d?d?d?d",
            ["mask-word-dd"] = "?u?l?l?l?l?d?d",
        };

        foreach ((string name, string mask) in expected)
        {
            LadderStage stage = stages.Single(s => s.Name == name);
            Assert.NotNull(stage.Mask);
            Assert.Equal(mask, stage.Mask!.Mask);
        }

        // 非掩码阶段不能带，否则会被误交给 -a 3
        Assert.Null(stages.Single(s => s.Name == "dates").Mask);
        Assert.Null(stages.Single(s => s.Name == "incremental-4").Mask);
    }

    [Fact]
    public void ExplicitMaskCarriesCustomCharsets()
    {
        var options = new Options { NoFallback = true, Mask = "?1?1", CustomCharsets = ["ab"] };
        LadderStage stage = Assert.Single(Ladder.Build(options, Info7z(), null, "x"));

        Assert.NotNull(stage.Mask);
        Assert.Equal("?1?1", stage.Mask!.Mask);
        Assert.Equal("ab", stage.Mask.CustomSets[0]);
    }
}