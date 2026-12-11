namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Exclude / -Ext 的选择语义，以及 -FileList 的读取规则。
/// 三者都只影响「扫目录」的结果：用户点名的文件必须照跑，否则规则一旦写错就只剩「什么都没做」。
/// </summary>
public sealed class ArchiveSelectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttSelect{Guid.NewGuid():N}");

    public ArchiveSelectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Touch(string name)
    {
        string path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not a real archive");
        return path;
    }

    // ---- -Exclude ----

    [Fact]
    public void ExcludeWildcardMatchesWholeFileName()
    {
        var selection = new ArchiveSelection(ArchiveSelection.ParseExcludes(["*.bak"]), ArchiveSelection.DefaultExtensions);

        Assert.True(selection.IsExcluded("x.bak"));
        Assert.False(selection.IsExcluded("x.zip"));
    }

    [Fact]
    public void PlainExcludeIsSubstringMatch()
    {
        var selection = new ArchiveSelection(ArchiveSelection.ParseExcludes(["temp"]), ArchiveSelection.DefaultExtensions);

        Assert.True(selection.IsExcluded("old-temp-1.zip"));
        Assert.False(selection.IsExcluded("final.zip"));
    }

    [Fact]
    public void ExcludeIsCaseInsensitiveAndSplitsOnSemicolon()
    {
        var selection = new ArchiveSelection(ArchiveSelection.ParseExcludes(["*.TMP;backup"]), ArchiveSelection.DefaultExtensions);

        Assert.True(selection.IsExcluded("a.tmp"));
        Assert.True(selection.IsExcluded("MyBackup.zip"));
    }

    // ---- -Ext ----

    [Fact]
    public void ExtParseNormalizesDotsAndCase()
    {
        Assert.Equal([".7z", ".zip"], ArchiveSelection.ParseExtensions(["7Z; .Zip"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("*.7z")]
    [InlineData("a/b")]
    public void ExtParseRejectsInvalidValues(string value)
    {
        Assert.ThrowsAny<ArgumentException>(() => ArchiveSelection.ParseExtensions([value]));
    }

    [Fact]
    public void ExtAllowsVolumeBaseExtension()
    {
        var selection = new ArchiveSelection([], ArchiveSelection.ParseExtensions(["7z"]));

        // 限定了 7z 却把 a.7z.001 排除掉，用户就一个分卷都扫不到
        Assert.True(selection.AllowsExtension("a.7z.001"));
        Assert.False(selection.AllowsExtension("a.zip.001"));
    }

    [Fact]
    public void ExtFiltersByExtension()
    {
        var selection = new ArchiveSelection([], ArchiveSelection.ParseExtensions(["zip"]));

        Assert.True(selection.AllowsExtension("a.zip"));
        Assert.False(selection.AllowsExtension("a.7z"));
    }

    // ---- 目录展开 ----

    [Fact]
    public void DirectoryScanSkipsExcludedFilesWithReason()
    {
        string kept = Touch("keep.zip");
        string excluded = Touch("weekly-backup.zip");

        var enumeration = ArchiveEnumerator.Expand(
            [_dir], new ArchiveSelection(ArchiveSelection.ParseExcludes(["backup"]), ArchiveSelection.DefaultExtensions));

        Assert.DoesNotContain(excluded, enumeration.Archives);
        Assert.Contains(enumeration.Skipped, entry => entry.Path == excluded && entry.Reason == ArchiveSkipReason.Excluded);

        // 未被排除的文件仍按签名判断（内容不是归档 → 不识别，而不是被吞掉）
        Assert.DoesNotContain(kept, enumeration.Archives);
        Assert.Contains(enumeration.Skipped, entry => entry.Path == kept && entry.Reason == ArchiveSkipReason.Unrecognized);
    }

    [Fact]
    public void ExtFilterSilentlyIgnoresOtherExtensions()
    {
        Touch("a.7z");
        string zip = Touch("b.zip");

        var enumeration = ArchiveEnumerator.Expand(
            [_dir], new ArchiveSelection([], ArchiveSelection.ParseExtensions(["zip"])));

        Assert.DoesNotContain(enumeration.Skipped, entry => entry.Path.EndsWith("a.7z", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(enumeration.Skipped, entry => entry.Path == zip && entry.Reason == ArchiveSkipReason.Unrecognized);
    }

    [Fact]
    public void ExplicitFilesIgnoreExcludeRules()
    {
        string explicitFile = Touch("must-run.zip");

        var enumeration = ArchiveEnumerator.Expand(
            [explicitFile], new ArchiveSelection(ArchiveSelection.ParseExcludes(["*"]), ArchiveSelection.DefaultExtensions));

        // 点名即照跑：即使规则能匹配上，也不参与过滤
        Assert.Equal([Path.GetFullPath(explicitFile)], enumeration.Archives);
    }

    // ---- -FileList ----

    [Fact]
    public void FileListReadsRelativePathsAndSkipsCommentsAndBlanks()
    {
        string first = Touch(Path.Combine("sub", "a.zip"));
        string second = Touch("b.zip");
        string list = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(list, ["# 这次要跑的一批", "", "sub/a.zip", second]);

        var entries = ArchiveFileList.Read(list);

        Assert.Equal([Path.GetFullPath(first), Path.GetFullPath(second)], entries);
    }

    [Fact]
    public void FileListMissingEntryThrows()
    {
        string list = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(list, ["gone.zip"]);

        var ex = Assert.Throws<FileNotFoundException>(() => ArchiveFileList.Read(list));
        Assert.Contains("gone.zip", ex.Message);
    }

    [Fact]
    public void FileListWithoutEntriesThrows()
    {
        string list = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(list, ["# 只有注释", ""]);

        Assert.Throws<FileNotFoundException>(() => ArchiveFileList.Read(list));
    }

    [Fact]
    public void MissingFileListThrows()
    {
        Assert.Throws<FileNotFoundException>(
            () => ArchiveFileList.Read(Path.Combine(_dir, "nope.txt")));
    }
}
