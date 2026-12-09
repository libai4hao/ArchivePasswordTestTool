using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>S3 生成式 CLI 参数：源构建（初始化器）与解析（-D 可缺省、-Range 多 token）。</summary>
public sealed class OptionsGenerationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttOpt{Guid.NewGuid():N}");
    private readonly string _archive;
    private readonly string _dict;

    public OptionsGenerationTests()
    {
        Directory.CreateDirectory(_dir);
        _archive = Path.Combine(_dir, "dummy.7z");
        File.WriteAllText(_archive, "x"); // -F 仅校验存在性
        _dict = Path.Combine(_dir, "dict.txt");
        File.WriteAllText(_dict, "a\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- BuildExplicitSources（不经 Parse，避免 dll 解析）----

    [Fact]
    public void BuildsMaskWithCustomCharset()
    {
        var options = new Options { Mask = "?1?d", CustomCharsets = ["ab", null, null, null] };
        var src = options.BuildExplicitSources().Single();
        Assert.Equal(20, src.Total);
        Assert.Equal("a0", src.Read().First());
    }

    [Fact]
    public void BuildsRangeAndIncrementalAndLiteralsAndBuiltins()
    {
        var options = new Options
        {
            LiteralPasswords = ["try1", "try2"],
            Range = new Options.RangeSpec(0, 9999, 4, 1),
            IncrementalMaxLen = 2,
            IncrementalCharset = "ab",
            Builtins = ["common"],
        };
        var sources = options.BuildExplicitSources();
        Assert.Equal(4, sources.Count); // literals, range, incremental, builtin（无 mask）
        Assert.Equal(2, sources[0].Total);
        Assert.Equal(10000, sources[1].Total);
        Assert.Equal(6, sources[2].Total);
        Assert.Equal(170, sources[3].Total);
        Assert.True(options.HasGeneratedCandidates);
    }

    [Fact]
    public void BuiltinAllExpandsThreeLibraries()
    {
        var options = new Options { Builtins = ["all"] };
        var sources = options.BuildExplicitSources();
        Assert.Equal(3, sources.Count);
        Assert.Equal(170 + 171 + 87, sources.Sum(s => s.Total!.Value));
    }

    [Fact]
    public void IncrementalOverTwelveThrowsOnBuild()
    {
        var options = new Options { IncrementalMaxLen = 13 };
        Assert.ThrowsAny<ArgumentException>(() => options.BuildExplicitSources());
    }

    [Fact]
    public void UnknownBuiltinThrows()
    {
        var options = new Options { Builtins = ["bogus"] };
        Assert.ThrowsAny<ArgumentException>(() => options.BuildExplicitSources());
    }

    [Fact]
    public void NoGenerationParamsBuildsEmpty()
    {
        var options = new Options();
        Assert.Empty(options.BuildExplicitSources());
        Assert.False(options.HasGeneratedCandidates);
    }

    // ---- Parse（强制内嵌 7z.dll，避免缺失时 Environment.Exit）----

    private Options ParseWithEmbedded(params string[] extra)
    {
        string? prior = Environment.GetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z");
        Environment.SetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z", "1");
        try
        {
            return Options.Parse(["-F", _archive, .. extra]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z", prior);
        }
    }

    [Fact]
    public void ParseAllowsMissingDictionaryWhenGenerating()
    {
        var options = ParseWithEmbedded("-Mask", "?l?d");
        Assert.Empty(options.DictionaryPaths);
        Assert.Equal("?l?d", options.Mask);
        Assert.True(options.HasGeneratedCandidates);
    }

    [Fact]
    public void ParseRangeReadsMultipleTokens()
    {
        var options = ParseWithEmbedded("-Range", "0", "9999", "4", "2");
        Assert.NotNull(options.Range);
        Assert.Equal(0, options.Range!.Start);
        Assert.Equal(9999, options.Range.End);
        Assert.Equal(4, options.Range.Width);
        Assert.Equal(2, options.Range.Step);
    }

    [Fact]
    public void ParseRepeatableFlags()
    {
        var options = ParseWithEmbedded("-D", _dict, "-p", "a", "-p", "b", "-Builtin", "common", "-Rules", "lower");
        Assert.Equal(new[] { "a", "b" }, options.LiteralPasswords.ToArray());
        Assert.Equal(new[] { "common" }, options.Builtins.ToArray());
        Assert.Equal(new[] { "lower" }, options.Rules.ToArray());
    }

    [Fact]
    public void ParseRulesWithoutDictionaryThrows()
    {
        // -Rules 只作用于 -D 词表：单独给出必须在参数阶段报错，而不是运行到 Ladder.Build 才抛「无候选源」
        Assert.Throws<ArgumentException>(() => ParseWithEmbedded("-Rules", "leet"));
        Assert.Throws<ArgumentException>(() => ParseWithEmbedded("-p", "a", "-Rules", "leet"));
        Assert.Throws<ArgumentException>(() => ParseWithEmbedded("-Mask", "?l?l", "-Rules", "leet"));
    }

    [Fact]
    public void DefaultIncrementalCharsetStartsWithDigits()
    {
        // -Charset 缺省与 deep 档 incremental-4 阶段同一顺序：0-9 后接 a-z
        var options = new Options { IncrementalMaxLen = 1 };
        var source = options.BuildExplicitSources().Single();
        Assert.Equal(Options.DefaultIncrementalCharset, "0123456789abcdefghijklmnopqrstuvwxyz");
        Assert.Equal("0", source.Read().First());
    }

    [Fact]
    public void ParseMissingExpectFileThrows()
    {
        // -ExpectFile 不存在时必须启动即报错，否则「校验通过」是假象
        string missing = Path.Combine(_dir, "no-such-expect.txt");
        Assert.Throws<FileNotFoundException>(() => ParseWithEmbedded("-p", "a", "-ExpectFile", missing));
    }

    [Fact]
    public void ParseExistingExpectFileIsKept()
    {
        string file = Path.Combine(_dir, "expect.txt");
        File.WriteAllText(file, "dummy.7z pw\n");
        var options = ParseWithEmbedded("-p", "a", "-ExpectFile", file);
        Assert.Equal(file, options.ExpectFile);
    }

    [Fact]
    public void ParseWithoutDictionaryOrGenerationThrows()
    {
        Assert.Throws<FileNotFoundException>(() => ParseWithEmbedded());
    }
}