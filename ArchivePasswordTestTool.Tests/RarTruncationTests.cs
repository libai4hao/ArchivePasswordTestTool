namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// RAR 截断检测（<see cref="RarTruncation"/>）：顺块链走到末尾，块跨过 EOF 即判残缺。
/// <para>
/// 反例来自实测：Rar5Single.rar / Rar5Split.part1.rar 各切掉 100 字节后，
/// 程序仍以退出码 0 输出「未找到正确的解压密码」。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class RarTruncationTests(TestDataFixture fixture) : IDisposable
{
    private readonly string directory = CreateTempDirectory();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-rar-" + Guid.NewGuid().ToString("N"));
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

    private string Truncated(string sourceName, string targetName)
    {
        string target = Path.Combine(directory, targetName);
        File.Copy(fixture.Archive(sourceName), target, overwrite: true);

        var info = new FileInfo(target);
        using var stream = info.Open(FileMode.Open, FileAccess.ReadWrite);
        stream.SetLength(info.Length - 100);
        return target;
    }

    [Theory]
    [InlineData("Rar5Single.rar")]
    [InlineData("Rar5Split.part1.rar")]
    public void CompleteRarIsNotFlagged(string name)
    {
        RarTruncation.Result result = RarTruncation.Inspect(fixture.Archive(name));

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"offset={result.Offset}");
    }

    [Fact]
    public void CutTailIsDetected()
    {
        RarTruncation.Result result = RarTruncation.Inspect(Truncated("Rar5Single.rar", "cut.rar"));

        Assert.True(result.Applies);
        Assert.True(result.IsTruncated);
    }

    /// <summary>尾卷被切：跨卷走块时数据区越过末尾</summary>
    [Fact]
    public void CutLastVolumeIsDetected()
    {
        foreach (string part in new[] { "Rar5Split.part1.rar", "Rar5Split.part2.rar" })
        {
            File.Copy(fixture.Archive(part), Path.Combine(directory, part), overwrite: true);
        }

        string last = Path.Combine(directory, "Rar5Split.part3.rar");
        File.Copy(fixture.Archive("Rar5Split.part3.rar"), last, overwrite: true);
        var info = new FileInfo(last);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 100);
        }

        RarTruncation.Result result = RarTruncation.Inspect(Path.Combine(directory, "Rar5Split.part1.rar"));

        Assert.True(result.Applies, $"applies=false offset={result.Offset} len={new FileInfo(last).Length}");
        Assert.True(result.IsTruncated, $"offset={result.Offset}");
    }

    /// <summary>头加密：块头本身是密文，走不了块链，必须退回旧行为而不是报残缺</summary>
    [Fact]
    public void HeaderEncryptedIsNotApplicable()
    {
        Assert.False(RarTruncation.Inspect(fixture.Archive("Rar5HeaderSplit.part1.rar")).Applies);
    }

    /// <summary>
    /// SFX：块链从格式检测给出的偏移起走（4 KB MZ 桩之后才是归档），
    /// 完整包不能被当成残缺，也不能因为不在偏移 0 就整段放弃检查。
    /// </summary>
    [Fact]
    public void SfxIsInspectedFromItsOffset()
    {
        RarTruncation.Result result = RarTruncation.Inspect(fixture.Archive("RarSfx.exe"));

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"offset={result.Offset}");
    }

    /// <summary>前置杂数据：起点由格式检测给出，完整包不能被算成残缺</summary>
    [Fact]
    public void JunkPrefixedCompleteRarIsNotFlagged()
    {
        string path = WithLeadingJunk(4096);

        RarTruncation.Result result = RarTruncation.Inspect(path);

        Assert.True(result.Applies);
        Assert.False(result.IsTruncated, $"offset={result.Offset}");
    }

    /// <summary>前置杂数据 + 尾部被切：越过末尾的数据区仍要被抓到</summary>
    [Fact]
    public void JunkPrefixedCutTailIsDetected()
    {
        string path = WithLeadingJunk(4096);
        var info = new FileInfo(path);
        using (var stream = info.Open(FileMode.Open, FileAccess.ReadWrite))
        {
            stream.SetLength(info.Length - 100);
        }

        RarTruncation.Result result = RarTruncation.Inspect(path, out string diagnosis);

        // 诊断只含长度/结论/原因，不含路径：CI 偶发「不适用」时一眼看出是格式探测还是块链走丢了
        // （info.Length 是 FileInfo 缓存的截断前长度，实际长度另取一次）
        string diagnostics = $"len={info.Length} actualLen={new FileInfo(path).Length} " +
            $"applies={result.Applies} truncated={result.IsTruncated} offset={result.Offset} why={diagnosis} " +
            DescribeFile(path);
        Assert.True(result.Applies, diagnostics);
        Assert.True(result.IsTruncated, diagnostics);
    }

    private static string DescribeFile(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            int sigAt = bytes.AsSpan().IndexOf(new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 });
            var detect = ArchiveFormatDetector.DetectArchiveFormat(path);
            int headLength = Math.Min(8, bytes.Length);
            return $"rarSigAt={sigAt} detect={detect.Format}/{detect.Offset} " +
                $"head={Convert.ToHexString(bytes.AsSpan(0, headLength))}";
        }
        catch (Exception exception)
        {
            return $"fileStateError={exception.GetType().Name}:{exception.Message}";
        }
    }

    private string WithLeadingJunk(int junkBytes)
    {
        string target = Path.Combine(directory, "junk-single.rar");
        var junk = new byte[junkBytes];
        new Random(17).NextBytes(junk);

        using var output = File.Create(target);
        output.Write(junk);
        using var input = File.OpenRead(fixture.Archive("Rar5Single.rar"));
        input.CopyTo(output);

        return target;
    }

    [Fact]
    public void NonRarIsNotApplicable()
    {
        Assert.False(RarTruncation.Inspect(fixture.Archive("Secret.7z")).Applies);
    }

    /// <summary>端到端：截断的 RAR 必须以退出码 1 报错，断言只看 RAR 字样，不绑语言</summary>
    [Fact]
    public void TruncatedRarFailsFastInEndToEnd()
    {
        string path = Truncated("Rar5Single.rar", "broken.rar");

        string dict = Path.Combine(directory, "dict.txt");
        File.WriteAllText(dict, "wrong1\nwrong2\n");

        var (exitCode, output) = TestProcessRunner.RunTool(
            $"-D \"{dict}\" -F \"{path}\" -NoGpu -NoQuery -NoReport",
            new SilentTestOutput());

        Assert.Equal(1, exitCode);
        Assert.Contains("RAR", output);
    }
}
