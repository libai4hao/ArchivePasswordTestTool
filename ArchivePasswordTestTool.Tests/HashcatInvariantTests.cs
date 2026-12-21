using System.Globalization;
using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Properties;
using ArchivePasswordTestTool.Tests.Infrastructure;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 2.12 hashcat 后端的守护不变量（F1/F2/F4/F5/F7 的源码与纯逻辑断言）。
/// </summary>
public sealed class HashcatInvariantTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"ApttHashcatInv{Guid.NewGuid():N}");

    public HashcatInvariantTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string Archive()
    {
        string path = Path.Combine(_dir, "a.7z");
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private string Dict()
    {
        string path = Path.Combine(_dir, "d.txt");
        File.WriteAllText(path, "password\n");
        return path;
    }

    [Fact]
    public void F1_NoHashcatFlagDisablesAndNoDownload()
    {
        Options options = Options.Parse(["-NoHashcat", "-D", Dict(), "-F", Archive()]);
        Assert.True(options.HashcatDisabled);
        Assert.False(options.UseHashcat);

        string cache = Path.Combine(_dir, "cache-should-not-exist");
        HashcatExport export = HashcatExport.Success(HashcatMode.SevenZip, "$7z$...");
        HashcatSessionResult result = HashcatBackend.RunDictionary(
            "missing.dll", export, Path.Combine(_dir, "dict.txt"), _ => true,
            allowDownload: false, appDirectory: _dir, cacheRoot: cache);

        Assert.Equal(HashcatAttempt.Unavailable, result.Attempt);
        Assert.False(Directory.Exists(cache), "无下载许可时不得创建缓存目录");
    }

    [Fact]
    public void F2_UseHashcatHasPriorityOverEnvButNotOverNoGpuOrNoHashcat()
    {
        string archive = Archive();

        Options use = Options.Parse(["-UseHashcat", "-D", Dict(), "-F", archive]);
        Assert.True(use.UseHashcat);
        Assert.False(use.HashcatDisabled);

        Options noGpu = Options.Parse(["-UseHashcat", "-NoGpu", "-D", Dict(), "-F", archive]);
        Assert.True(noGpu.HashcatDisabled);
        Assert.False(noGpu.UseHashcat);

        Options noHashcat = Options.Parse(["-UseHashcat", "-NoHashcat", "-D", Dict(), "-F", archive]);
        Assert.True(noHashcat.HashcatDisabled);
    }

    [Fact]
    public void F3_ExitCode4IsFailedAndRuntimeFlagIsGone()
    {
        string runner = ReadSource("Hashcat", "Run", "HashcatRunner.cs");
        Assert.Contains("4 => Failed(", runner, StringComparison.Ordinal);
        Assert.DoesNotContain("--runtime", runner, StringComparison.Ordinal);
        Assert.Contains("--status-json", runner, StringComparison.Ordinal);
    }

    [Fact]
    public void F4_StageTimeoutUsesCancellationRatherThanRuntimeFlag()
    {
        string source = ReadSource("Services", "CandidateExecutionService.cs");
        Assert.Contains("cts.CancelAfter(tl)", source, StringComparison.Ordinal);
        Assert.Contains("HashcatAttempt.TimedOut", source, StringComparison.Ordinal);
        Assert.Contains("HashcatAttempt.Failed or HashcatAttempt.Unavailable", source, StringComparison.Ordinal);
    }

    [Fact]
    public void F5_BackendLocatesBeforeAnyDownload()
    {
        string backend = ReadSource("Hashcat", "Run", "HashcatBackend.cs");
        int locate = backend.IndexOf("= HashcatInstallLocator.Locate(", StringComparison.Ordinal);
        int install = backend.IndexOf("install = HashcatInstaller.EnsureInstalled(", StringComparison.Ordinal);
        Assert.True(locate > 0 && install > locate, "必须先定位，只有没找到且调用方允许时才下载");
        Assert.Contains("if (!allowDownload)", backend, StringComparison.Ordinal);
    }

    [Fact]
    public void F6_TooOldVersionIsVisibleAndRejected()
    {
        Assert.False(HashcatInstallLocator.IsAtLeastMinimum("8.0.0"));
        string locator = ReadSource("Hashcat", "Install", "HashcatInstallLocator.cs");
        Assert.Contains("HashcatLocateStatus.TooOld", locator, StringComparison.Ordinal);
        Assert.Contains("HashcatTooOld", locator, StringComparison.Ordinal);
    }

    [Fact]
    public void F7_UseHashcatSkipsFastFilterSoGpuGoesFirst()
    {
        // 路由规则（何时跳过快筛）在纯策略 ExecutionRouter，执行服务只按路由调用
        string router = ReadSource("Core", "ExecutionRouter.cs");
        Assert.Contains("bool skipFastFilter = explicitGpu && gpuCandidate && wordlistStage;", router, StringComparison.Ordinal);
        Assert.Contains("hasProbe && fastFilterEligible && !skipFastFilter", router, StringComparison.Ordinal);

        string service = ReadSource("Services", "CandidateExecutionService.cs");
        Assert.Contains("ExecutionRouter.ShouldRunFastFilter(fastProbe is not null, stage.FastFilterEligible, routing.SkipFastFilter)", service, StringComparison.Ordinal);

        // 下载授权交互已移出执行器：仍在同一流程里按规则询问（交互终端 + 显式/同意）
        string consent = ReadSource("Services", "Execution", "GpuDownloadConsentFlow.cs");
        Assert.Contains("DecideGpuDownload", consent, StringComparison.Ordinal);
        Assert.Contains("IsInteractiveTerminal()", consent, StringComparison.Ordinal);
    }

    [Fact]
    public void F8_MultipleDictionariesNeverUseGpuEvenWithUseHashcat()
    {
        // 多字典合并在内存里，hashcat 一次只能吃一个文件：字典型阶段必须限定单来源
        Assert.False(ExecutionRouter.IsGpuStageEligible(
            wordlistStage: true, maskStage: false, singleDictionarySource: false, explicitGpu: true, thresholdMet: true));
        Assert.True(ExecutionRouter.IsGpuStageEligible(
            wordlistStage: true, maskStage: false, singleDictionarySource: true, explicitGpu: true, thresholdMet: false));
        Assert.True(ExecutionRouter.IsGpuStageEligible(
            wordlistStage: false, maskStage: true, singleDictionarySource: false, explicitGpu: true, thresholdMet: false));
        Assert.False(ExecutionRouter.IsGpuStageEligible(
            wordlistStage: true, maskStage: false, singleDictionarySource: true, explicitGpu: false, thresholdMet: false));

        string source = ReadSource("Core", "ExecutionRouter.cs");
        Assert.Contains("IsGpuStageEligible(wordlistStage, maskStage, singleSourceDictionary, explicitGpu, gpuThresholdMet)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ChineseLocaleVariantsFallBackToZhCn()
    {
        string? zhCn = EmbeddedResourceManager.GetString("HashcatNotInstalled", CultureInfo.GetCultureInfo("zh-CN"));
        Assert.False(string.IsNullOrEmpty(zhCn));
        Assert.Equal(zhCn, EmbeddedResourceManager.GetString("HashcatNotInstalled", CultureInfo.GetCultureInfo("zh-MO")));
        Assert.Equal(zhCn, EmbeddedResourceManager.GetString("HashcatNotInstalled", CultureInfo.GetCultureInfo("zh-Hans-HK")));
    }
    private static string ReadSource(params string[] segments)
    {
        return File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "ArchivePasswordTestTool", Path.Combine(segments)));
    }
}