namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -D 目录展开与 -DictOrder 排序：顺序决定「先试哪本字典」，
/// 顺序错了会直接表现为「小字典能秒出的包跑了几小时」，因此逐条锁定语义。
/// </summary>
public sealed class DictionaryPlannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttDict{Guid.NewGuid():N}");

    public DictionaryPlannerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>建一个字典文件并返回全路径（内容不重要，长度可控）</summary>
    private string Dict(string relative, int lines = 3)
    {
        string path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, Enumerable.Range(1, lines).Select(index => $"pw{index}"));
        return path;
    }

    [Fact]
    public void DirectoryIsExpandedRecursivelyAndSortedByName()
    {
        string a = Dict("a.txt");
        string b = Dict(Path.Combine("sub", "b.txt"));
        string c = Dict("C.txt");

        var files = DictionaryPlanner.Resolve([_dir], DictionaryOrder.Given, history: null);

        // 排序键是文件名（大小写不敏感）：a、b、C（b 在 sub 里也要被递归收进来）
        Assert.Equal([a, b, c], files);
    }

    [Fact]
    public void GivenOrderKeepsCommandLineOrderBeforeDirectoryOrder()
    {
        string first = Dict("z.txt");
        string second = Dict("a.txt");

        var files = DictionaryPlanner.Resolve([first, second, _dir], DictionaryOrder.Given, history: null);

        Assert.Equal([first, second], files);
    }

    [Fact]
    public void NameOrderSortsAcrossFilesAndDirectories()
    {
        string z = Dict("z.txt");
        string a = Dict(Path.Combine("deep", "a.txt"));

        var files = DictionaryPlanner.Resolve([z, a], DictionaryOrder.Name, history: null);

        Assert.Equal([a, z], files);
    }

    [Fact]
    public void SizeOrderPutsSmallDictionaryFirst()
    {
        string big = Dict("big.txt", lines: 50);
        string small = Dict("small.txt", lines: 1);

        var files = DictionaryPlanner.Resolve([big, small], DictionaryOrder.Size, history: null);

        Assert.Equal([small, big], files);
    }

    [Fact]
    public void HitRateOrderPutsBestRateFirstAndUnknownLast()
    {
        string good = Dict("good.txt");
        string poor = Dict("poor.txt");
        string unknown = Dict("unknown.txt");

        string historyPath = Path.Combine(_dir, "history.json");
        DictHistory history = DictHistory.Load(historyPath);
        history.RecordRuns([good, poor]);
        history.RecordRuns([good, poor]);
        history.RecordHit(good);
        history.RecordHit(poor);
        history.RecordHit(poor);
        history.Save();

        var files = DictionaryPlanner.Resolve(
            [unknown, poor, good], DictionaryOrder.HitRate, DictHistory.Load(historyPath));

        Assert.Equal([poor, good, unknown], files);
    }

    [Fact]
    public void DuplicatePathsAreReadOnce()
    {
        string only = Dict("only.txt");

        var files = DictionaryPlanner.Resolve([only, _dir, only], DictionaryOrder.Given, history: null);

        Assert.Equal([only], files);
    }

    [Fact]
    public void EmptyDirectoryIsRejected()
    {
        string empty = Path.Combine(_dir, "empty");
        Directory.CreateDirectory(empty);

        var ex = Assert.Throws<FileNotFoundException>(
            () => DictionaryPlanner.Resolve([empty], DictionaryOrder.Given, history: null));
        Assert.Contains(empty, ex.Message);
    }

    [Theory]
    [InlineData("", "Given")]
    [InlineData("given", "Given")]
    [InlineData("name", "Name")]
    [InlineData("SIZE", "Size")]
    [InlineData("hitrate", "HitRate")]
    [InlineData("hit-rate", "HitRate")]
    public void ParseOrderAcceptsDocumentedValues(string value, string expected)
    {
        // Theory 数据只能用公共类型：DictionaryOrder 是 internal，按名字解析
        Assert.Equal(Enum.Parse<DictionaryOrder>(expected), DictionaryPlanner.ParseOrder(value));
    }

    [Fact]
    public void ParseOrderRejectsUnknownValue()
    {
        var ex = Assert.Throws<ArgumentException>(() => DictionaryPlanner.ParseOrder("fastest"));
        Assert.Contains("fastest", ex.Message);
    }
}
