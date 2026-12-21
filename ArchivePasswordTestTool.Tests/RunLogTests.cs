using System.Text;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// -Log 运行日志：TSV、只追加、无 BOM。日志是事后排查用的流水，
/// 因此「不覆盖历史」与「一条记录一行」是它唯一的硬约束。
/// </summary>
public sealed class RunLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttLog{Guid.NewGuid():N}");

    public RunLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string LogPath => Path.Combine(_dir, "run.log");

    private static TestOutcome Outcome(
        string name = "Secret.7z", string? password = "pw", string? error = null,
        StageStatus status = StageStatus.Exhausted, string stage = "wordlist", bool encrypted = true,
        IReadOnlyList<StageOutcome>? stages = null)
        => new(Path.Combine("C:\\archives", name), true, encrypted, password, 42, TimeSpan.FromSeconds(1.5),
            "hash", error, null, stage, stages, status);

    [Fact]
    public void HeaderCarriesVersionAndSwitches()
    {
        var writer = new RunLogWriter(LogPath);
        writer.WriteHeader(new Options { StrictExitCodes = true, Effort = Effort.Quick }, archiveCount: 3);

        string line = File.ReadAllLines(LogPath)[0];
        Assert.StartsWith("# ArchivePasswordTestTool", line);
        Assert.Contains(Program.VersionText, line);
        Assert.Contains("archives=3", line);
        Assert.Contains("strictExitCodes=True", line);
        Assert.Contains("effort=quick", line);
    }

    [Fact]
    public void AddWritesTabSeparatedRecord()
    {
        var writer = new RunLogWriter(LogPath);
        writer.Add(Outcome());

        string[] fields = File.ReadAllLines(LogPath)[0].Split('\t');
        Assert.Equal(8, fields.Length);
        Assert.Equal("found", fields[1]);
        Assert.Equal("Secret.7z", fields[2]);
        Assert.Equal("42", fields[3]);
        Assert.Equal("1.500", fields[4]);
        Assert.Equal("wordlist", fields[5]);
        Assert.Equal("pw", fields[6]);
    }

    [Fact]
    public void TabsAndNewlinesInPasswordDoNotBreakTheRecord()
    {
        var writer = new RunLogWriter(LogPath);
        writer.Add(Outcome(password: "a\tb\nc"));

        string line = File.ReadAllLines(LogPath)[0];
        Assert.Equal(8, line.Split('\t').Length);
        Assert.Contains("a b c", line);
    }

    [Fact]
    public void SummaryCountsEveryStatus()
    {
        var writer = new RunLogWriter(LogPath);
        writer.WriteSummary(
        [
            Outcome(),
            Outcome(name: "b.7z", password: null),
            Outcome(name: "c.zip", password: null, status: StageStatus.Skipped, encrypted: false),
            Outcome(name: "d.7z", error: "boom"),
        ]);

        string line = File.ReadAllLines(LogPath)[0];
        Assert.Contains("found=1", line);
        Assert.Contains("notFound=1", line);
        Assert.Contains("skipped=1", line);
        Assert.Contains("error=1", line);
    }

    [Fact]
    public void SecondWriterAppendsInsteadOfOverwriting()
    {
        new RunLogWriter(LogPath).Add(Outcome());
        new RunLogWriter(LogPath).Add(Outcome(name: "b.7z"));

        Assert.Equal(2, File.ReadAllLines(LogPath).Length);
    }

    [Fact]
    public void FileIsUtf8WithoutBom()
    {
        var writer = new RunLogWriter(LogPath);
        writer.Add(Outcome(name: "中文.7z", password: "密码"));

        byte[] bytes = File.ReadAllBytes(LogPath);
        Assert.NotEqual(0xEF, bytes[0]);

        string text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("中文.7z", text);
        Assert.Contains("密码", text);
    }

    [Fact]
    public void ParentDirectoryIsCreated()
    {
        string nested = Path.Combine(_dir, "nested", "deep", "run.log");
        new RunLogWriter(nested).Add(Outcome());

        Assert.True(File.Exists(nested));
    }

    [Fact]
    public void HeaderCarriesRunIdAndLegacyHeaderStaysCompatible()
    {
        var writer = new RunLogWriter(LogPath, runId: "run-1234");
        writer.WriteHeader(new Options(), archiveCount: 1);
        Assert.Contains("runId=run-1234", File.ReadAllLines(LogPath)[0]);

        string legacyPath = Path.Combine(_dir, "legacy.log");
        new RunLogWriter(legacyPath).WriteHeader(new Options(), archiveCount: 1);
        Assert.DoesNotContain("runId=", File.ReadAllLines(legacyPath)[0]);
    }

    [Fact]
    public void WorkerCountersAppendOptionalColumnsOnlyWhenNonZero()
    {
        var writer = new RunLogWriter(LogPath);
        writer.Add(Outcome());
        Assert.Equal(8, File.ReadAllLines(LogPath)[0].Split('\t').Length);

        writer.Add(Outcome(stages:
        [
            new StageOutcome("wordlist", StageStatus.Exhausted, 10, TimeSpan.FromSeconds(1), null, "multiprocess",
                WorkerFailures: 2, RequeuedBatches: 1, RequeuedPasswords: 64),
            new StageOutcome("mask-6", StageStatus.Exhausted, 20, TimeSpan.FromSeconds(1), null, "multiprocess",
                WorkerFailures: 1, RequeuedBatches: 2, RequeuedPasswords: 9),
        ]));
        string[] fields = File.ReadAllLines(LogPath)[1].Split('\t');
        Assert.Equal(10, fields.Length);
        Assert.Equal("workerFailures=3", fields[8]);
        Assert.Equal("requeuedPasswords=73", fields[9]);
    }
}
