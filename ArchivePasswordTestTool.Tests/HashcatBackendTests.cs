using ArchivePasswordTestTool.Hashcat;

namespace ArchivePasswordTestTool.Tests;

public sealed class HashcatBackendTests
{
    private static HashcatInputs DictionaryInputs() => new()
    {
        Mode = HashcatMode.SevenZip,
        HashFilePath = @"C:\work\hash.txt",
        Attack = HashcatAttackKind.Dictionary,
        DictionaryPath = @"C:\work\dict.txt",
        PasswordCount = 10,
        EncodingFrom = "utf-8",
    };

    [Fact]
    public void DictionaryArgumentsUseAttack0AndDictionary()
    {
        IReadOnlyList<string> args = HashcatRunner.BuildArguments(DictionaryInputs(), "out.txt", "pot.txt");

        Assert.Equal("-m", args[0]);
        Assert.Equal("11600", args[1]);
        Assert.Equal("-a", args[2]);
        Assert.Equal("0", args[3]);
        Assert.Contains("--status-json", args);
        Assert.Equal(@"C:\work\hash.txt", args[^2]);
        Assert.Equal(@"C:\work\dict.txt", args[^1]);
        Assert.DoesNotContain("--runtime", args);
    }

    [Fact]
    public void MaskArgumentsUseAttack3AndCustomCharsets()
    {
        var inputs = new HashcatInputs
        {
            Mode = HashcatMode.WinZipAes,
            HashFilePath = @"C:\work\hash.txt",
            Attack = HashcatAttackKind.Mask,
            Mask = "?1?2?d?d",
            CustomCharsets = ["abc", "", "XYZ", ""],
            PasswordCount = 1000,
        };

        IReadOnlyList<string> args = HashcatRunner.BuildArguments(inputs, "out.txt", "pot.txt");

        Assert.Equal("13600", args[1]);
        Assert.Equal("3", args[3]);
        int one = args.ToList().IndexOf("-1");
        int three = args.ToList().IndexOf("-3");
        Assert.True(one > 0);
        Assert.Equal("abc", args[one + 1]);
        Assert.True(three > 0);
        Assert.Equal("XYZ", args[three + 1]);
        Assert.DoesNotContain("-2", args);
        Assert.DoesNotContain("-4", args);
        Assert.Equal("?1?2?d?d", args[^1]);
        Assert.DoesNotContain("--runtime", args);
    }

    [Fact]
    public void ExitCode4IsFailedNotTimedOut()
    {
        var run = new Hashcat.HashcatRunResult
        {
            Status = HashcatRunStatus.Failed,
            ExitCode = 4,
            Error = "out of memory",
        };

        HashcatSessionResult result = HashcatBackend.MapRunResult(run, canceledByCaller: false, _ => true, tested: 5, total: 100);

        Assert.Equal(HashcatAttempt.Failed, result.Attempt);
        Assert.NotEqual(HashcatAttempt.TimedOut, result.Attempt);
    }

    [Fact]
    public void AbortedWithCallerCancellationIsTimedOut()
    {
        var run = new Hashcat.HashcatRunResult { Status = HashcatRunStatus.Aborted, ExitCode = -1 };

        HashcatSessionResult result = HashcatBackend.MapRunResult(run, canceledByCaller: true, _ => true, tested: 5, total: 100);

        Assert.Equal(HashcatAttempt.TimedOut, result.Attempt);
    }

    [Fact]
    public void AbortedWithoutCallerCancellationIsFailed()
    {
        var run = new Hashcat.HashcatRunResult { Status = HashcatRunStatus.Aborted, ExitCode = 3 };

        HashcatSessionResult result = HashcatBackend.MapRunResult(run, canceledByCaller: false, _ => true, tested: 5, total: 100);

        Assert.Equal(HashcatAttempt.Failed, result.Attempt);
    }

    [Fact]
    public void CrackedRequiresConfirmSuccess()
    {
        var run = new Hashcat.HashcatRunResult { Status = HashcatRunStatus.Cracked, Password = "secret", ExitCode = 0 };

        HashcatSessionResult ok = HashcatBackend.MapRunResult(run, false, _ => true, 10, 100);
        Assert.Equal(HashcatAttempt.Cracked, ok.Attempt);
        Assert.Equal("secret", ok.Password);

        HashcatSessionResult rejected = HashcatBackend.MapRunResult(run, false, _ => false, 10, 100);
        Assert.Equal(HashcatAttempt.Failed, rejected.Attempt);
        Assert.Null(rejected.Password);
    }

