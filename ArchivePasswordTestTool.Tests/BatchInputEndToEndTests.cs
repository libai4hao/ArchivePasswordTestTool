using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 输入治理的端到端行为：-D 目录、-Ext / -Exclude 目录过滤、-FileList 清单与 -Log 运行日志。
/// 这些开关的价值在于「批量任务里少跑/漏跑」，因此断言点放在「哪些包被跑到了」上。
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class BatchInputEndToEndTests(TestDataFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttBatch{Guid.NewGuid():N}");

    private string Workspace
    {
        get
        {
            Directory.CreateDirectory(_dir);
            return _dir;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private (int ExitCode, string Output) RunTool(string arguments) =>
        TestProcessRunner.RunTool(arguments, output);

    private string Copy(string archiveName)
    {
        string destination = Path.Combine(Workspace, archiveName);
        File.Copy(fx.Archive(archiveName), destination, overwrite: true);
        return destination;
    }

    [Fact]
    public void DictionaryDirectoryIsExpanded()
    {
        string dictDir = Path.Combine(Workspace, "dicts");
        Directory.CreateDirectory(dictDir);
        File.Copy(fx.Dict("DictOK.txt"), Path.Combine(dictDir, "DictOK.txt"));

        var (exitCode, text) = RunTool($"-D \"{dictDir}\" -F \"{fx.Archive("Secret.7z")}\" -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
    }

    [Fact]
    public void ExtFilterProcessesOnlyRequestedFormat()
    {
        Copy("Secret.7z");
        Copy("SecretZip.zip");

        var (exitCode, text) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{Workspace}\" -Ext zip -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.Contains("SecretZip.zip", text);
        Assert.DoesNotContain("Secret.7z", text);
    }

    [Fact]
    public void ExcludeSkipsMatchingArchives()
    {
        Copy("Secret.7z");
        Copy("SecretZip.zip");

        var (exitCode, text) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{Workspace}\" -Exclude SecretZip -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.Contains("Secret.7z", text);
        Assert.DoesNotContain("SecretZip.zip", text);
    }

    [Fact]
    public void FileListRunsEveryEntry()
    {
        string first = Copy("Secret.7z");
        string second = Copy("SecretZip.zip");
        string list = Path.Combine(Workspace, "list.txt");
        File.WriteAllLines(list, [first, second]);

        var (exitCode, text) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -FileList \"{list}\" -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        Assert.Contains("Secret.7z", text);
        Assert.Contains("SecretZip.zip", text);
    }

    [Fact]
    public void RunLogRecordsFoundPassword()
    {
        string log = Path.Combine(Workspace, "run.log");

        var (exitCode, _) = RunTool(
            $"-D \"{fx.Dict("DictOK.txt")}\" -F \"{fx.Archive("Secret.7z")}\" -Log \"{log}\" -NoQuery -NoExtract");

        Assert.Equal(0, exitCode);
        string text = File.ReadAllText(log);
        Assert.Contains("found", text);
        Assert.Contains(TestDataFixture.CorrectPassword, text);
        Assert.Contains("# done", text);
    }
}
