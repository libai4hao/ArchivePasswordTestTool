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

    /// <summary>
    /// 前置杂数据：归档起点由格式检测给出，推算长度必须从该偏移起算，
    /// 否则完整包会被算短、误报「归档不完整」。
    /// </summary>
    [Fact]
    public void JunkPrefixedCompleteArchiveMatchesStartHeader()
    {
        const int junkBytes = 4096;
        string path = WithLeadingJunk("Secret.7z", "junk.7z", junkBytes);
        long originalLength = new FileInfo(fixture.Archive("Secret.7z")).Length;

        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated);
        Assert.Equal(originalLength + junkBytes, result.ExpectedBytes);
        Assert.Equal(result.ExpectedBytes, result.ActualBytes);
    }

    /// <summary>被瞬时占用时，严格探测必须抛给外层重试；占用解除后 Inspect 恢复正常</summary>
    [Fact]
    public void TransientLockDuringDetectionIsRetriedByIntegrityCheck()
    {
        string path = WithLeadingJunk("Secret.7z", "locked.7z", 4096);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => ArchiveFormatDetector.DetectArchiveFormatChecked(path));
            Assert.False(ArchiveTruncation.Inspect(path).Applies);
        }

        Assert.True(ArchiveTruncation.Inspect(path).Applies);
    }

    /// <summary>前置杂数据 + 尾部被截：仍要按「归档起点 + 起始头声明的总长」抓到</summary>
    [Fact]
    public void JunkPrefixedTruncatedTailIsDetected()
    {
        string path = WithLeadingJunk("Secret.7z", "junk-cut.7z", 4096);
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 1000);
        }

        ArchiveTruncation.Result result = ArchiveTruncation.Inspect(path);
        (Guid format, long offset) = ArchiveFormatDetector.DetectArchiveFormat(path);

        // 只含长度/格式/偏移，不含路径：CI 偶发「不适用」时要能看出是哪一步丢了
        string diagnostics = $"len={new FileInfo(path).Length} format={format} offset={offset} " +
            $"applies={result.Applies} expected={result.ExpectedBytes} actual={result.ActualBytes}";

        Assert.True(result.Applies, diagnostics);
        Assert.True(result.IsTruncated, diagnostics);
        Assert.Equal(new FileInfo(path).Length, result.ActualBytes);
        Assert.True(result.ExpectedBytes > result.ActualBytes, diagnostics);
    }

    /// <summary>端到端：前置杂数据 + 截断，同样必须以退出码 1 报「归档不完整」</summary>
    [Fact]
    public void JunkPrefixedTruncatedArchiveFailsFastInEndToEnd()
    {
        string path = WithLeadingJunk("Secret.7z", "junk-broken.7z", 8192);
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 4096);
        }

        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{path}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(1, exitCode);
        string expectedLength = (new FileInfo(fixture.Archive("Secret.7z")).Length + 8192).ToString();
        // 断言失败时把完整输出与磁盘文件状态带出来：区分「未识别格式」「读到的文件内容不对」还是「7z 报错」
        string fileState = DescribeFile(path, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C]);
        Assert.True(output.Contains(expectedLength, StringComparison.Ordinal),
            $"expected length={expectedLength}, exit={exitCode}, {fileState}\n{output}");
    }

    private static string DescribeFile(string path, byte[] signature)
    {
        try
        {
            long length = new FileInfo(path).Length;
            byte[] bytes = File.ReadAllBytes(path);
            int sigAt = bytes.AsSpan().IndexOf(signature);
            var detect = ArchiveFormatDetector.DetectArchiveFormat(path);
            int headLength = Math.Min(8, bytes.Length);
            return $"actualLen={length} sigAt={sigAt} detect={detect.Format}/{detect.Offset} " +
                $"head={Convert.ToHexString(bytes.AsSpan(0, headLength))}";
        }
        catch (Exception exception)
        {
            return $"fileStateError={exception.GetType().Name}:{exception.Message}";
        }
    }

    private string WithLeadingJunk(string sourceName, string targetName, int junkBytes)
    {
        string target = Path.Combine(directory, targetName);
        var junk = new byte[junkBytes];
        new Random(11).NextBytes(junk);

        using var output = File.Create(target);
        output.Write(junk);
        using var input = File.OpenRead(fixture.Archive(sourceName));
        input.CopyTo(output);

        return target;
    }

    /// <summary>RAR SFX（签名不在偏移 0）不是 7z，本类不参与</summary>
    [Fact]
    public void RarSfxIsNotApplicable()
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
