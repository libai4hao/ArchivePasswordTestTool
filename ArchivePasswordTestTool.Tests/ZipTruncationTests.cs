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

    /// <summary>SFX/自解压：签名不在偏移 0，留给 7-Zip 自己判断</summary>
    [Fact]
    public void SfxIsNotApplicable()
    {
        Assert.False(ZipTruncation.Inspect(fixture.Archive("RarSfx.exe")).Applies);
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
