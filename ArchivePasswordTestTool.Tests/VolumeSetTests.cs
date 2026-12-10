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
            new SilentOutput());

        Assert.Equal(1, exitCode);
        Assert.Contains("gap.part2.rar", output);
    }

    /// <summary>把主程序输出吞掉的 <see cref="ITestOutputHelper"/>：本用例只断言退出码与关键串</summary>
    private sealed class SilentOutput : ITestOutputHelper
    {
        public void WriteLine(string message)
        {
        }

        public void WriteLine(string format, params object[] args)
        {
        }
    }
}
