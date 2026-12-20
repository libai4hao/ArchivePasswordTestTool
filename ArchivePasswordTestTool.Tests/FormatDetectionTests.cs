using ArchivePasswordTestTool.Tests.Infrastructure;
using static ArchivePasswordTestTool.ArchiveFormatDetector;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 格式检测单元测试：覆盖普通单文件、分卷首卷、SFX（MZ 封装签名扫描）与负例。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class FormatDetectionTests(TestDataFixture fx, ITestOutputHelper output)
{
    [Fact]
    public void SevenZipPlainHeadOffsetZero()
    {
        string path = fx.Archive("Secret.7z");

        var first = DetectArchiveFormat(path);
        var second = DetectArchiveFormat(path); // 第二次调用覆盖检测缓存路径

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, first.Format);
        Assert.Equal(0, first.Offset);
        Assert.Equal(first, second);
    }

    [Fact]
    public void ZipPlainHeadOffsetZero()
    {
        var (format, offset) = DetectArchiveFormat(fx.Archive("SecretZip.zip"));

        Assert.Equal(SevenZipGuids.CLSID_CFormatZip, format);
        Assert.Equal(0, offset);
    }

    [Fact]
    public void SevenZipHeaderEncryptedStillDetectedByHead()
    {
        var (format, offset) = DetectArchiveFormat(fx.Archive("SecretHeader.7z"));

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, format);
        Assert.Equal(0, offset);
    }

    [Fact]
    public void SevenZipFirstVolumeDetectedByHead()
    {
        // 分卷首卷 .001 的头部就是 7z 签名，格式检测只看文件本身
        var (format, offset) = DetectArchiveFormat(fx.Archive("SecretSplit.7z.001"));

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, format);
        Assert.Equal(0, offset);
    }

    [Fact]
    public void SevenZipWithJunkPrefixDetected()
    {
        string path = WithJunkPrefix(fx.Archive("Secret.7z"), "junk-7z.7z", 4096);

        var (format, offset) = DetectArchiveFormat(path);

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, format);
        Assert.Equal(4096, offset);
    }

    [Fact]
    public void ZipWithJunkPrefixDetected()
    {
        string path = WithJunkPrefix(fx.Archive("SecretZip.zip"), "junk-zip.zip", 4096);

        var (format, offset) = DetectArchiveFormat(path);

        Assert.Equal(SevenZipGuids.CLSID_CFormatZip, format);
        Assert.Equal(4096, offset);
    }

    /// <summary>
    /// 4 字节 ZIP 签名在随机数据里会撞：撞出来的候选必须过本地文件头结构校验，
    /// 否则普通文件会被当成压缩包（随后报「密码不对」这类更难查的错）。
    /// </summary>
    [Fact]
    public void ZipSignatureInRandomDataIsRejected()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-fake-" + Guid.NewGuid().ToString("N") + ".zip");
        var bytes = new byte[8192];
        new Random(1234).NextBytes(bytes);
        bytes[2048] = 0x50;
        bytes[2049] = 0x4B;
        bytes[2050] = 0x03;
        bytes[2051] = 0x04;
        // 后面全是随机字节，版本号/压缩方法/名长几乎不可能同时落进合法区间
        File.WriteAllBytes(path, bytes);

        try
        {
            Assert.Equal(Guid.Empty, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>前置杂数据的包要能正常测密，而不是 exit 1「格式不识别」</summary>
    [Fact]
    public void JunkPrefixedArchiveIsTestedEndToEnd()
    {
        string path = WithJunkPrefix(fx.Archive("Secret.7z"), "junk-e2e.7z", 8192);

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{path}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, output);
    }

    private static string WithJunkPrefix(string source, string name, int junkBytes)
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-junk-" + Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var junk = new byte[junkBytes];
        new Random(42).NextBytes(junk);

        using var output = File.Create(path);
        output.Write(junk);
        using var input = File.OpenRead(source);
        input.CopyTo(output);
        return path;
    }

    [Fact]
    public void SevenZipSfxSignatureFoundAfterStub()
    {
        string path = fx.Archive("SecretSfx.exe");
        long fileLength = new FileInfo(path).Length;

        var (format, offset) = DetectArchiveFormat(path);

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, format);
        Assert.InRange(offset, 1, fileLength - 6); // stub 之后、且完整签名可容纳

        output.WriteLine($"7z SFX stub 偏移：{offset}（文件大小 {fileLength}）");
    }

    [Fact]
    public void SevenZipHeaderEncryptedSfxSignatureFoundAfterStub()
    {
        string path = fx.Archive("SecretSfxHeader.exe");

        var (format, offset) = DetectArchiveFormat(path);

        Assert.Equal(SevenZipGuids.CLSID_CFormat7z, format);
        Assert.True(offset > 0, $"header 加密 SFX 的签名偏移应大于 0，实际 {offset}");
    }

    [Fact]
    public void NonArchiveExeRejected()
    {
        Assert.Equal(Guid.Empty, DetectArchiveFormat(fx.Archive("NotAnArchive.exe")).Format);
    }

    [Fact]
    public void TinyFileRejected()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttTiny{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(path, [0x37, 0x7A, 0xBC]); // 仅 3 字节，低于最低识别长度
            Assert.Equal(Guid.Empty, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MzWithoutArchiveSignatureRejected()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttMz{Guid.NewGuid():N}.exe");
        try
        {
            var mz = new byte[65536];
            mz[0] = (byte)'M';
            mz[1] = (byte)'Z';
            File.WriteAllBytes(path, mz);

            Assert.Equal(Guid.Empty, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 缓存不能只按路径生效：同一个文件名被替换（重新下载、样本重新生成）后，
    /// 旧结论会一直被沿用，最终按错误格式/错误偏移去打开文件
    /// </summary>
    [Fact]
    public void CacheInvalidatesWhenSameNamedFileIsReplaced()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttFmtCache{Guid.NewGuid():N}.bin");
        try
        {
            // 长度相同、只有内容与修改时间不同：模拟「同名文件被覆盖」
            File.WriteAllBytes(path, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(SevenZipGuids.CLSID_CFormatZip, DetectArchiveFormat(path).Format);

            File.WriteAllBytes(path, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));

            Assert.Equal(SevenZipGuids.CLSID_CFormat7z, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 同一个文件本次检测因「读不到」失败（被独占打开），这一次不能把「不是压缩包」写进缓存：
    /// 否则一次瞬时失败会让该文件在本进程内永久判为无法识别
    /// </summary>
    [Fact]
    public void TransientReadFailureIsNotCached()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttFmtLock{Guid.NewGuid():N}.7z");
        File.Copy(fx.Archive("Secret.7z"), path);

        try
        {
            // 独占打开：File.OpenRead 会以共享冲突失败，而文件长度/修改时间不变，
            // 所以缓存键在前后两次调用里完全相同
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(Guid.Empty, DetectArchiveFormat(path).Format);
            }

            Assert.Equal(SevenZipGuids.CLSID_CFormat7z, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- RAR 系（样本由 Rar5ArchiveWriter 托管合成，CI 上也真跑） ----------

    [Fact]
    public void Rar5SingleHeadOffsetZero()
    {
        var (format, offset) = DetectArchiveFormat(fx.Archive("Rar5Single.rar"));

        Assert.Equal(SevenZipGuids.CLSID_CFormatRar5, format);
        Assert.Equal(0, offset);
    }

    [Fact]
    public void Rar5SfxSignatureFoundAfterStub()
    {
        string path = fx.Archive("RarSfx.exe");

        var (format, offset) = DetectArchiveFormat(path);

        Assert.Equal(SevenZipGuids.CLSID_CFormatRar5, format);
        Assert.True(offset > 0, $"RAR SFX 的签名偏移应大于 0，实际 {offset}");
    }

    /// <summary>
    /// 扫描区间最后一个字节恰好是某个签名首字节（0x37=7z、0x50=ZIP、0x52=RAR）时不能越界：
    /// 旧实现会在 Slice(absolute, needle.Length) 抛 ArgumentOutOfRangeException，
    /// 被外层吞成「无法识别」，导致随机尾字节归档偶发被跳过。
    /// </summary>
    [Theory]
    [InlineData(0x37)]
    [InlineData(0x50)]
    [InlineData(0x52)]
    public void SignaturePrefixByteAtTailDoesNotThrow(byte prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttFmtTail{Guid.NewGuid():N}.bin");
        try
        {
            var bytes = new byte[64];
            bytes[^1] = prefix;
            File.WriteAllBytes(path, bytes);

            Assert.Equal(Guid.Empty, DetectArchiveFormatChecked(path).Format);
            Assert.Equal(Guid.Empty, DetectArchiveFormat(path).Format);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 真实形态回归：杂数据前缀 + RAR，且文件最后一个字节是 7z 签名首字节 0x37。
    /// 扫描第一个候选 7z 时旧实现会扫到文件尾越界，RAR 签名（偏移 4096）因此永远没机会被选中。
    /// </summary>
    [Fact]
    public void JunkPrefixedArchiveWithSignaturePrefixAtTailStillDetectsArchive()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ApttFmtTailArc{Guid.NewGuid():N}.rar");
        try
        {
            byte[] archive = File.ReadAllBytes(fx.Archive("Rar5Single.rar"));
            byte[] bytes = new byte[4096 + archive.Length + 1];
            archive.CopyTo(bytes, 4096);
            bytes[^1] = 0x37;
            File.WriteAllBytes(path, bytes);

            var (format, offset) = DetectArchiveFormatChecked(path);

            Assert.Equal(SevenZipGuids.CLSID_CFormatRar5, format);
            Assert.Equal(4096, offset);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
