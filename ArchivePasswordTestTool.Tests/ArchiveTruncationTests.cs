namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 7z 截断检测（<see cref="ArchiveTruncation"/>）：用明文起始头推算应有长度。
/// <para>
/// 反例：文件被截断或尾卷缺失时，7-Zip 能 Open 但条目数为 0，旧实现当成 header 加密，
/// 于是每个候选都被判错，最后以退出码 0 报「未找到正确的解压密码」。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ArchiveTruncationTests(TestDataFixture fixture) : IDisposable
{
    private readonly string directory = CreateTempDirectory();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-trunc-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void CompleteArchiveMatchesItsStartHeader()
    {
        string path = fixture.Archive("Secret.7z");

        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated);
        Assert.Equal(new FileInfo(path).Length, result.ExpectedBytes);
        Assert.Equal(result.ExpectedBytes, result.ActualBytes);
    }

    [Fact]
    public void TruncatedTailIsDetected()
    {
        string source = fixture.Archive("Secret.7z");
        long originalLength = new FileInfo(source).Length;
        string path = Path.Combine(directory, "cut.7z");

        using (var input = File.OpenRead(source))
        using (var output = File.Create(path))
        {
            input.CopyTo(output, 4096);
            output.SetLength(originalLength - 1000);
        }

        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
        Assert.Equal(originalLength, result.ExpectedBytes);
        Assert.Equal(originalLength - 1000, result.ActualBytes);
    }

    [Fact]
    public void SplitSetIsSummedAcrossVolumes()
    {
        string first = fixture.Archive("SecretSplit.7z.001");
        long sum = Directory.EnumerateFiles(fixture.TestDataDir, "SecretSplit.7z.*")
            .Sum(path => new FileInfo(path).Length);

        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(first);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated);
        Assert.Equal(result.ExpectedBytes, result.ActualBytes);
        Assert.Equal(sum, result.ActualBytes);
    }

    /// <summary>尾卷缺失：各卷之和必然小于起始头给出的总长</summary>
    [Fact]
    public void MissingLastVolumeIsDetected()
    {
        string[] parts = Directory.EnumerateFiles(fixture.TestDataDir, "SecretSplit.7z.*")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (string part in parts[..^1])
        {
            File.Copy(part, Path.Combine(directory, Path.GetFileName(part)));
        }

        string first = Path.Combine(directory, Path.GetFileName(parts[0]));
        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(first);

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
    }

    /// <summary>非 7z（此处为原始载荷）不参与判断</summary>
    [Fact]
    public void NonSevenZipIsNotApplicable()
    {
        Assert.False(ArchiveTruncation.Inspect(fixture.Archive("Payload.bin")).Applies);
    }

    /// <summary>SFX：签名不在偏移 0，本类不猜，交给 7-Zip 自己处理</summary>
    [Fact]
    public void SfxIsNotApplicable()
    {
        Assert.False(ArchiveTruncation.Inspect(fixture.Archive("RarSfx.exe")).Applies);
    }

    /// <summary>
    /// 端到端：截断的 7z 必须以退出码 1 报「归档不完整」，而不是跑完后说「未找到密码」。
    /// 断言用字节数而不是文案，避免依赖界面语言。
    /// </summary>
    [Fact]
    public void TruncatedArchiveFailsFastInEndToEnd()
    {
        string source = fixture.Archive("Secret.7z");
        long originalLength = new FileInfo(source).Length;
        string path = Path.Combine(directory, "broken.7z");

        using (var input = File.OpenRead(source))
        using (var target = File.Create(path))
        {
            input.CopyTo(target, 4096);
            target.SetLength(originalLength - 4096);
        }

        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{path}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(1, exitCode);
        Assert.Contains(originalLength.ToString(), output);
    }
}
