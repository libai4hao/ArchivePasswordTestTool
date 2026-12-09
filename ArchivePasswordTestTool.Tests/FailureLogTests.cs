namespace ArchivePasswordTestTool.Tests;

/// <summary>S4 失败清单：kind 分类、JSONL 追加、-NoFailureLog 关闭、找到且解压正常不记录。</summary>
public sealed class FailureLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttFail{Guid.NewGuid():N}");
    private readonly string _archive;
    private readonly string _log;

    public FailureLogTests()
    {
        Directory.CreateDirectory(_dir);
        _archive = Path.Combine(_dir, "a.7z");
        File.WriteAllText(_archive, "x");
        _log = Path.Combine(_dir, "failures.jsonl");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private TestOutcome Outcome(string? password, StageStatus status, ExtractOutcome? extract = null, string? error = null) =>
        new(_archive, true, true, password, 5, TimeSpan.FromSeconds(1.5), string.Empty, error,
            extract, "keyboard", null, status);

    private Options LogOptions() => new() { FailureLogPath = _log };

    [Fact]
    public void NotFoundAppendsRecord()
    {
        FailureLog.Append(Outcome(null, StageStatus.Exhausted), LogOptions());
        string text = File.ReadAllText(_log);
        Assert.Contains("\"Kind\":\"not-found\"", text);
        Assert.Contains("\"Stage\":\"keyboard\"", text);
        Assert.Contains("\"Attempts\":5", text);
    }

    [Fact]
    public void TimeoutKind()
    {
        FailureLog.Append(Outcome(null, StageStatus.Timeout), LogOptions());
        Assert.Contains("\"Kind\":\"timeout\"", File.ReadAllText(_log));
    }

    [Fact]
    public void PasswordMismatchKind()
    {
        FailureLog.Append(Outcome("actual", StageStatus.PasswordMismatch), LogOptions());
        Assert.Contains("\"Kind\":\"password-mismatch\"", File.ReadAllText(_log));
    }

    [Fact]
    public void ExtractFailedKind()
    {
        var extract = new ExtractOutcome("dest", 1, 10, [], "boom");
        FailureLog.Append(Outcome("actual", StageStatus.Found, extract), LogOptions());
        Assert.Contains("\"Kind\":\"extract-failed\"", File.ReadAllText(_log));
    }

    [Fact]
    public void ArchiveErrorKind()
    {
        FailureLog.Append(Outcome(null, StageStatus.Error, error: "bad"), LogOptions());
        Assert.Contains("\"Kind\":\"archive-error\"", File.ReadAllText(_log));
    }

    [Fact]
    public void FoundWithSuccessfulExtractIsNotLogged()
    {
        var extract = new ExtractOutcome("dest", 1, 10, [], null);
        FailureLog.Append(Outcome("actual", StageStatus.Found, extract), LogOptions());
        Assert.False(File.Exists(_log));
    }

    [Fact]
    public void NoFailureLogSkipsWriting()
    {
        FailureLog.Append(Outcome(null, StageStatus.Exhausted), new Options { NoFailureLog = true, FailureLogPath = _log });
        Assert.False(File.Exists(_log));
    }

    [Fact]
    public void AppendsMultipleLines()
    {
        FailureLog.Append(Outcome(null, StageStatus.Exhausted), LogOptions());
        FailureLog.Append(Outcome(null, StageStatus.Timeout), LogOptions());
        Assert.Equal(2, File.ReadAllLines(_log).Length);
    }
}