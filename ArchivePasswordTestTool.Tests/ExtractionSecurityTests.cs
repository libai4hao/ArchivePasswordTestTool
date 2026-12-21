using System.Diagnostics;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 安全解压（PR-2）：重解析点拦截（目标祖先/目标内部）、staging 隔离与失败清理、资源上限、
/// 安全落盘原语（新建不覆盖 / 句柄级复核 / 合并拒绝重解析目标）。全部真机跑 Windows junction。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class ExtractionSecurityTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttExtractSec{Guid.NewGuid():N}");

    private static string DllPath =>
        SevenZip.LocateInstalledLibrary() ?? EmbeddedSevenZip.TryExtractDll()!;

    public void Dispose()
    {
        try
        {
            // 先删 junction（若还留着），再删整棵临时目录
            if (Directory.Exists(_dir))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(_dir, "*", SearchOption.AllDirectories))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    {
                        Directory.Delete(entry);
                    }
                }
            }
        }
        catch
        {
            // 尽力而为
        }

        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Work(string name)
    {
        Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, name);
    }

    /// <summary>创建目录 junction（不需要管理员权限）；失败返回 false</summary>
    private static bool TryCreateJunction(string link, string target)
    {
        Directory.CreateDirectory(target);
        return RunMklink($"/J \"{link}\" \"{target}\"");
    }

    /// <summary>创建目录符号链接（需要管理员或开发者模式）；失败返回 false</summary>
    private static bool TryCreateSymlink(string link, string target)
    {
        Directory.CreateDirectory(target);
        return RunMklink($"/D \"{link}\" \"{target}\"");
    }

    private static bool RunMklink(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c mklink " + arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            process.WaitForExit(15_000);
            return process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>先真实解一次，拿到归档里成员的相对路径（各样本可能带内部子目录）</summary>
    private string DiscoverMemberRelativePath()
    {
        string probe = Work("probe");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, probe, new ExtractOptions());
        Assert.Null(outcome.Error);
        string[] files = Directory.GetFiles(probe, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        return Path.GetRelativePath(probe, files[0]);
    }

    /// <summary>目标路径的祖先层里存在 junction：整个解压被拒绝，真实目录里不会出现任何文件</summary>
    [Fact]
    public void JunctionOnDestinationAncestorBlocksExtraction()
    {
        string outside = Work("outside");
        string link = Path.Combine(_dir, "link-root");
        Assert.True(TryCreateJunction(link, outside), "无法创建 junction（需要 Windows mklink /J）");

        string dest = Path.Combine(link, "Secret");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest, new ExtractOptions());

        Assert.NotNull(outcome.Error);
        Assert.Equal(0, outcome.FileCount);
        Assert.False(Directory.Exists(Path.Combine(outside, "Secret")));
    }

    /// <summary>符号链接（若本机允许创建）同样被拒绝</summary>
    [Fact]
    public void SymlinkOnDestinationAncestorBlocksExtraction()
    {
        string outside = Work("outside-symlink");
        string link = Path.Combine(_dir, "link-dir");
        if (!TryCreateSymlink(link, outside))
        {
            output.WriteLine("本机不允许创建符号链接（无权限/未开发者模式），跳过");
            return;
        }

        string dest = Path.Combine(link, "Secret");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest, new ExtractOptions());

        Assert.NotNull(outcome.Error);
        Assert.False(Directory.Exists(Path.Combine(outside, "Secret")));
    }

    /// <summary>
    /// 目标目录内部已有 junction（覆盖模式）：拒绝解压，junction 指向的外部目录不会被写入
    /// </summary>
    [Fact]
    public void JunctionInsideDestinationBlocksOverwriteExtraction()
    {
        string outside = Work("outside-inner");
        Directory.CreateDirectory(outside);
        string marker = Path.Combine(outside, "keep.txt");
        File.WriteAllText(marker, "untouched");

        string relative = DiscoverMemberRelativePath();
        string dest = Work("dest-inner");
        Directory.CreateDirectory(dest);
        string linkPath = Path.Combine(dest, relative);
        string? parent = Path.GetDirectoryName(linkPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        // 7z 样本成员是文件；junction 只能指向目录，所以把成员名当作「目录 junction」，检验整包被拦
        string realDir = Path.Combine(outside, "target-dir");
        Directory.CreateDirectory(realDir);
        Assert.True(TryCreateJunction(linkPath, realDir), "无法创建 junction");

        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Overwrite: true));

        Assert.NotNull(outcome.Error);
        Assert.Equal("untouched", File.ReadAllText(marker));
        Assert.Empty(Directory.GetFiles(realDir));
    }

    /// <summary>失败时 staging 被清理、目标目录不被创建（不会留下半成品目录）</summary>
    [Fact]
    public void FailedExtractionCleansStagingAndLeavesNoPartialTarget()
    {
        string dest = Work("failed-limit");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Limits: new ExtractLimits(MaxSingleFileBytes: 100)));

        Assert.NotNull(outcome.Error);
        Assert.False(Directory.Exists(dest));
        Assert.Empty(Directory.GetDirectories(_dir, ".*aptt-staging*"));
    }

    /// <summary>声明总大小超过总上限：预检直接拒绝</summary>
    [Fact]
    public void TotalSizeLimitRejectsBeforeWriting()
    {
        string dest = Work("failed-total-limit");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Limits: new ExtractLimits(MaxTotalBytes: 1024)));

        Assert.NotNull(outcome.Error);
        Assert.False(Directory.Exists(dest));
        Assert.Empty(Directory.GetDirectories(_dir, ".*aptt-staging*"));
    }

    /// <summary>文件数上限（0 个文件都不许）</summary>
    [Fact]
    public void FileCountLimitStopsExtraction()
    {
        string dest = Work("failed-file-limit");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Limits: new ExtractLimits(MaxFiles: 0)));

        Assert.NotNull(outcome.Error);
        Assert.False(Directory.Exists(dest));
    }

    /// <summary>成功解压后 staging 目录已清理，内容完整落在目标目录</summary>
    [Fact]
    public void SuccessfulExtractionLeavesNoStagingDirectory()
    {
        string dest = Work("success");
        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest, new ExtractOptions());

        Assert.Null(outcome.Error);
        Assert.Single(Directory.GetFiles(dest, "Payload.bin", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(_dir, ".*aptt-staging*"));
    }

    /// <summary>覆盖率模式下目标里已有普通文件：被覆盖且不产生 staging 残留</summary>
    [Fact]
    public void OverwriteReplacesExistingRegularFile()
    {
        string dest = Work("overwrite");
        Directory.CreateDirectory(dest);
        string relative = DiscoverMemberRelativePath();
        string target = Path.Combine(dest, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "old");

        var outcome = ArchiveContext.Extract(
            DllPath, fx.Archive("Secret.7z"), TestDataFixture.CorrectPassword, dest,
            new ExtractOptions(Overwrite: true));

        Assert.Null(outcome.Error);
        Assert.Equal(51200, new FileInfo(target).Length);
    }

    // ---- 安全落盘原语 ----

    [Fact]
    public void FindReparsePointDetectsJunctionLayer()
    {
        string outside = Work("primitive-outside");
        string link = Path.Combine(_dir, "primitive-link");
        Assert.True(TryCreateJunction(link, outside));

        Assert.Equal(link, SafeExtraction.FindReparsePointOnPath(Path.Combine(link, "a", "b")));
        Assert.Null(SafeExtraction.FindReparsePointOnPath(Path.Combine(outside, "a", "b")));
    }

    [Fact]
    public void EnsureDirectoryTreeRejectsJunctionLayer()
    {
        string outside = Work("tree-outside");
        string root = Work("tree-root");
        Directory.CreateDirectory(root);
        string link = Path.Combine(root, "sub");
        Assert.True(TryCreateJunction(link, outside));

        Assert.Throws<ExtractionBlockedException>(() =>
            SafeExtraction.EnsureDirectoryTree(root, Path.Combine(link, "deep")));
    }

    [Fact]
    public void CreateNewFileRefusesExistingFile()
    {
        string root = Work("create-root");
        Directory.CreateDirectory(root);
        string target = Path.Combine(root, "a.txt");
        File.WriteAllText(target, "old");

        Assert.Throws<IOException>(() => SafeExtraction.CreateNewFile(target, root));
        Assert.Equal("old", File.ReadAllText(target));
    }

    [Fact]
    public void CreateNewFileRejectsPathOutsideRoot()
    {
        string root = Work("create-root2");
        Directory.CreateDirectory(root);
        string outside = Work("create-outside");

        Assert.Throws<ExtractionBlockedException>(() =>
            SafeExtraction.CreateNewFile(Path.Combine(outside, "a.txt"), root));
    }

    [Fact]
    public void MergeStagingRefusesReparseTargetDirectory()
    {
        string staging = Work("merge-staging");
        string outside = Work("merge-outside");
        string dest = Work("merge-dest");
        Directory.CreateDirectory(Path.Combine(staging, "sub"));
        File.WriteAllText(Path.Combine(staging, "sub", "file.txt"), "new");
        Directory.CreateDirectory(dest);
        string link = Path.Combine(dest, "sub");
        Assert.True(TryCreateJunction(link, outside));

        Assert.Throws<ExtractionBlockedException>(() =>
            SafeExtraction.MergeStaging(staging, dest, overwrite: true));
        Assert.False(File.Exists(Path.Combine(outside, "file.txt")));
    }

    // ---- 三态重解析点查询：查询失败（Unknown）必须 fail-closed，不能当成「安全」 ----

    /// <summary>悬空 junction：Directory.Exists / File.Exists 都是 false，但属性查询能看出它本身是重解析点</summary>
    [Fact]
    public void DanglingJunctionIsDetectedAsReparsePoint()
    {
        string target = Work("dangling-target");
        string link = Path.Combine(_dir, "dangling-link");
        Assert.True(TryCreateJunction(link, target));
        Directory.Delete(target);

        // 目标已删、junction 悬空：无论 Exists 系列返回什么，属性查询必须能认出它是重解析点
        Assert.False(Directory.Exists(target));
        Assert.Equal(ReparsePointState.IsReparsePoint, SafeExtraction.QueryReparsePoint(link));
        Assert.Equal(link, SafeExtraction.FindReparsePointOnPath(Path.Combine(link, "a", "b")));
    }

    [Fact]
    public void QueryReparsePointDistinguishesMissingFromNormal()
    {
        string root = Work("query-root");
        Directory.CreateDirectory(root);
        string normal = Path.Combine(root, "normal.txt");
        File.WriteAllText(normal, "x");

        Assert.Equal(ReparsePointState.NotReparsePoint, SafeExtraction.QueryReparsePoint(normal));
        Assert.Equal(ReparsePointState.NotReparsePoint, SafeExtraction.QueryReparsePoint(Path.Combine(root, "missing.txt")));
        Assert.Equal(ReparsePointState.NotReparsePoint, SafeExtraction.QueryReparsePoint(Path.Combine(root, "missing-dir", "deeper.txt")));
    }

    [Fact]
    public void FindReparsePointTreatsUnknownAsBlocked()
    {
        string root = Work("unknown-find");
        string layer = Path.Combine(root, "one");
        string full = Path.Combine(layer, "two", "three");

        string? found = SafeExtraction.FindReparsePointOnPath(full, path =>
            string.Equals(Path.GetFullPath(path), layer, StringComparison.OrdinalIgnoreCase)
                ? ReparsePointState.Unknown
                : ReparsePointState.NotReparsePoint);

        Assert.Equal(layer, found);
    }

    [Fact]
    public void EnsureDirectoryTreeRejectsUnknownState()
    {
        string root = Work("tree-unknown-root");
        Directory.CreateDirectory(root);
        string blocked = Path.Combine(root, "sub");

        Assert.Throws<ExtractionBlockedException>(() => SafeExtraction.EnsureDirectoryTree(
            root,
            Path.Combine(blocked, "deep"),
            path => string.Equals(Path.GetFullPath(path), blocked, StringComparison.OrdinalIgnoreCase)
                ? ReparsePointState.Unknown
                : ReparsePointState.NotReparsePoint));

        Assert.False(Directory.Exists(blocked));
    }

    [Fact]
    public void CreateNewFileRejectsUnknownState()
    {
        string root = Work("create-unknown-root");
        Directory.CreateDirectory(root);
        string target = Path.Combine(root, "a.txt");

        Assert.Throws<ExtractionBlockedException>(() => SafeExtraction.CreateNewFile(
            target,
            root,
            path => string.Equals(Path.GetFullPath(path), target, StringComparison.OrdinalIgnoreCase)
                ? ReparsePointState.Unknown
                : ReparsePointState.NotReparsePoint));

        Assert.False(File.Exists(target));
    }

    [Fact]
    public void MergeStagingRejectsUnknownTargetState()
    {
        string staging = Work("merge-unknown-staging");
        string dest = Work("merge-unknown-dest");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(dest);
        string source = Path.Combine(staging, "file.txt");
        File.WriteAllText(source, "new");
        string target = Path.Combine(dest, "file.txt");

        Assert.Throws<ExtractionBlockedException>(() => SafeExtraction.MergeStaging(
            staging,
            dest,
            overwrite: true,
            probe: path => string.Equals(Path.GetFullPath(path), target, StringComparison.OrdinalIgnoreCase)
                ? ReparsePointState.Unknown
                : ReparsePointState.NotReparsePoint));

        Assert.False(File.Exists(target));
        Assert.True(File.Exists(source), "被拒绝的合并不应移走 staging 里的文件");
    }

    [Fact]
    public void MergeStagingRejectsUnknownDestinationLayer()
    {
        string staging = Work("merge-unknown-dest-staging");
        string dest = Work("merge-unknown-dest-dest");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "file.txt"), "new");

        Assert.Throws<ExtractionBlockedException>(() => SafeExtraction.MergeStaging(
            staging,
            dest,
            overwrite: true,
            probe: path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)
                ? ReparsePointState.Unknown
                : ReparsePointState.NotReparsePoint));

        Assert.False(Directory.Exists(dest), "目标层不可验证时不应创建目标目录");
    }

    // ---- CLI 接线 ----

    [Fact]
    public void CliJunctionExtractRootIsBlockedAndReportedInLedger()
    {
        string outside = Work("cli-outside");
        string link = Path.Combine(_dir, "cli-link");
        Assert.True(TryCreateJunction(link, outside));
        string ledger = Path.Combine(_dir, "ledger.json");

        var (exitCode, text) = TestProcessRunner.RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -NoQuery -NoReport -X \"{link}\" -Json \"{ledger}\"",
            output);

        Assert.Equal(0, exitCode);
        Assert.False(Directory.Exists(Path.Combine(outside, "Secret")), text);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ledger));
        System.Text.Json.JsonElement target = document.RootElement.GetProperty("targets")[0];
        System.Text.Json.JsonElement extract = target.GetProperty("extract");
        Assert.False(extract.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrEmpty(extract.GetProperty("error").GetString()));
    }

    [Fact]
    public void CliExtractLimitOptionsAreParsed()
    {
        Options options = Options.Parse(
        [
            "-F", fx.Archive("Secret.7z"), "-D", fx.Dict("DictOK.txt"),
            "-ExtractMaxFiles", "7", "-ExtractMaxTotalMB", "8", "-ExtractMaxFileMB", "9",
        ]);

        ExtractLimits limits = ExtractLimits.FromOptions(options);
        Assert.Equal(7, limits.MaxFiles);
        Assert.Equal(8L * 1024 * 1024, limits.MaxTotalBytes);
        Assert.Equal(9L * 1024 * 1024, limits.MaxSingleFileBytes);
    }
}