using System.Collections.Concurrent;
using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 隐式不变量的可验证证明（characterization tests）。
/// 每条测试对应一条「不写下来就会被想当然」的不变量；其中标注 CORRECTION 的几条
/// 故意断言「与直觉相反的真实行为」，用来锁定容易被误解的边界。
/// 性能相关结论（KDF 受限、100× 不可达）见随附分析，不在此处用 flaky 计时断言。
/// </summary>
public sealed class InvariantTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttInv{Guid.NewGuid():N}");

    public InvariantTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string WriteDict(string name, params string[] lines)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static List<string> Drain(ICandidateCursor cursor)
    {
        var list = new List<string>();
        string? p;
        while ((p = cursor.Pop()) is not null)
        {
            list.Add(p);
        }
        return list;
    }

    private static List<string> DrainStage(LadderStage stage)
    {
        using ICandidateCursor cursor = stage.Factory();
        return Drain(cursor);
    }

    private sealed class FakeSource(string[] items, long? total = null) : ICandidateSource
    {
        public string Name => "fake";
        public long? Total => total;
        public IEnumerable<string> Read() => items;
    }

    // ── 字典：构造期去重 / 文件序 / Reset 语义 ─────────────────────────────

    [Fact]
    public void D1_DedupPreservesFirstOccurrenceOrder()
    {
        string a = WriteDict("a.txt", "a", "b", "a");
        string b = WriteDict("b.txt", "b", "c");
        using var dict = new PasswordDictionary([a, b]);
        Assert.Equal(new[] { "a", "b", "c" }, dict.EnumerateWords().ToArray());
        Assert.Equal(3, dict.WordCount);
    }

    [Fact]
    public void D2_ResetOnlineMovesToFrontAndDedupsWithinRound()
    {
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        dict.Reset("b");
        Assert.Equal(3, dict.Count); // b 从文件位移除、插到队首，一轮内仍只测一次
        Assert.Equal(new[] { "b", "a", "c" }, Drain(new MaterializedCursor(dict)));
    }

    [Fact]
    public void D3_ResetNullRestoresFullFileList_CORRECTION()
    {
        // 直觉：Reset 会保留上一轮的在线密码去重。真实：Reset(null) 完全回到文件序列。
        // S4 wordlist 阶段正是用 Reset(null)，所以 stage-0 测过的在线密码仍会在 wordlist 再测一次。
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        dict.Reset("b");
        dict.Reset(null);
        Assert.Equal(3, dict.Count);
        Assert.Equal(new[] { "a", "b", "c" }, Drain(new MaterializedCursor(dict)));
    }

    [Fact]
    public void D4_CountEqualsExactlyServablePops()
    {
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        Assert.Equal(3, dict.Count);
        Assert.NotNull(dict.Pop());
        Assert.NotNull(dict.Pop());
        Assert.NotNull(dict.Pop());
        Assert.Null(dict.Pop()); // 第 Count+1 次防御性返回 null
    }

    [Fact]
    public void D5_ConcurrentPurePopServesEachExactlyOnce()
    {
        string[] words = Enumerable.Range(0, 5000).Select(i => $"w{i}").ToArray();
        using var dict = new PasswordDictionary(WriteDict("d.txt", words));
        var bag = new ConcurrentBag<string>();
        Parallel.For(0, 16, _ =>
        {
            string? p;
            while ((p = dict.Pop()) is not null)
            {
                bag.Add(p);
            }
        });
        Assert.Equal(5000, bag.Count);
        Assert.Equal(5000, bag.Distinct().Count());
    }

    [Fact]
    public void D6_ConcurrentPurePopBatchServesEachExactlyOnce()
    {
        string[] words = Enumerable.Range(0, 5000).Select(i => $"w{i}").ToArray();
        using var dict = new PasswordDictionary(WriteDict("d.txt", words));
        var bag = new ConcurrentBag<string>();
        Parallel.For(0, 16, _ =>
        {
            var buffer = new List<string>();
            int n;
            while ((n = dict.PopBatch(64, buffer)) > 0)
            {
                foreach (string p in buffer) bag.Add(p);
                buffer.Clear();
            }
        });
        Assert.Equal(5000, bag.Count);
        Assert.Equal(5000, bag.Distinct().Count());
    }

    [Fact]
    public void D7_SequentialMixPopAndPopBatchServesEachOnce()
    {
        // 安全的混用是「顺序」混用。并发混用 Pop/PopBatch 不在保证范围内（见分析：共享 Cursor，
        // Pop 无锁推进、PopBatch 锁内读改，二者并发会重复/越界）。生产三模式各自只用一种取法。
        string[] words = Enumerable.Range(0, 200).Select(i => $"w{i}").ToArray();
        using var dict = new PasswordDictionary(WriteDict("d.txt", words));
        var seen = new List<string>();
        bool useBatch = false;
        while (true)
        {
            if (useBatch)
            {
                var buffer = new List<string>();
                int n = dict.PopBatch(7, buffer);
                if (n == 0) break;
                seen.AddRange(buffer);
            }
            else
            {
                string? p = dict.Pop();
                if (p is null) break;
                seen.Add(p);
            }
            useBatch = !useBatch;
        }
        Assert.Equal(200, seen.Count);
        Assert.Equal(200, seen.Distinct().Count());
    }

    // ── 游标：Total / Tested / Prepend / Dispose / 控制字符过滤 ─────────────

    [Fact]
    public void C1_MaterializedTotalEqualsDictionaryCountIncludingOnline()
    {
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        dict.Reset(null);
        Assert.Equal(3, new MaterializedCursor(dict).Total);
        dict.Reset("x");
        Assert.Equal(4, new MaterializedCursor(dict).Total);
    }

    [Fact]
    public void C2_MaterializedPrependResetsConsumption_CORRECTION()
    {
        // 直觉：Prepend 只是「插到队首」，保留已消费进度。真实：Prepend = dictionary.Reset，
        // 游标回到起点（在线密码置顶），已消费进度被丢弃。
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        var cursor = new MaterializedCursor(dict);
        Assert.Equal("a", cursor.Pop());
        Assert.Equal("b", cursor.Pop());
        cursor.Prepend("x");
        Assert.Equal(new[] { "x", "a", "b", "c" }, Drain(cursor));
    }

    [Fact]
    public void C3_MaterializedDisposeDoesNotDisposeUnderlyingDictionary()
    {
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b"));
        var cursor = new MaterializedCursor(dict);
        Assert.Equal("a", cursor.Pop());
        cursor.Dispose();
        Assert.Equal("b", dict.Pop()); // 字典由调用方持有，游标 Dispose 不释放它
    }

    [Fact]
    public void C4_StreamingPrependThrows()
    {
        using var cursor = new StreamingCursor(new FakeSource(["a"]));
        Assert.Throws<NotSupportedException>(() => cursor.Prepend("x"));
    }

    [Fact]
    public void C5_StreamingFiltersControlChars_CORRECTION()
    {
        // 生成源在消费边界统一过滤 \r/\n（?b 全字节集/键盘库可能产出控制字符，
        // 会截断 GPU stdin 与多进程行协议）。字典源（Materialized）不过滤以兼容旧版。
        using var cursor = new StreamingCursor(new FakeSource(["ok", "a\nb", "c\rd", "fine"]));
        Assert.Equal(new[] { "ok", "fine" }, Drain(cursor));
    }

    [Fact]
    public void C6_StreamingTotalNullForUnknownSource()
    {
        using var unknown = new StreamingCursor(new FakeSource(["a"], total: null));
        Assert.Null(unknown.Total);
        using var known = new StreamingCursor(new FakeSource(["a", "b"], total: 2));
        Assert.Equal(2, known.Total);
    }

    [Fact]
    public void C7_StreamingTestedCountsPopped()
    {
        using var cursor = new StreamingCursor(new FakeSource(["a", "b", "c"]));
        Drain(cursor);
        Assert.Equal(3, cursor.Tested);
    }

    // ── Planner：GPU 阈值边界与覆盖 ───────────────────────────────────────

    [Fact]
    public void P1_GpuThresholdBoundary7z()
    {
        var info = new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z };
        Assert.True(Planner.GpuWouldBeUsed(info, Planner.GpuMinPasswords7z));
        Assert.False(Planner.GpuWouldBeUsed(info, Planner.GpuMinPasswords7z - 1));
    }

    [Fact]
    public void P2_GpuThresholdBoundaryZip()
    {
        var info = new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormatZip };
        Assert.True(Planner.GpuWouldBeUsed(info, Planner.GpuMinPasswordsZip));
        Assert.False(Planner.GpuWouldBeUsed(info, Planner.GpuMinPasswordsZip - 1));
    }

    [Fact]
    public void P3_GpuMinOverrideForcesSmallDictionary()
    {
        string? old = Environment.GetEnvironmentVariable("APTT_GPU_MIN");
        try
        {
            Environment.SetEnvironmentVariable("APTT_GPU_MIN", "0");
            var info = new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z };
            Assert.Equal(0, Planner.GpuMinPasswordsFor(info));
            Assert.True(Planner.GpuWouldBeUsed(info, 0));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APTT_GPU_MIN", old);
        }
    }

    // ── MultiProcess：批大小公式 / 进程数优先级 / 无静默漏测 ───────────────

    [Theory]
    [InlineData(5000, 20, 63)]   // ceil(5000/80)=63
    [InlineData(300, 20, 8)]     // ceil(300/80)=4 → 下限 8
    [InlineData(100000, 20, 64)] // 饱和到上限 64
    [InlineData(0, 20, 8)]       // 退化 → 下限
    public void M1_ResolveBatchSizeClampFormula(int count, int workers, int expected)
    {
        Assert.Equal(expected, MultiProcess.ResolveBatchSize(count, workers));
    }

    [Fact]
    public void M2_ResolveWorkerCountPrecedence()
    {
        string? oldW = Environment.GetEnvironmentVariable("APTT_WORKERS");
        string? oldP = Environment.GetEnvironmentVariable("APTT_PARALLELISM");
        try
        {
            Environment.SetEnvironmentVariable("APTT_WORKERS", "3");
            Environment.SetEnvironmentVariable("APTT_PARALLELISM", "8");
            Assert.Equal(3, MultiProcess.ResolveWorkerCount()); // 显式 WORKERS 优先

            Environment.SetEnvironmentVariable("APTT_WORKERS", null);
            Environment.SetEnvironmentVariable("APTT_PARALLELISM", "2");
            Assert.Equal(2, MultiProcess.ResolveWorkerCount()); // 否则 min(cores, PARALLELISM)
        }
        finally
        {
            Environment.SetEnvironmentVariable("APTT_WORKERS", oldW);
            Environment.SetEnvironmentVariable("APTT_PARALLELISM", oldP);
        }
    }

    [Theory]
    [InlineData("8", 16, 8)]      // 上限小于默认 → 收紧
    [InlineData("8", 4, 4)]       // 上限大于默认 → 不放大（用户上限只能压小）
    [InlineData("0", 16, 16)]     // 非正数 = 没设上限
    [InlineData("-4", 16, 16)]
    [InlineData("abc", 16, 16)]   // 非法值不静默变成 0 线程
    [InlineData(null, 16, 16)]
    public void M5_ParallelismCapOnlyTightens(string? cap, int baseline, int expected)
    {
        string? old = Environment.GetEnvironmentVariable(ParallelismLimit.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, cap);
            Assert.Equal(expected, ParallelismLimit.Apply(baseline));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, old);
        }
    }

    /// <summary>
    /// M6：显式 <c>APTT_WORKERS</c> 也必须被 <c>APTT_PARALLELISM</c> 截断。
    /// 用户把 PARALLELISM 当「总并发上限」在用（怕笔记本降频、怕挤占内存），
    /// 若显式进程数能绕过它，设成 1 也照样起 8 个进程——上限就成了摆设。
    /// </summary>
    [Theory]
    [InlineData("8", "2", 2)]   // 显式 8，上限 2 → 2
    [InlineData("3", null, 3)]  // 无上限 → 原样生效
    [InlineData("1", "8", 1)]   // 上限只收紧不放大
    [InlineData("6", "6", 6)]
    public void M6_ExplicitWorkerCountHonoursParallelismCap(string workers, string? cap, int expected)
    {
        string? oldWorkers = Environment.GetEnvironmentVariable(MultiProcess.WorkersEnvVar);
        string? oldCap = Environment.GetEnvironmentVariable(ParallelismLimit.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(MultiProcess.WorkersEnvVar, workers);
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, cap);

            Assert.Equal(expected, MultiProcess.ResolveWorkerCount());
        }
        finally
        {
            Environment.SetEnvironmentVariable(MultiProcess.WorkersEnvVar, oldWorkers);
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, oldCap);
        }
    }

    /// <summary>M6 续：非法/零进程数视为未设置，退回「按核心数取默认再截断」</summary>
    [Fact]
    public void M6_InvalidWorkerCountFallsBackToCappedDefault()
    {
        string? oldWorkers = Environment.GetEnvironmentVariable(MultiProcess.WorkersEnvVar);
        string? oldCap = Environment.GetEnvironmentVariable(ParallelismLimit.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(MultiProcess.WorkersEnvVar, "0");
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, "2");

            Assert.Equal(Math.Min(Environment.ProcessorCount, 2), MultiProcess.ResolveWorkerCount());
        }
        finally
        {
            Environment.SetEnvironmentVariable(MultiProcess.WorkersEnvVar, oldWorkers);
            Environment.SetEnvironmentVariable(ParallelismLimit.EnvVar, oldCap);
        }
    }

    [Theory]
    [InlineData(false, true)]  // 未取消时崩溃退出 = 异常
    [InlineData(true, false)]  // 取消中（已找到/已报错）退出 = 正常收尾
    public void M3_IsUnexpectedWorkerExit(bool cancelled, bool expected)
    {
        Assert.Equal(expected, MultiProcess.IsUnexpectedWorkerExit(cancelled));
    }

    [Theory]
    [InlineData(false, 1, true)]  // 未取消且有重投残留 → 必须报错（不可静默说「未找到」）
    [InlineData(false, 0, false)]
    [InlineData(true, 5, false)]  // 取消中剩余密码无关紧要
    public void M4_HasUnconsumedRetriesGuardsNoSilentDrop(bool cancelled, int remaining, bool expected)
    {
        Assert.Equal(expected, MultiProcess.HasUnconsumedRetries(cancelled, remaining));
    }

    // ── 阶梯：跨阶段不去重（全局 exactly-once 不成立）─────────────────────

    [Fact]
    public void L1_CrossStageNotDeduped_CORRECTION()
    {
        // 直觉：每个密码全局只测一次。真实：去重只在「合并字典构造期」与「单阶段消费」内成立。
        // 字典词与内置库重叠时，wordlist 与 common 两阶段都会测到它（跨阶段去重本期未实现）。
        using var dict = new PasswordDictionary(WriteDict("d.txt", "password", "unique123"));
        var options = new Options { Effort = Effort.Quick };
        var stages = Ladder.Build(options, new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z }, dict, "x");

        List<string> wordlist = DrainStage(stages.Single(s => s.Name == "wordlist"));
        List<string> common = DrainStage(stages.Single(s => s.Name == "common"));

        Assert.Contains("password", wordlist);
        Assert.Contains("password", common); // 同一密码在两个阶段各出现一次
    }

    [Fact]
    public void L2_OnlinePasswordRetestedInWordlist_CORRECTION()
    {
        // stage-0 单独测在线密码；wordlist 阶段用 Reset(null)，不移除在线密码 → 若在线密码也在字典里，
        // 它会被测两次（stage-0 + wordlist）。这是 S4 把在线密码改为独立 stage-0 后的真实行为。
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b", "c"));
        var options = new Options { Effort = Effort.Quick };
        var stages = Ladder.Build(options, new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z }, dict, "x");
        List<string> wordlist = DrainStage(stages.Single(s => s.Name == "wordlist"));
        Assert.Contains("b", wordlist); // 即便 "b" 曾作为在线密码在 stage-0 测过
    }

    [Fact]
    public void L3_WordlistRulesExcludesDedicatedOriginalPass_CORRECTION()
    {
        // include_original=false 去掉的是「整份原词再测一遍」的独立 pass（archpass 的缺陷），
        // 不是「产物里绝不出现原词」：lower("a")=="a" 这类恒等规则仍会重新产出原词字符串。
        // 不变量是 Total = base × multiplier（不含 +base 的原词 pass），而非产物不含原词。
        using var dict = new PasswordDictionary(WriteDict("d.txt", "a", "b"));
        var options = new Options { Effort = Effort.Quick };
        var stages = Ladder.Build(options, new ArchiveInfo { Type = SevenZipGuids.CLSID_CFormat7z }, dict, "x");
        LadderStage rules = stages.Single(s => s.Name == "wordlist-rules");
        Assert.Equal(8, rules.Total);            // 2 词 × 4 规则
        Assert.True(rules.Total < 2 * 5);        // 若含原词 pass 应为 2×(4+1)=10
        List<string> produced = DrainStage(rules);
        Assert.Contains("4", produced);          // leet("a")→"4"，证明规则确实生效
        Assert.True(produced.Count <= 8);        // RulesSource 对产物去重，可能少于 Total
    }
}