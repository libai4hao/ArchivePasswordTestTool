namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 退出码两种模式的口径（默认历史语义 / -StrictExitCodes 细分）。
/// <para>
/// 默认模式被 E2E 与大量脚本依赖：0 = 正常跑完（含未找到），1 = 错误或期望不符。
/// 严格模式是给「只想看一个数」的调用方的便捷通道，不能反过来改变默认行为。
/// </para>
/// </summary>
public sealed class ExitCodesTests
{
    private static TestOutcome Outcome(
        string? password,
        bool encrypted = true,
        string? error = null,
        StageStatus status = StageStatus.Exhausted) =>
        new("C:\\archives\\a.7z", true, encrypted, password, 10, TimeSpan.FromSeconds(1), string.Empty,
            error, Status: status);

    // ---- 默认模式（历史语义，逐条锁定）----

    [Fact]
    public void DefaultNotFoundIsZero() =>
        Assert.Equal(0, ExitCodes.Compute([Outcome(null)], strict: false));

    [Fact]
    public void DefaultFoundIsZero() =>
        Assert.Equal(0, ExitCodes.Compute([Outcome("pw")], strict: false));

    [Fact]
    public void DefaultSkippedIsZero() =>
        Assert.Equal(0, ExitCodes.Compute([Outcome(null, encrypted: false)], strict: false));

    [Fact]
    public void DefaultErrorIsOne() =>
        Assert.Equal(1, ExitCodes.Compute([Outcome(null, error: "boom")], strict: false));

    [Fact]
    public void DefaultMismatchIsOne() =>
        Assert.Equal(1, ExitCodes.Compute([Outcome("wrong", status: StageStatus.PasswordMismatch)], strict: false));

    // ---- 严格模式 ----

    [Fact]
    public void StrictAllFoundIsZero() =>
        Assert.Equal(0, ExitCodes.Compute([Outcome("a"), Outcome("b")], strict: true));

    [Fact]
    public void StrictPartialIsOne() =>
        Assert.Equal(1, ExitCodes.Compute([Outcome("a"), Outcome(null)], strict: true));

    [Fact]
    public void StrictNoneIsTwo() =>
        Assert.Equal(2, ExitCodes.Compute([Outcome(null), Outcome(null)], strict: true));

    [Fact]
    public void StrictAllSkippedIsTwo() =>
        Assert.Equal(2, ExitCodes.Compute([Outcome(null, encrypted: false)], strict: true));

    [Fact]
    public void StrictEmptyBatchIsTwo() =>
        Assert.Equal(2, ExitCodes.Compute([], strict: true));

    [Fact]
    public void StrictErrorBeatsFound() =>
        Assert.Equal(3, ExitCodes.Compute([Outcome("a"), Outcome(null, error: "boom")], strict: true));

    [Fact]
    public void StrictMismatchIsThree() =>
        Assert.Equal(3, ExitCodes.Compute([Outcome("wrong", status: StageStatus.PasswordMismatch)], strict: true));

    /// <summary>未加密的包不计入可测目标：3 个里 1 个跳过、2 个命中仍是「全命中」</summary>
    [Fact]
    public void StrictSkippedDoesNotCountAsMiss() =>
        Assert.Equal(0, ExitCodes.Compute([Outcome("a"), Outcome("b"), Outcome(null, encrypted: false)], strict: true));
}
