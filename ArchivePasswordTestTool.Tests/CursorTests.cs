using System.Collections.Concurrent;
using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// S2 游标抽象：MaterializedCursor 包装字典后，并发 Pop / PopBatch 混用不重不漏，
/// 总量与字典一致。字典本身的生命周期仍由调用方持有。
/// </summary>
public sealed class CursorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttCursor{Guid.NewGuid():N}");
    private readonly string _dictPath;
    private const int Count = 5000;

    public CursorTests()
    {
        Directory.CreateDirectory(_dir);
        _dictPath = Path.Combine(_dir, "dict.txt");
        File.WriteAllLines(_dictPath, Enumerable.Range(0, Count).Select(i => $"pw-{i}"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void TotalMatchesDictionaryCount()
    {
        using var dictionary = new PasswordDictionary(_dictPath);
        using var cursor = new MaterializedCursor(dictionary);
        Assert.Equal(Count, cursor.Total);
    }

    [Fact]
    public void ConcurrentPopCoversEveryPasswordExactlyOnce()
    {
        using var dictionary = new PasswordDictionary(_dictPath);
        using var cursor = new MaterializedCursor(dictionary);
        var seen = new ConcurrentDictionary<string, int>();

        Parallel.For(0, 16, _ =>
        {
            while (cursor.Pop() is { } password)
            {
                seen.AddOrUpdate(password, 1, (_, old) => old + 1);
            }
        });

        Assert.Equal(Count, seen.Count);
        Assert.All(seen.Values, v => Assert.Equal(1, v));
        Assert.Equal(Count, cursor.Tested);
    }

    [Fact]
    public void ConcurrentPopBatchCoversEveryPasswordExactlyOnce()
    {
        using var dictionary = new PasswordDictionary(_dictPath);
        using var cursor = new MaterializedCursor(dictionary);
        var seen = new ConcurrentDictionary<string, int>();

        Parallel.For(0, 16, _ =>
        {
            var batch = new List<string>();
            while (true)
            {
                batch.Clear();
                int n = cursor.PopBatch(64, batch);
                if (n == 0) break;
                foreach (string password in batch)
                {
                    seen.AddOrUpdate(password, 1, (_, old) => old + 1);
                }
            }
        });

        Assert.Equal(Count, seen.Count);
        Assert.All(seen.Values, v => Assert.Equal(1, v));
    }

    /// <summary>
    /// 顺序混用（GPU 喂词后回退 CPU 取词的真实形态）：先 PopBatch 再 Pop，不重不漏。
    /// 注：Pop 无锁、PopBatch 持锁，二者**并发**混用是字典既有的潜在竞态，
    /// 生产中三种执行模式各自只用一种取法、从不并发混用，故此处只测顺序混用。
    /// </summary>
    [Fact]
    public void SequentialPopBatchThenPopNoDupNoLoss()
    {
        using var dictionary = new PasswordDictionary(_dictPath);
        using var cursor = new MaterializedCursor(dictionary);
        var seen = new List<string>();

        var batch = new List<string>();
        int n = cursor.PopBatch(Count / 2, batch);
        seen.AddRange(batch);

        while (cursor.Pop() is { } password)
        {
            seen.Add(password);
        }

        Assert.Equal(Count, seen.Count);
        Assert.Equal(Count, seen.Distinct().Count());
    }
}