using System.Text;
using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 字典命中率历史：只在 -DictOrder hitrate 时使用。
/// 关键语义是「坏文件不阻塞任务」（历史只是排序优化）与「路径大小写不敏感」（Windows 同一文件两种写法）。
/// </summary>
public sealed class DictHistoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttHist{Guid.NewGuid():N}");

    public DictHistoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string HistoryPath => Path.Combine(_dir, "history.json");

    [Fact]
    public void MissingFileIsEmptyHistory()
    {
        DictHistory history = DictHistory.Load(HistoryPath);

        Assert.Equal(0, history.Rate(Path.Combine(_dir, "a.txt")));
    }

    [Fact]
    public void RecordRunsAndHitProduceRate()
    {
        DictHistory history = DictHistory.Load(HistoryPath);
        string dict = Path.Combine(_dir, "a.txt");

        history.RecordRuns([dict]);
        history.RecordRuns([dict]);
        history.RecordHit(dict);

        Assert.Equal(0.5, history.Rate(dict), precision: 3);
    }

    [Fact]
    public void SaveThenLoadRoundTrips()
    {
        DictHistory history = DictHistory.Load(HistoryPath);
        string dict = Path.Combine(_dir, "a.txt");
        history.RecordRuns([dict]);
        history.RecordHit(dict);
        history.Save();

        DictHistory reloaded = DictHistory.Load(HistoryPath);
        Assert.Equal(1, reloaded.Rate(dict), precision: 3);
    }

    [Fact]
    public void SavedFileIsCamelCaseJsonWithoutBom()
    {
        DictHistory history = DictHistory.Load(HistoryPath);
        history.RecordRuns([Path.Combine(_dir, "a.txt")]);
        history.Save();

        byte[] bytes = File.ReadAllBytes(HistoryPath);
        Assert.NotEqual(0xEF, bytes[0]);

        using JsonDocument parsed = JsonDocument.Parse(Encoding.UTF8.GetString(bytes));
        Assert.Equal(1, parsed.RootElement.GetProperty("version").GetInt32());
        Assert.True(parsed.RootElement.GetProperty("entries").EnumerateObject().Any());
    }

    [Fact]
    public void CorruptFileIsTreatedAsEmpty()
    {
        File.WriteAllText(HistoryPath, "{ not json");

        DictHistory history = DictHistory.Load(HistoryPath);

        Assert.Equal(0, history.Rate(Path.Combine(_dir, "a.txt")));
    }

    [Fact]
    public void RateIgnoresPathCase()
    {
        string dict = Path.Combine(_dir, "Mixed.TXT");
        DictHistory history = DictHistory.Load(HistoryPath);
        history.RecordRuns([dict]);
        history.RecordHit(dict);
        history.Save();

        DictHistory reloaded = DictHistory.Load(HistoryPath);
        Assert.Equal(1, reloaded.Rate(dict.ToUpperInvariant()), precision: 3);
    }

    [Fact]
    public void SaveWithoutChangesDoesNotCreateFile()
    {
        DictHistory history = DictHistory.Load(HistoryPath);
        history.Save();

        Assert.False(File.Exists(HistoryPath));
    }
}
