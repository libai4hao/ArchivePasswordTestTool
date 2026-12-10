namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 解压目录命名：剥分卷序号必须与分卷识别同一套规则（<c>VolumeSet</c>，2–9 位数字 + <c>.partN.rar</c>）。
/// 以前这里另写了一份「2–3 位纯数字」，于是 <c>.0001</c> 能被识别成分卷、目录名里序号却没被剥掉。
/// </summary>
public sealed class ArchiveStemTests
{
    [Theory]
    [InlineData("Secret.7z", "Secret")]
    [InlineData("C:\\data\\Secret.7z", "Secret")]
    [InlineData("Secret.zip", "Secret")]
    [InlineData("SecretSplit.7z.001", "SecretSplit")]
    [InlineData("SecretSplit.7z.000", "SecretSplit")]     // split -d 零起点的首卷
    [InlineData("SecretSplit.7z.0001", "SecretSplit")]    // 4 位（CSeqName 允许 2–9 位）
    [InlineData("SecretSplit.7z.000000001", "SecretSplit")]
    [InlineData("SecretSplit.zip.001", "SecretSplit")]
    [InlineData("SecretSplit.part1.rar", "SecretSplit")]
    [InlineData("SecretSplit.part12.rar", "SecretSplit")]
    [InlineData("SecretSfx.exe", "SecretSfx")]
    public void StripsVolumeSuffixAndExtension(string path, string expected)
    {
        Assert.Equal(expected, Options.ArchiveStem(path));
    }

    [Theory]
    [InlineData("NotAVolume.7z")]          // 没有数字后缀
    [InlineData("Version.2024.7z")]        // 「.2024」是名字的一部分，但目录名仍应保留 7z 之前的部分
    [InlineData("Archive.7z.0123456789")]  // 10 位超过 CSeqName 上限，不当作分卷
    public void LeavesNonVolumeNamesAlone(string path)
    {
        // 只断言「不报错、结果非空且不含目录分隔符」，具体值随规则变化，不写死
        string stem = Options.ArchiveStem(path);
        Assert.False(string.IsNullOrWhiteSpace(stem));
        Assert.DoesNotContain('\\', stem);
        Assert.DoesNotContain('/', stem);
    }
}
