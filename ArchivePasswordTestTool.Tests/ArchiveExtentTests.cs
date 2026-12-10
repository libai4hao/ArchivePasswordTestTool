namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 归档范围探测与 <c>-SeparateArchive</c>：把「文件里哪一段才是归档」算准并拷出来。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ArchiveExtentTests(TestDataFixture fixture) : IDisposable
{
    private readonly string directory = CreateTempDirectory();

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "aptt-extent-" + Guid.NewGuid().ToString("N"));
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

    private string Compose(string name, string source, int leadingJunk, int trailingJunk)
    {
        string path = Path.Combine(directory, name);
        byte[] archive = File.ReadAllBytes(source);

        using var output = File.Create(path);
        output.Write(new byte[leadingJunk]);
        output.Write(archive);

        if (trailingJunk > 0)
        {
            var junk = new byte[trailingJunk];
            new Random(7).NextBytes(junk);
            output.Write(junk);
        }

        return path;
    }

    [Fact]
    public void PlainArchiveCoversWholeFile()
    {
        string path = fixture.Archive("SecretZip.zip");

        Assert.True(ArchiveExtent.TryGet(path, out long start, out long end));
        Assert.Equal(0, start);
        Assert.Equal(new FileInfo(path).Length, end);
    }

    [Fact]
    public void SevenZipLeadingJunkShiftsStart()
    {
        string path = Compose("lead.7z", fixture.Archive("Secret.7z"), 4096, 0);

        Assert.True(ArchiveExtent.TryGet(path, out long start, out long end));
        Assert.Equal(4096, start);
        Assert.Equal(4096 + new FileInfo(fixture.Archive("Secret.7z")).Length, end);
    }

    [Fact]
    public void ZipTrailingJunkShrinksEnd()
    {
        string path = Compose("trail.zip", fixture.Archive("SecretZip.zip"), 1024, 2048);

        Assert.True(ArchiveExtent.TryGet(path, out long start, out long end));
        Assert.Equal(1024, start);
        Assert.Equal(1024 + new FileInfo(fixture.Archive("SecretZip.zip")).Length, end);
    }

    /// <summary>RAR 的终点算不出来时明确返回 false，不猜</summary>
    [Fact]
    public void RarEndIsUnknown()
    {
        Assert.False(ArchiveExtent.TryGet(fixture.Archive("Rar5Single.rar"), out _, out _));
    }

    [Fact]
    public void WriteCopiesOnlyArchiveBytes()
    {
        string source = fixture.Archive("Secret.7z");
        string path = Compose("write.7z", source, 2048, 1024);
        string target = Path.Combine(directory, "write[clean].7z");

        Assert.True(ArchiveExtent.TryGet(path, out long start, out long end));
        ArchiveExtent.Write(path, start, end, target);

        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
    }

    /// <summary>端到端：-SeparateArchive 导出 [clean] 副本，且副本本身就是可用的归档</summary>
    [Fact]
    public void SeparateArchiveWritesCleanCopyEndToEnd()
    {
        string source = fixture.Archive("Secret.7z");
        string path = Compose("e2e.7z", source, 4096, 512);

        var (exitCode, _) = TestProcessRunner.RunTool(
            $"-D \"{fixture.Dict("DictOK.txt")}\" -F \"{path}\" -NoGpu -NoQuery -NoReport -SeparateArchive",
            new SilentTestOutput());

        string target = Path.Combine(directory, "e2e[clean].7z");

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(target));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
    }
}