    [Fact]
    public void ExhaustedIsTerminalNotFound()
    {
        var run = new Hashcat.HashcatRunResult { Status = HashcatRunStatus.Exhausted, ExitCode = 1 };

        HashcatSessionResult result = HashcatBackend.MapRunResult(run, false, _ => true, 0, 100);

        Assert.Equal(HashcatAttempt.Exhausted, result.Attempt);
    }

    [Fact]
    public void UnsupportedExportIsUnavailable()
    {
        HashcatExport export = HashcatExport.Unsupported(HashcatUnsupportedReason.MissingChecksum, "no crc");

        HashcatSessionResult result = HashcatBackend.RunDictionary(
            sevenZipDllPath: "missing.dll",
            export: export,
            dictionaryPath: "missing.txt",
            confirm: _ => true,
            allowDownload: false);

        Assert.Equal(HashcatAttempt.Unavailable, result.Attempt);
    }
}

public sealed class HashcatInstallLocatorTests
{
    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ApttLocate{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CreateFakeInstall(string root, string version, bool allModes = true)
    {
        string dir = Path.Combine(root, version);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "modules"));
        Directory.CreateDirectory(Path.Combine(dir, "OpenCL"));
        File.WriteAllBytes(Path.Combine(dir, "hashcat.exe"), [0]);
        foreach (HashcatMode mode in HashcatModeCatalog.Exportable)
        {
            if (allModes || mode != HashcatMode.Rar5)
            {
                string module = Path.Combine(dir, "modules", $"module_{mode.Number():D5}.dll");
                File.WriteAllBytes(module, [0]);
            }
        }
    }

    [Fact]
    public void FindsValidCachedInstall()
    {
        string root = NewDir();
        try
        {
            CreateFakeInstall(root, "8.1.0");
            HashcatLocateResult result = HashcatInstallLocator.Locate(cacheRoot: root, appDirectory: NewDir());

            Assert.True(result.Success, result.Error);
            Assert.Equal("8.1.0", result.Version);
            Assert.True(result.FromCache);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsTooOldCachedInstallWithVisibleReason()
    {
        string root = NewDir();
        try
        {
            CreateFakeInstall(root, "8.0.0");
            HashcatLocateResult result = HashcatInstallLocator.Locate(cacheRoot: root, appDirectory: NewDir());

            Assert.Equal(HashcatLocateStatus.TooOld, result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RejectsMissingModesWithVisibleReason()
    {
        string root = NewDir();
        try
        {
            CreateFakeInstall(root, "8.1.0", allModes: false);
            HashcatLocateResult result = HashcatInstallLocator.Locate(cacheRoot: root, appDirectory: NewDir());

            Assert.Equal(HashcatLocateStatus.MissingModes, result.Status);
            Assert.Contains(result.MissingModes!, mode => mode == HashcatMode.Rar5);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NoInstallReportsNotInstalled()
    {
        string cache = NewDir();
        string app = NewDir();
        try
        {
            HashcatLocateResult result = HashcatInstallLocator.Locate(cacheRoot: cache, appDirectory: app);

            Assert.Equal(HashcatLocateStatus.NotInstalled, result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
        }
        finally
        {
            Directory.Delete(cache, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    [Theory]
    [InlineData("8.1.0", true)]
    [InlineData("8.1.1", true)]
    [InlineData("9.0.0", true)]
    [InlineData("8.0.9", false)]
    [InlineData("7.1.2", false)]
    [InlineData("6.2.6", false)]
    public void VersionThresholdIs810(string version, bool expected)
    {
        Assert.Equal(expected, HashcatInstallLocator.IsAtLeastMinimum(version));
    }

    [Theory]
    [InlineData("hashcat v8.1.0", "8.1.0")]
    [InlineData("v6.2.6", "6.2.6")]
    [InlineData("no version", null)]
    public void ParsesVersion(string text, string? expected)
    {
        bool parsed = HashcatInstallLocator.TryParseVersion(text, out string? version);
        Assert.Equal(expected, version);
        Assert.Equal(expected is not null, parsed);
    }
}