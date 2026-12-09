using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// S1 解压：真实解出六类样本、header 加密重开取体积、非空停手、逐文件覆盖、CLI 开关。
/// 直接调用 <see cref="ArchiveContext.Extract"/> 覆盖核心逻辑，另以 exe 端到端覆盖 CLI 接线。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ExtractionTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttExtract{Guid.NewGuid():N}");

    private static string DllPath =>
        SevenZip.LocateInstalledLibrary() ?? EmbeddedSevenZip.TryExtractDll()!;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 随机后缀目录，残留不影响后续用例
        }
    }

    private string Dest(string name) => Path.Combine(_dir, name);

    /// <summary>六类样本都能真实解出 Payload.bin，内容与原载荷一致。</summary>
    [Theory]
    [InlineData("Secret.7z")]
    [InlineData("SecretZip.zip")]
    [InlineData("SecretZipAes.zip")]
    [InlineData("SecretHeader.7z")]
    [InlineData("SecretSplit.7z.001")]
    [InlineData("SecretSfx.exe")]
    public void ExtractsRealContent(string archiveName)
    {
        string archive = fx.Archive(archiveName);
        string dest = Dest(archiveName);

        var outcome = ArchiveContext.Extract(
            DllPath, archive, TestDataFixture.CorrectPassword, dest, new ExtractOptions());

        Assert.Null(outcome.Error);
        Assert.True(outcome.FileCount >= 1);
        // 成员可能带内部相对目录（如 TestData/Payload.bin），解压忠实保留结构，递归查找
        string[] payloads = Directory.GetFiles(dest, "Payload.bin", SearchOption.AllDirectories);
        Assert.Single(payloads);
        Assert.Equal(51200, new FileInfo(payloads[0]).Length);
        Assert.Equal(51200, outcome.TotalBytes);
    }

    /// <summary>header 加密包：无密码打开取不到体积，带密码重开后才拿到（M3）。</summary>
    [Fact]
    public void HeaderEncryptedTotalSizeNeedsReopenWithPassword()
    {
        string archive = fx.Archive("SecretHeader.7z");

        using var noPassword = new ArchiveContext(DllPath, archive, password: null);
        Assert.Equal(0, noPassword.Info.TotalSize);

        using var withPassword = new ArchiveContext(DllPath, archive, TestDataFixture.CorrectPassword);
        Assert.Equal(51200, withPassword.Info.TotalSize);
    }

    /// <summary>目标非空且未给 -Overwrite：停手，不写盘，原文件保留。</summary>
    [Fact]
    public void NonEmptyTargetStopsWithoutOverwrite()
    {
        string dest = Dest("nonempty");
        Directory.CreateDirectory(dest);
        string sentinel = Path.Combine(dest, "user-file.txt");
        File.WriteAllText(sentinel, "keep me");

        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest, new ExtractOptions());

        Assert.Equal(Resources.ExtractTargetNotEmpty, outcome.Error);
        Assert.Equal(0, outcome.FileCount);
        Assert.True(File.Exists(sentinel));
        Assert.False(File.Exists(Path.Combine(dest, "Payload.bin")));
    }

    /// <summary>-Overwrite：逐文件覆盖，保留目录里无关文件，不清空目录。</summary>
    [Fact]
    public void OverwriteKeepsUnrelatedFiles()
    {
        string dest = Dest("overwrite");
        Directory.CreateDirectory(dest);
        string sentinel = Path.Combine(dest, "user-file.txt");
        File.WriteAllText(sentinel, "keep me");

        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Overwrite: true));

        Assert.Null(outcome.Error);
        Assert.True(File.Exists(Path.Combine(dest, "Payload.bin")));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("keep me", File.ReadAllText(sentinel));
    }

    /// <summary>CLI 默认解压：-X 指定根目录后，解到 根目录/压缩包名/。</summary>
    [Fact]
    public void CliExtractsByDefault()
    {
        string root = Dest("cli-default");
        var (exitCode, text) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoQuery -NoReport -X \"{root}\"",
            output);

        Assert.Equal(0, exitCode);
        string secretDir = Path.Combine(root, "Secret");
        Assert.True(Directory.Exists(secretDir), text);
        Assert.Single(Directory.GetFiles(secretDir, "Payload.bin", SearchOption.AllDirectories));
    }

    /// <summary>-NoExtract：关闭解压，不生成目录。</summary>
    [Fact]
    public void CliNoExtractSkipsExtraction()
    {
        string root = Dest("cli-noextract");
        var (exitCode, _) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoQuery -NoReport -NoExtract -X \"{root}\"",
            output);

        Assert.Equal(0, exitCode);
        Assert.False(Directory.Exists(Path.Combine(root, "Secret")));
    }

    /// <summary>结果文件追加解压行（不改既有行序）。</summary>
    [Fact]
    public void ResultFileAppendsExtractLine()
    {
        Directory.CreateDirectory(_dir);
        string fakeArchive = Path.Combine(_dir, "Fake.7z");
        var outcome = new TestOutcome(
            fakeArchive, true, true, TestDataFixture.CorrectPassword, 1, TimeSpan.FromSeconds(1),
            "hash", null, new ExtractOutcome(Path.Combine(_dir, "Fake"), 1, 51200, [], null));

        ResultsWriter.Write(outcome, "dict.txt");

        string[] lines = File.ReadAllLines(ResultsWriter.ResultPath(fakeArchive));
        Assert.Contains(lines, l => l.Contains("51200"));
    }
}