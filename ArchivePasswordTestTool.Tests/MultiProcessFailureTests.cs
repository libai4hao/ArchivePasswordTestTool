namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 多进程「漏测不得报成功」的两个判定。
/// <para>
/// 回归背景：worker 中途崩溃且 stderr 为空时，旧实现既不报错也不保证重测；
/// 其余进程若已收工，那批密码一次都没测过，最终却输出「未找到密码」、退出码 0。
/// 用户据此会放弃本来正确的字典，属于静默的错误结论。
/// </para>
/// </summary>
public sealed class MultiProcessFailureTests
{
    [Theory]
    [InlineData(false, true)]    // 正常运行中 worker 无回复退出 = 异常
    [InlineData(true, false)]    // 已找到密码/已报错引发的取消 = 正常收尾
    public void WorkerExitWithoutReplyIsUnexpectedOnlyWhenNotCancelling(bool cancellationRequested, bool expected)
    {
        Assert.Equal(expected, MultiProcess.IsUnexpectedWorkerExit(cancellationRequested));
    }

    [Theory]
    [InlineData(false, 1, true)]      // 还有人没测过 → 必须报错
    [InlineData(false, 64, true)]
    [InlineData(false, 0, false)]     // 重投队列已清空 → 可以正常收尾
    [InlineData(true, 64, false)]     // 取消中（已找到密码）：剩余密码无关紧要
    [InlineData(true, 0, false)]
    public void LeftoverRetriesAbortOnlyWhenNotCancelling(bool cancellationRequested, int remaining, bool expected)
    {
        Assert.Equal(expected, MultiProcess.HasUnconsumedRetries(cancellationRequested, remaining));
    }

    [Fact]
    public void StatsCounterAggregatesFailuresAndRequeues()
    {
        var counter = new MultiProcessStatsCounter();
        Assert.Equal(MultiProcessStats.Empty, counter.Snapshot());

        counter.RecordFailure();
        counter.RecordRequeue(64);
        counter.RecordFailure();
        counter.RecordRequeue(9);

        Assert.Equal(new MultiProcessStats(2, 2, 73), counter.Snapshot());
    }
}
