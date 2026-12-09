using System.Collections.Concurrent;
using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>S3 流式游标：消费不重不漏、?b 控制字符过滤、未知总量、生产者异常 surfaced。</summary>
public sealed class StreamingCursorTests
{
    [Fact]
    public void ConcurrentPopCoversEveryCandidateExactlyOnce()
    {
        var source = new LiteralSource(Enumerable.Range(0, 5000).Select(i => $"pw-{i}"));
        using var cursor = new StreamingCursor(source);
        var seen = new ConcurrentDictionary<string, int>();

        Parallel.For(0, 16, _ =>
        {
            while (cursor.Pop() is { } password)
            {
                seen.AddOrUpdate(password, 1, (_, old) => old + 1);
            }
        });

        Assert.Equal(5000, seen.Count);
        Assert.All(seen.Values, v => Assert.Equal(1, v));
        Assert.Equal(5000, cursor.Tested);
    }

    [Fact]
    public void PopBatchDrainsAll()
    {
        var source = new LiteralSource(Enumerable.Range(0, 1000).Select(i => $"p{i}"));
        using var cursor = new StreamingCursor(source);
        var all = new List<string>();
        var batch = new List<string>();
        while (true)
        {
            batch.Clear();
            int n = cursor.PopBatch(64, batch);
            if (n == 0) break;
            all.AddRange(batch);
        }
        Assert.Equal(1000, all.Count);
        Assert.Equal(1000, all.Distinct().Count());
    }

    [Fact]
    public void FullByteMaskFiltersCarriageReturnAndNewline()
    {
        // ?b 产出 chr(1)..chr(255)，其中 \r(13) 与 \n(10) 必须被消费边界过滤（v3 M4）
        using var cursor = new StreamingCursor(new MaskSource("?b"));
        var all = new List<string>();
        while (cursor.Pop() is { } password)
        {
            all.Add(password);
        }
        Assert.Equal(253, all.Count);
        Assert.DoesNotContain("\r", all);
        Assert.DoesNotContain("\n", all);
    }

    [Fact]
    public void TotalDelegatesToSource()
    {
        using var cursor = new StreamingCursor(new LiteralSource(["a", "b", "c"]));
        Assert.Equal(3, cursor.Total);
        Assert.Equal("literals", cursor.Name);
    }

    [Fact]
    public void PrependIsNotSupported()
    {
        using var cursor = new StreamingCursor(new LiteralSource(["a"]));
        Assert.Throws<NotSupportedException>(() => cursor.Prepend("x"));
    }

    [Fact]
    public void ProducerErrorSurfacesAfterExhaustion()
    {
        using var cursor = new StreamingCursor(new ThrowingSource());
        Assert.Equal("ok", cursor.Pop());
        Assert.Null(cursor.Pop());
        Assert.IsType<InvalidOperationException>(cursor.ProducerError);
    }

    private sealed class ThrowingSource : ICandidateSource
    {
        public string Name => "throwing";
        public long? Total => null;
        public IEnumerable<string> Read()
        {
            yield return "ok";
            throw new InvalidOperationException("boom");
        }
    }
}