using ArchivePasswordTestTool.Hashcat;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 执行统计口径：<see cref="StageOutcome.Attempts"/> / 账本 / RunLog 统一为「物理尝试次数」。
/// GPU 已执行一部分后失败回退 CPU 时，尝试数必须保留 GPU 的部分再叠加 CPU 重跑的计数；
/// 超时（调用方取消）不回退 CPU，也不得被二次计数。
/// </summary>
public sealed class ExecutionAttemptsTests
{
    private static HashcatSessionResult Gpu(
        HashcatAttempt attempt, long tested, string? password = null, string? error = null) => new()
    {
        Attempt = attempt,
        Tested = tested,
        Password = password,
        Error = error,
        PasswordCount = 100,
    };

    [Fact]
    public void GpuPartialFailureThenCpuFallbackAddsBothAttemptCounts()
    {
        int fallbackCalls = 0;

        BackendRun run = CandidateExecutionService.ResolveGpuRun(
            Gpu(HashcatAttempt.Failed, 50, error: "device lost"),
            () =>
            {
                fallbackCalls++;
                return new BackendRun("Correct123!", 80, false, "multiprocess", new MultiProcessStats(1, 2, 3));
            });

        Assert.Equal(1, fallbackCalls);
        Assert.Equal("Correct123!", run.Found);
        Assert.Equal(130, run.Tested);
        Assert.False(run.TimedOut);
        Assert.Equal("multiprocess", run.Engine);
        Assert.Equal(new MultiProcessStats(1, 2, 3), run.Stats);
    }

    [Fact]
    public void GpuUnavailableFallsBackAndKeepsCpuAttempts()
    {
        BackendRun run = CandidateExecutionService.ResolveGpuRun(
            Gpu(HashcatAttempt.Unavailable, 0, error: "not installed"),
            () => new BackendRun(null, 80, false, "threads"));

        Assert.Null(run.Found);
        Assert.Equal(80, run.Tested);
        Assert.False(run.TimedOut);
        Assert.Equal("threads", run.Engine);
    }

    [Fact]
    public void GpuTimedOutDoesNotFallBackAndKeepsGpuTested()
    {
        BackendRun run = CandidateExecutionService.ResolveGpuRun(
            Gpu(HashcatAttempt.TimedOut, 50, error: "stage timeout"),
            () => throw new InvalidOperationException("阶段超时不应回退 CPU"));

        Assert.Null(run.Found);
        Assert.Equal(50, run.Tested);
        Assert.True(run.TimedOut);
        Assert.Equal("gpu", run.Engine);
    }

    [Theory]
    [InlineData(true, 40, "Correct123!")]
    [InlineData(false, 40, null)]
    public void GpuTerminalResultDoesNotFallBack(bool cracked, long tested, string? password)
    {
        HashcatAttempt attempt = cracked ? HashcatAttempt.Cracked : HashcatAttempt.Exhausted;
        BackendRun run = CandidateExecutionService.ResolveGpuRun(
            Gpu(attempt, tested, password),
            () => throw new InvalidOperationException("正常结束不应回退 CPU"));

        Assert.Equal(password, run.Found);
        Assert.Equal(tested, run.Tested);
        Assert.False(run.TimedOut);
        Assert.Equal("gpu", run.Engine);
    }
}