namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// Dictionary 多批次并发出队正确性测试：
/// 复现并守护旧双缓冲实现的并发缺陷（无同步 refill 导致跳行/重复）。
/// 新契约：任意线程数下并发 Pop 收到的密码恰好覆盖字典全集且无重复。
/// </summary>
public sealed class DictionaryTests : IDisposable
{
    private readonly string _path;
    private readonly string[] _expected;

    public DictionaryTests()
    {
        // 5210 行，跨过默认 Limit=2048 的三批边界，正确构造 refill 竞态条件
        _expected = [.. Enumerable.Range(1, 5210).Select(i => $"Password{i}")];
        _path = Path.Combine(Path.GetTempPath(), $"ApttDict{Guid.NewGuid():N}.txt");
        File.WriteAllLines(_path, _expected);
    }

    public void Dispose()
    {
        File.Delete(_path);
    }

    [Fact]
    public void ConcurrentPopConsumesEveryPasswordExactlyOnce()
    {
        var dictionary = new PasswordDictionary(_path);
        Assert.Equal(_expected.Length, dictionary.Count);

        var consumed = new ConcurrentBag<string>();
        Parallel.For(0, dictionary.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, _ =>
        {
            var password = dictionary.Pop();
            if (password is not null)
            {
                consumed.Add(password);
            }
        });

        Assert.Equal(_expected.Length, consumed.Count);
        Assert.Empty(consumed.Except(_expected));
        Assert.Empty(_expected.Except(consumed));
        Assert.Equal(_expected.Length, consumed.Distinct().Count());
    }

    [Fact]
    public void SequentialPopReturnsEveryPasswordExactlyOnce()
    {
        var dictionary = new PasswordDictionary(_path);

        var consumed = new List<string>();
        while (true)
        {
            var password = dictionary.Pop();
            if (password is null)
            {
                break;
            }

            consumed.Add(password);
        }

        Assert.Equal(_expected, consumed);
    }

    [Fact]
    public void PopReturnsNullWhenExhausted()
    {
        var dictionary = new PasswordDictionary(_path);

        // 正常消费完后继续 Pop 必须稳定返回 null（不得抛异常或死循环）
        while (dictionary.Pop() is not null)
        {
        }

        Assert.Null(dictionary.Pop());
        Assert.Null(dictionary.Pop());
    }

    [Fact]
    public void SmallerThanLimitDictionaryIsFullyConsumed()
    {
        string smallPath = Path.Combine(Path.GetTempPath(), $"ApttDictSmall{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllLines(smallPath, ["a", "b", "c"]);
            var dictionary = new PasswordDictionary(smallPath);

            Assert.Equal("a", dictionary.Pop());
            Assert.Equal("b", dictionary.Pop());
            Assert.Equal("c", dictionary.Pop());
            Assert.Null(dictionary.Pop());
        }
        finally
        {
            File.Delete(smallPath);
        }
    }

    [Fact]
    public void CountEqualsUniqueLinesAndDuplicatesServedOnceInFileOrder()
    {
        string dupPath = Path.Combine(Path.GetTempPath(), $"ApttDictDup{Guid.NewGuid():N}.txt");
        try
        {
            // 重复行跨越默认 Limit=2048 批次边界
            var lines = new List<string> { "alpha" };
            for (int i = 1; i <= 2100; i++)
            {
                lines.Add($"Password{i}");
            }

            lines.Add("alpha");     // 与首行重复，远跨批次
            lines.Add("Password1"); // 早期出现行重复
            lines.Add("beta");
            File.WriteAllLines(dupPath, lines);

            using var dictionary = new PasswordDictionary(dupPath);

            // Distinct 保留首次出现顺序，与实现的文件序服务语义一致
            var expected = lines.Distinct().ToList();
            Assert.Equal(expected.Count, dictionary.Count);

            var consumed = new List<string>();
            while (dictionary.Pop() is { } password)
            {
                consumed.Add(password);
            }

            Assert.Equal(expected, consumed);
        }
        finally
        {
            File.Delete(dupPath);
        }
    }

    [Fact]
    public void ConcurrentPopServesEachUniquePasswordOnceWithDuplicatesInFile()
    {
        string dupPath = Path.Combine(Path.GetTempPath(), $"ApttDictDupCon{Guid.NewGuid():N}.txt");
        try
        {
            string[] unique = ["alpha", "beta", "gamma"];
            var lines = new List<string>(2200);
            for (int i = 0; i < 2200; i++)
            {
                lines.Add(unique[i % unique.Length]);
            }

            File.WriteAllLines(dupPath, lines);

            using var dictionary = new PasswordDictionary(dupPath);
            Assert.Equal(unique.Length, dictionary.Count);

            var consumed = new ConcurrentBag<string>();
            Parallel.For(0, dictionary.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, _ =>
        {
            var password = dictionary.Pop();
            if (password is not null)
            {
                consumed.Add(password);
            }
        });

            Assert.Equal(unique.Length, consumed.Count);
            Assert.Empty(consumed.Except(unique));
        }
        finally
        {
            File.Delete(dupPath);
        }
    }

    /// <summary>
    /// 批量复用同一份字典时 Reset 不得改变内容：没有在线密码时应只重置游标，
    /// 直接沿用同一份序列（旧实现每次整表复制，14M 行 × N 个包等于复制 N 次）
    /// </summary>
    [Fact]
    public void ResetWithoutOnlinePasswordRestoresFullSequence()
    {
        var dictionary = new PasswordDictionary(_path);

        Assert.Equal("Password1", dictionary.Pop());
        Assert.Equal("Password2", dictionary.Pop());

        dictionary.Reset();

        Assert.Equal(_expected.Length, dictionary.Count);

        var consumed = new List<string>();
        while (dictionary.Pop() is { } password)
        {
            consumed.Add(password);
        }

        Assert.Equal(_expected, consumed);
    }

    /// <summary>在线密码非空时置顶，且与文件内同值项只测一次（Count 不变）</summary>
    [Fact]
    public void ResetWithOnlinePasswordPutsItFirstAndDropsDuplicate()
    {
        var dictionary = new PasswordDictionary(_path);

        dictionary.Reset("Password7");

        Assert.Equal(_expected.Length, dictionary.Count);
        Assert.Equal("Password7", dictionary.Pop());
        Assert.Equal("Password1", dictionary.Pop());
        Assert.DoesNotContain("Password7", ConsumeRest(dictionary));
    }

    /// <summary>
    /// 在线/离线两种 Reset 交替：带在线密码时是新建序列，再 Reset(null) 必须回到完整表长，
    /// 且不得残留上一次的置顶项（这是 Pending 与 Passwords 共享/分离的边界）
    /// </summary>
    [Fact]
    public void ResetAlternatesBetweenOnlineAndPlainSequence()
    {
        var dictionary = new PasswordDictionary(_path);

        dictionary.Reset("online-only");
        Assert.Equal(_expected.Length + 1, dictionary.Count);
        Assert.Equal("online-only", dictionary.Pop());

        dictionary.Reset();
        Assert.Equal(_expected.Length, dictionary.Count);

        var consumed = new List<string>();
        while (dictionary.Pop() is { } password)
        {
            consumed.Add(password);
        }

        Assert.Equal(_expected, consumed);
    }

    /// <summary>把剩下的密码全部取出并返回（辅助断言用）</summary>
    private static List<string> ConsumeRest(PasswordDictionary dictionary)
    {
        var consumed = new List<string>();
        while (dictionary.Pop() is { } password)
        {
            consumed.Add(password);
        }

        return consumed;
    }
}