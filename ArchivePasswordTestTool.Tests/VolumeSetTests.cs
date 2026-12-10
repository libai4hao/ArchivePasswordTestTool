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
}
