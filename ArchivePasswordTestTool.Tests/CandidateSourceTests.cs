using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// S3 候选生成源与 archpass 逐条对齐。期望值取自 archpass candidates.py 实测输出
/// （PYTHONPATH=archpass/src 运行得到），非凭空推断。
/// </summary>
public sealed class CandidateSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttSrc{Guid.NewGuid():N}");

    public CandidateSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- LiteralSource ----

    [Fact]
    public void LiteralDedupesPreservingOrder()
    {
        var src = new LiteralSource(["b", "a", "b", "", "c", "a"]);
        Assert.Equal(new[] { "b", "a", "c" }, src.Read().ToArray());
        Assert.Equal(3, src.Total);
    }

    // ---- MaskSource ----

    [Fact]
    public void MaskLowerDigitExpansionMatchesArchpass()
    {
        var src = new MaskSource("?l?d");
        var all = src.Read().ToArray();
        Assert.Equal(260, src.Total);
        Assert.Equal(260, all.Length);
        Assert.Equal(new[] { "a0", "a1", "a2" }, all[..3]);
        Assert.Equal("z9", all[^1]);
    }

    [Fact]
    public void MaskLiteralPrefixMatchesArchpass()
    {
        var src = new MaskSource("admin?d?d");
        var all = src.Read().ToArray();
        Assert.Equal(100, src.Total);
        Assert.Equal(new[] { "admin00", "admin01" }, all[..2]);
        Assert.Equal("admin99", all[^1]);
    }

    [Fact]
    public void MaskCustomCharsetMatchesArchpass()
    {
        var src = new MaskSource("?1?d", new Dictionary<int, string> { [1] = "ab" });
        Assert.Equal(
            new[] { "a0", "a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "b0", "b1", "b2", "b3", "b4", "b5", "b6", "b7", "b8", "b9" },
            src.Read().ToArray());
    }

    [Fact]
    public void MaskFullByteAndAllCharsets()
    {
        Assert.Equal(255, new MaskSource("?b").Total);
        Assert.Equal(95, new MaskSource("?a").Total); // 26+26+10+33
        Assert.Equal("?", new MaskSource("??").Read().Single());
    }

    [Theory]
    [InlineData("?")]      // 悬空问号
    [InlineData("?z")]     // 未知占位符
    [InlineData("?1")]     // 未给自定义字符集
    [InlineData("")]       // 空掩码
    public void MaskInvalidThrows(string mask)
    {
        Assert.ThrowsAny<ArgumentException>(() => new MaskSource(mask));
    }

    // ---- IncrementalSource ----

    [Fact]
    public void IncrementalMatchesArchpass()
    {
        var src = new IncrementalSource("ab", 1, 2);
        Assert.Equal(new[] { "a", "b", "aa", "ab", "ba", "bb" }, src.Read().ToArray());
        Assert.Equal(6, src.Total);
    }

    [Fact]
    public void IncrementalDoesNotDedupeCharset()
    {
        // archpass 不去重字符集：'aa' 长度 2，1..1 产出两个 'a'
        var src = new IncrementalSource("aa", 1, 1);
        Assert.Equal(new[] { "a", "a" }, src.Read().ToArray());
        Assert.Equal(2, src.Total);
    }

    [Fact]
    public void IncrementalRejectsOverTwelve()
    {
        Assert.ThrowsAny<ArgumentException>(() => new IncrementalSource("ab", 1, 13));
        Assert.ThrowsAny<ArgumentException>(() => new IncrementalSource("", 1, 2));
    }

    // ---- NumericRangeSource ----

    [Fact]
    public void RangeZeroPadsToWidth()
    {
        Assert.Equal(new[] { "0000", "0001", "0002", "0003", "0004", "0005" },
            new NumericRangeSource(0, 5, width: 4).Read().ToArray());
    }

    [Fact]
    public void RangeDescendingMatchesArchpass()
    {
        Assert.Equal(new[] { "05", "04", "03", "02", "01", "00" },
            new NumericRangeSource(5, 0, width: 2, descending: true).Read().ToArray());
    }

    [Fact]
    public void RangeTotalAndStep()
    {
        var src = new NumericRangeSource(0, 9999);
        Assert.Equal(10000, src.Total);
        Assert.Equal("0000", src.Read().First());
        Assert.Equal("9999", src.Read().Last());
        Assert.Equal(new[] { "0", "2", "4" }, new NumericRangeSource(0, 4, step: 2).Read().ToArray());
    }

    // ---- RulesSource ----

    [Fact]
    public void RulesMatchArchpass()
    {
        var src = new RulesSource(
            new LiteralSource(["Pass", "abc"]),
            ["lower", "upper", "capitalize", "leet"],
            includeOriginal: false);
        Assert.Equal(
            new[] { "pass", "PASS", "Pass", "P455", "abc", "ABC", "Abc", "4bc" },
            src.Read().ToArray());
    }

    [Fact]
    public void RuleSemanticsMatchArchpass()
    {
        // leet 单字符 translate（含大写），capitalize 首大写余小写，swapcase/reverse
        Assert.Equal("P455", SingleRule("Pass", "leet"));
        Assert.Equal("Hello", SingleRule("hELLO", "capitalize"));
        Assert.Equal("aBc", SingleRule("AbC", "swapcase"));
        Assert.Equal("cba", SingleRule("abc", "reverse"));
        Assert.Equal("4BC", SingleRule("ABC", "leet")); // A→4 B→B C→C
    }

    [Fact]
    public void RulesTotalIsBaseTimesMultiplier()
    {
        var src = new RulesSource(new LiteralSource(["a", "b"]), ["lower", "upper"], includeOriginal: true);
        Assert.Equal(2 * 3, src.Total); // base 2 × (2 规则 + 原词)
    }

    [Fact]
    public void RulesUnknownThrows()
    {
        Assert.ThrowsAny<ArgumentException>(() => new RulesSource(new LiteralSource(["a"]), ["bogus"]));
    }

    private static string SingleRule(string word, string rule) =>
        new RulesSource(new LiteralSource([word]), [rule], includeOriginal: false).Read().First();

    // ---- DateSource ----

    [Fact]
    public void DatesDefaultTotalIs73110()
    {
        Assert.Equal(73110, new DateSource().Total);
    }

    [Fact]
    public void DatesLeapYear2000MatchesArchpass()
    {
        var all = new DateSource(2000, 2000).Read().ToArray();
        Assert.Equal(1110, all.Length); // 366 天 × 3 + 12 月
        Assert.Equal(new[] { "20000101", "2000-01-01", "2000/01/01", "200001", "20000102", "2000-01-02" }, all[..6]);
        Assert.Equal(new[] { "20001231", "2000-12-31", "2000/12/31" }, all[^3..]);
        Assert.Contains("20000229", all); // 闰日
    }

    [Fact]
    public void DatesSubsetFormatsMonthOnlyOnFirstDay()
    {
        var all = new DateSource(2000, 2000, ["compact", "month"]).Read().ToArray();
        Assert.Equal(new[] { "20000101", "200001", "20000102", "20000103", "20000104" }, all[..5]);
        Assert.Equal(366 + 12, all.Length);
    }

    // ---- WordlistSource / WordlistsSource ----

    [Fact]
    public void WordlistDedupesAndSkipsBlank()
    {
        string path = Path.Combine(_dir, "w.txt");
        File.WriteAllText(path, "a\r\nb\r\na\r\n\r\nc\r\n");
        var src = new WordlistSource(path);
        Assert.Equal(new[] { "a", "b", "c" }, src.Read().ToArray());
        Assert.Equal(3, src.Total);
    }

    [Fact]
    public void WordlistMissingThrows()
    {
        Assert.Throws<FileNotFoundException>(() => new WordlistSource(Path.Combine(_dir, "nope.txt")));
    }

    [Fact]
    public void WordlistsCrossFileDedupeSuffixFilterAndDotfile()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "x\ny\n");
        File.WriteAllText(Path.Combine(_dir, "b.dic"), "y\nz\n");
        File.WriteAllText(Path.Combine(_dir, "ignore.bin"), "nope\n");
        File.WriteAllText(Path.Combine(_dir, ".hidden.txt"), "hidden\n");
        var src = new WordlistsSource(_dir);
        Assert.Equal(new[] { "x", "y", "z" }, src.Read().ToArray());
        Assert.Equal(3, src.Total);
        Assert.True(src.HasFiles);
    }

    // ---- BuiltinLibraries ----

    [Fact]
    public void BuiltinCountsMatchArchpass()
    {
        Assert.Equal(170, BuiltinLibraries.Load("common").Count);
        Assert.Equal(171, BuiltinLibraries.Load("common-zh").Count);
        Assert.Equal(87, BuiltinLibraries.Load("keyboard").Count);
        Assert.Equal("builtin:common", BuiltinLibraries.AsSource("common").Name);
    }

    // ---- ChainSource ----

    [Fact]
    public void ChainSumsTotalsAndPropagatesUnknown()
    {
        var known = new ChainSource([new LiteralSource(["a"]), new LiteralSource(["b", "c"])]);
        Assert.Equal(3, known.Total);
        Assert.Equal(new[] { "a", "b", "c" }, known.Read().ToArray());

        var withUnknown = new ChainSource([new LiteralSource(["a"]), new MaskSource("?b?b?b?b?b?b?b?b")]);
        // 255^8 溢出 long → 该掩码总量未知 → 串联整体未知
        Assert.Null(new MaskSource("?b?b?b?b?b?b?b?b").Total);
        Assert.Null(withUnknown.Total);
    }

    // ---- DictionarySnapshotSource ----

    [Fact]
    public void DictionarySnapshotReusesInMemoryWords()
    {
        string path = Path.Combine(_dir, "dict.txt");
        File.WriteAllText(path, "one\ntwo\nthree\n");
        using var dict = new PasswordDictionary(path);
        var snap = new DictionarySnapshotSource(dict);
        Assert.Equal(3, snap.Total);
        Assert.Equal(new[] { "one", "two", "three" }, snap.Read().ToArray());
    }
}