namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// ZIP 截断检测（<see cref="ZipTruncation"/>）：靠结尾的中央目录结束记录（EOCD）核对实际字节数。
/// <para>
/// 反例来自实测：SecretZip.zip 切掉尾部 200 字节后，程序仍以退出码 0 输出「未找到正确的解压密码」。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ZipTruncationTests(TestDataFixture fixture) : IDisposable
{
    private readonly string directory = CreateTempDirectory();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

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

    private string Truncated(string sourceName, string targetName, long keepBytes)
    {
        string source = fixture.Archive(sourceName);
        string target = Path.Combine(directory, targetName);

        using var input = File.OpenRead(source);
        using var output = File.Create(target);
        input.CopyTo(output, 4096);
        output.SetLength(keepBytes);
        return target;
    }

    [Theory]
    [InlineData("SecretZip.zip")]
    [InlineData("SecretZipAes.zip")]
    public void CompleteZipIsNotFlagged(string name)
    {
        ZipTruncation.Result result = ZipTruncation.Inspect(fixture.Archive(name));

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated);
    }

    [Fact]
    public void CutTailLosesEndRecord()
    {
        string path = Truncated("SecretZip.zip", "cut.zip", new FileInfo(fixture.Archive("SecretZip.zip")).Length - 200);

        ZipTruncation.Result result = ZipTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
        Assert.True(result.EndRecordMissing);
    }

    /// <summary>分卷 ZIP：各卷之和等于完整长度，不该被判残缺</summary>
    [Fact]
    public void SplitZipIsSummedAcrossVolumes()
    {
        string first = fixture.Archive("SecretSplitZip.zip.001");
        long sum = Directory.EnumerateFiles(fixture.TestDataDir, "SecretSplitZip.zip.*")
            .Sum(path => new FileInfo(path).Length);

        ZipTruncation.Result result = ZipTruncation.Inspect(first);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"truncated expected={result.ExpectedBytes} actual={result.ActualBytes} missing={result.EndRecordMissing} sum={sum}");
        Assert.Equal(sum, result.ActualBytes);
    }

    /// <summary>尾卷缺失：最后一卷没了，EOCD 也随之消失</summary>
    [Fact]
    public void MissingLastVolumeIsDetected()
    {
        string[] parts = Directory.EnumerateFiles(fixture.TestDataDir, "SecretSplitZip.zip.*")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (string part in parts[..^1])
        {
            File.Copy(part, Path.Combine(directory, Path.GetFileName(part)));
        }

        ZipTruncation.Result result = ZipTruncation.Inspect(Path.Combine(directory, Path.GetFileName(parts[0])));

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
    }

    [Fact]
    public void NonZipIsNotApplicable()
    {
        Assert.False(ZipTruncation.Inspect(fixture.Archive("Payload.bin")).Applies);
    }

    /// <summary>RAR SFX（签名不在偏移 0）不是 ZIP，本类不参与</summary>
    [Fact]
    public void RarSfxIsNotApplicable()
    {
        Assert.False(ZipTruncation.Inspect(fixture.Archive("RarSfx.exe")).Applies);
    }

    /// <summary>
    /// 前置杂数据：中央目录里的偏移相对归档起点，必须加上格式检测给出的起点，
    /// 否则「目录末端」会落在 EOCD 之前，被误判成目录被截断。
    /// </summary>
    [Fact]
    public void JunkPrefixedCompleteZipIsNotFlagged()
    {
        string path = WithLeadingJunk("SecretZip.zip", "junk.zip", 4096);

        ZipTruncation.Result result = ZipTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"expected={result.ExpectedBytes} actual={result.ActualBytes}");
    }

    /// <summary>前置杂数据 + 尾部被切：结束记录随之消失，必须报残缺</summary>
    [Fact]
    public void JunkPrefixedTruncatedZipIsDetected()
    {
        string path = WithLeadingJunk("SecretZip.zip", "junk-cut.zip", 4096);
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 200);
        }

        ZipTruncation.Result result = ZipTruncation.Inspect(path);
        (Guid format, long offset) = ArchiveFormatDetector.DetectArchiveFormat(path);

        // 诊断信息刻意只含长度/格式/偏移，不含路径：CI 上偶发「不适用」时要能一眼看出是哪一步丢了
        string diagnostics = $"len={new FileInfo(path).Length} format={format} offset={offset} " +
            $"applies={result.Applies} truncated={result.IsTruncated} expected={result.ExpectedBytes} " +
            $"actual={result.ActualBytes} eocdMissing={result.EndRecordMissing}";

        Assert.True(result.Applies, diagnostics);
        Assert.True(result.IsTruncated, diagnostics);
        Assert.True(result.EndRecordMissing, diagnostics);
    }

    /// <summary>
    /// ZIP64 locator 声明的结束记录偏移超过文件末尾：两种偏移写法下都不成立，
    /// 只能是记录被截掉，必须报残缺（这是 review 里「ZIP64 解析失败整套检查被关掉」的回归用例）。
    /// </summary>
    [Fact]
    public void Zip64EndRecordBeyondFileIsDetected()
    {
        string path = Path.Combine(directory, "zip64-cut.zip");

        const int eocd64 = 100;
        const int locator = eocd64 + 56;
        const int eocd = locator + 20;
        byte[] bytes = new byte[eocd + 22];

        void Put(int offset, params byte[] values) => values.CopyTo(bytes, offset);

        Put(0, 0x50, 0x4B, 0x03, 0x04);                       // 本地文件头签名，让格式检测认成 ZIP
        Put(eocd64, 0x50, 0x4B, 0x06, 0x06);                  // ZIP64 EOCD 签名
        Put(locator, 0x50, 0x4B, 0x06, 0x07);                 // ZIP64 locator 签名
        Put(locator + 8, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF); // 指向文件之外
        Put(eocd, 0x50, 0x4B, 0x05, 0x06);                    // EOCD 签名
        Put(eocd + 10, 0xFF, 0xFF);                           // entries = 0xFFFF → ZIP64
        Put(eocd + 12, 0xFF, 0xFF, 0xFF, 0xFF);               // size = 0xFFFFFFFF
        Put(eocd + 16, 0xFF, 0xFF, 0xFF, 0xFF);               // offset = 0xFFFFFFFF

        File.WriteAllBytes(path, bytes);

        ZipTruncation.Result result = ZipTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
        Assert.True(result.EndRecordMissing);
    }

    private string WithLeadingJunk(string sourceName, string targetName, int junkBytes)
    {
        string target = Path.Combine(directory, targetName);
        var junk = new byte[junkBytes];
        new Random(13).NextBytes(junk);

        using var output = File.Create(target);
        output.Write(junk);
        using var input = File.OpenRead(fixture.Archive(sourceName));
        input.CopyTo(output);

        return target;
    }

    /// <summary>端到端：截断的 ZIP 必须以退出码 1 报错，而不是跑完说「未找到密码」；断言只看 ZIP 字样，不绑语言</summary>
    [Fact]
    public void TruncatedZipFailsFastInEndToEnd()
    {
        string path = Truncated("SecretZip.zip", "broken.zip", new FileInfo(fixture.Archive("SecretZip.zip")).Length - 200);

        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{path}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(1, exitCode);
        Assert.Contains("ZIP", output);
    }
}
