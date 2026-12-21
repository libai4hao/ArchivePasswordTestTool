namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 并发与 GPU 资源上限策略（M12）：纯函数口径锁定，不依赖真实核心数或进程级环境变量。
/// 端到端的环境变量动态生效语义仍由 <see cref="InvariantTests"/> 的 M2/M5/M6/P3 守护。
/// </summary>
public sealed class ResourceLimitsTests
{
    [Theory]
    [InlineData(16, 8, 8)]    // 上限小于默认 → 收紧
    [InlineData(4, 8, 4)]     // 上限大于默认 → 不放大
    [InlineData(16, 0, 16)]   // 非正数上限视为未设置
    [InlineData(16, -4, 16)]
    [InlineData(16, null, 16)]
    public void ApplyCapOnlyTightens(int baseline, int? cap, int expected)
    {
        Assert.Equal(expected, ResourceLimits.ApplyCap(baseline, cap));
    }

    [Theory]
    [InlineData(16, 3, 8, 3)]     // 显式 worker 优先
    [InlineData(16, 8, 2, 2)]     // 显式 worker 也受总并发上限截断
    [InlineData(16, null, 8, 8)]  // 未显式指定 → 逻辑核受上限
    [InlineData(16, null, 32, 16)] // 上限大于默认 → 不放大
    [InlineData(16, null, null, 16)]
    [InlineData(1, 1, null, 1)]
    public void ResolveWorkerCountPrefersExplicitThenLogicalAndAppliesCap(
        int logicalCores, int? explicitWorkers, int? cap, int expected)
    {
        Assert.Equal(expected, ResourceLimits.ResolveWorkerCount(logicalCores, explicitWorkers, cap));
    }

    [Theory]
    [InlineData(25_000, null, 25_000)]
    [InlineData(25_000, 0, 0)]
    [InlineData(500_000, 100, 100)]
    public void ResolveGpuMinPasswordsHonoursOverrideIncludingZero(int formatDefault, int? overrideValue, int expected)
    {
        Assert.Equal(expected, ResourceLimits.ResolveGpuMinPasswords(formatDefault, overrideValue));
    }

    [Theory]
    [InlineData(null, true)]    // 无时间上限 → 允许
    [InlineData(30.0, true)]    // 恰好等于阈值 → 允许
    [InlineData(120.0, true)]
    [InlineData(29.999, false)] // 低于阈值 → 不启用 GPU
    [InlineData(0.0, false)]
    public void GpuBudgetRequiresThirtySeconds(double? remainingSeconds, bool expected)
    {
        Assert.Equal(expected, ResourceLimits.GpuBudgetAllows(remainingSeconds));
    }

    [Fact]
    public void ContractConstantsMatchExternalDocumentation()
    {
        Assert.Equal(AppEnvironment.ParallelismVariable, ResourceLimits.EnvVar);
        Assert.Equal("APTT_PARALLELISM", ResourceLimits.EnvVar);
        Assert.Equal(30, ResourceLimits.GpuMinRemainingSeconds);
    }
}