namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 分卷集合完整性检查（<see cref="VolumeSet"/>）：只靠文件名判断断档。
/// <para>
/// 反例来自实测：把一个 3 卷 RAR 的 part2 挪走后，程序照常跑完并输出
/// 「未找到正确的解压密码」（退出码 0）——「包不完整」被说成了「字典里没这个词」。
/// </para>
/// </summary>
public sealed class VolumeSetTests : IDisposable
{
    private readonly string directory = Path.Combine(
        Path.GetTempPath(), "aptt-volumes-" + Guid.NewGuid().ToString("N"));

    public VolumeSetTests() => Directory.CreateDirectory(directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录清理失败不影响断言
        }
    }

    /// <summary>建一批 0 字节占位文件，返回第一个的完整路径（检查只看文件名）</summary>
    private string Touch(params string[] names)
    {
        string first = string.Empty;
        foreach (string name in names)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllBytes(path, []);
            if (first.Length == 0)
            {
                first = path;
            }
        }

        return first;
    }

    [Fact]
    public void RarGapNamesTheMissingPart()
    {
        string first = Touch("x.part1.rar", "x.part3.rar");
        Assert.Equal(["x.part2.rar"], VolumeSet.FindMissing(first));
    }

    [Fact]
    public void RarCompleteSetIsNotFlagged()
    {
        string first = Touch("x.part1.rar", "x.part2.rar", "x.part3.rar");
        Assert.Empty(VolumeSet.FindMissing(first));
    }

    [Fact]
    public void RarTwoDigitPartsKeepWidth()
    {
        string first = Touch("x.part01.rar", "x.part03.rar");
        Assert.Equal(["x.part02.rar"], VolumeSet.FindMissing(first));
    }

    [Fact]
    public void SevenZipGapNamesTheMissingVolume()
    {
        string first = Touch("a.7z.001", "a.7z.003");
        Assert.Equal(["a.7z.002"], VolumeSet.FindMissing(first));
    }

    [Fact]
    public void SingleArchiveIsNotTreatedAsIncomplete()
    {
        string first = Touch("solo.7z");
        Assert.Empty(VolumeSet.FindMissing(first));
    }

    /// <summary>只有 .001：无法证明后面还有卷，不能凭空报缺</summary>
    [Fact]
    public void LoneFirstVolumeIsNotFlagged()
    {
        string first = Touch("only.7z.001");
        Assert.Empty(VolumeSet.FindMissing(first));
    }

    /// <summary>从中间卷启动本来就拼不出完整流，检查器不参与判定</summary>
    [Fact]
    public void MiddleVolumeIsNotTreatedAsEntry()
    {
        string middle = Touch("y.part2.rar", "y.part3.rar");
        Assert.Empty(VolumeSet.FindMissing(middle));
    }

    /// <summary>同目录里别的分卷组不能混进来</summary>
    [Fact]
    public void UnrelatedVolumeGroupsDoNotMix()
    {
        string first = Touch("m.part1.rar", "m.part2.rar", "n.part3.rar");
        Assert.Empty(VolumeSet.FindMissing(first));
    }

    /// <summary>Unix split -d 从 00 起：首卷是 .000 时缺的是 .001</summary>
    [Fact]
    public void ZeroStartSequenceReportsGap()
    {
        string first = Touch("z.7z.000", "z.7z.002");
        Assert.Equal(["z.7z.001"], VolumeSet.FindMissing(first));
    }

    /// <summary>7-Zip CSeqName 位数不设上限：.0001 是合法首卷</summary>
    [Fact]
    public void FourDigitSuffixIsAccepted()
    {
        string first = Touch("w.7z.0001", "w.7z.0003");
        Assert.Equal(["w.7z.0002"], VolumeSet.FindMissing(first));
    }

    /// <summary>位宽到顶会自然变长：.999 之后是 .1000，不能变成 .000</summary>
    [Fact]
    public void VolumeNumberWidensPastTheWidth()
    {
        string first = Touch("v.7z.001", "v.7z.1000");

        IReadOnlyList<string> present = VolumeSet.EnumeratePresent(first);

        Assert.Equal(2, present.Count);
        Assert.EndsWith("v.7z.1000", present[1]);
    }

    /// <summary>从 .002 启动不是入口：拼流会错位，检查器不参与判定</summary>
    [Fact]
    public void NonFirstNumericVolumeIsNotEntry()
    {
        string middle = Touch("u.7z.002", "u.7z.003");
        Assert.Empty(VolumeSet.FindMissing(middle));
        Assert.Empty(VolumeSet.EnumerateSequence(middle));
    }

    /// <summary>拼流遇到缺口必须停：.001 + .003 只能拿到一卷</summary>
    [Fact]
    public void SequenceStopsAtFirstGap()
    {
        string first = Touch("t.7z.001", "t.7z.003");

        Assert.Single(VolumeSet.EnumerateSequence(first));
        Assert.Equal(2, VolumeSet.EnumeratePresent(first).Count);
    }

    /// <summary>
    /// 端到端：缺中间卷时必须以错误退出（1）并点名缺失文件，而不是「未找到密码」（0）。
    /// 用 0 字节占位文件即可——检查发生在打开归档之前。
    /// </summary>
    [Fact]
    public void MissingVolumeFailsFastWithFileName()
    {
        string part1 = Touch("gap.part1.rar", "gap.part3.rar");
        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{part1}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(1, exitCode);
        Assert.Contains("gap.part2.rar", output);
    }

    /// <summary>
    /// 9 位稀疏高位卷号：只扫描现存卷号之间的区间，不按首卷到最大卷号逐个枚举
    /// （旧实现会尝试生成近十亿个文件名，导致长时间无响应乃至内存耗尽）。
    /// </summary>
    [Fact]
    public void SparseNumericHighVolumeUsesRangeWithoutAllocatingEveryGap()
    {
        string first = Touch("sparse.7z.001", "sparse.7z.999999999");

        long before = GC.GetAllocatedBytesForCurrentThread();
        IReadOnlyList<string> missing = VolumeSet.FindMissing(first);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(["sparse.7z.002 – sparse.7z.999999998"], missing);
        Assert.True(allocated < 1024 * 1024, $"缺失区间计算不应物化所有文件名（实际分配 {allocated} 字节）");
    }

    /// <summary>RAR partN 命名同样支持 9 位卷号，稀疏高位只输出区间标签</summary>
    [Fact]
    public void SparseRarHighPartUsesRange()
    {
        string first = Touch("big.part1.rar", "big.part999999999.rar");

        Assert.Equal(["big.part2.rar – big.part999999998.rar"], VolumeSet.FindMissing(first));
    }

    /// <summary>位宽自然增长：.001 到 .1000 之间缺 .002–.999，区间端点按各自位宽格式化</summary>
    [Fact]
    public void WideGapRespectsVolumeWidth()
    {
        string first = Touch("v.7z.001", "v.7z.1000");

        Assert.Equal(["v.7z.002 – v.7z.999"], VolumeSet.FindMissing(first));
    }

    /// <summary>大量分散缺口时展示条目数有上限，超出部分以省略号收尾</summary>
    [Fact]
    public void ManySeparateGapsAreCappedForDisplay()
    {
        // 1, 3, 5, ... 41：缺 2, 4, ... 40 共 20 个单卷缺口
        string[] names = Enumerable.Range(0, 21)
            .Select(i => $"cap.7z.{(i * 2 + 1):D3}")
            .ToArray();
        string first = Touch(names);

        IReadOnlyList<string> missing = VolumeSet.FindMissing(first);

        Assert.Equal(VolumeSet.MaxMissingDisplayItems, missing.Count);
        Assert.Equal("cap.7z.002", missing[0]);
        Assert.Equal("cap.7z.030", missing[^2]);
        Assert.Equal("…", missing[^1]);
        Assert.DoesNotContain("cap.7z.032", missing);
    }

    /// <summary>
    /// 端到端：高位稀疏卷号仍以「分卷不完整」快速失败（exit 1），错误消息只含压缩区间，
    /// 不会把近十亿个缺失文件名拼进输出。
    /// </summary>
    [Fact]
    public void SparseVolumeFailsFastWithRangeMessage()
    {
        string first = Touch("huge.7z.001", "huge.7z.999999999");
        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{first}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput(),
            timeoutMs: 15_000);

        Assert.Equal(1, exitCode);
        // 控制台输出会按窗口宽度折行（CI 与本地宽度可能不同）：去掉 ANSI 与空白后再比对区间文本。
        // CI runner 会带颜色输出，Spectre 折行时会在样式段落边界插入 reset/重开序列，
        // 实测断在区间连接符之后，不先剥离 ANSI 就会把区间文本切成两段。
        static string Squash(string text) => string.Concat(OutputText.StripAnsi(text).Where(c => !char.IsWhiteSpace(c)));
        static string EscapePreview(string text, int start, int length) => string.Concat(
            text.Skip(start).Take(length).Select(c => c < 0x20 || c > 0x7e ? $"\\u{(int)c:X4}" : c.ToString()));
        string squashed = Squash(output);
        Assert.True(output.Length < 8192, $"错误输出应保持有界（实际 {output.Length} 字符）");
        string expectedRange = Squash("huge.7z.002 – huge.7z.999999998");
        Assert.True(
            squashed.Contains(expectedRange, StringComparison.Ordinal),
            $"未找到缺失区间。exit={exitCode}; rawLen={output.Length}; squashedLen={squashed.Length}; "
            + $"head={EscapePreview(squashed, 0, 200)}; tail={EscapePreview(squashed, Math.Max(0, squashed.Length - 200), 200)}");
    }
}
