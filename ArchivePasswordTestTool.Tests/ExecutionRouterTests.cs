using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 执行路由纯策略的单测（M7：从 CandidateExecutionService / Planner 抽出的决策）。
/// 不建归档、不起进程、不读环境变量，穷举 GPU 资格、快筛跳过、回退后端、下载提议与状态归一。
/// </summary>
public sealed class ExecutionRouterTests
{
    [Theory]
    [InlineData(true, false, true, true, false, true)]   // 单来源字典 + 显式 GPU：阈值不足也允许
    [InlineData(true, false, true, false, true, true)]   // 单来源字典 + 达阈值：默认允许
    [InlineData(true, false, true, false, false, false)] // 单来源字典 + 未达阈值：不启用
    [InlineData(true, false, false, true, true, false)]  // 多字典合并：显式 GPU 也不允许
    [InlineData(false, true, false, true, false, true)]  // 掩码 + 显式 GPU
    [InlineData(false, true, false, false, true, true)]  // 掩码 + 达阈值
    [InlineData(false, true, false, false, false, false)]// 掩码 + 未达阈值
    [InlineData(false, false, true, true, true, false)]  // 其它阶段（如规则/日期）永远不走 GPU
    public void IsGpuStageEligibleMatchesPolicy(
        bool wordlistStage, bool maskStage, bool singleDictionarySource,
        bool explicitGpu, bool thresholdMet, bool expected)
    {
        Assert.Equal(expected, ExecutionRouter.IsGpuStageEligible(
            wordlistStage, maskStage, singleDictionarySource, explicitGpu, thresholdMet));
    }

    [Fact]
    public void DecideStageOnlySkipsFastFilterForEligibleExplicitWordlist()
    {
        // 显式 -UseHashcat 的原样字典阶段：GPU 先于快筛
        StageRouting explicitWordlist = ExecutionRouter.DecideStage(
            useHashcat: true, hashcatDisabled: false, gpuBudgetOk: true,
            wordlistStage: true, maskStage: false, singleSourceDictionary: true, gpuThresholdMet: false);
        Assert.Equal(new StageRouting(ExplicitGpu: true, GpuCandidate: true, SkipFastFilter: true), explicitWordlist);

        // 未显式：达到阈值也先快筛
        StageRouting thresholdWordlist = ExecutionRouter.DecideStage(
            useHashcat: false, hashcatDisabled: false, gpuBudgetOk: true,
            wordlistStage: true, maskStage: false, singleSourceDictionary: true, gpuThresholdMet: true);
        Assert.Equal(new StageRouting(ExplicitGpu: false, GpuCandidate: true, SkipFastFilter: false), thresholdWordlist);

        // 掩码阶段不是 FastFilterEligible，不跳快筛
        StageRouting explicitMask = ExecutionRouter.DecideStage(
            useHashcat: true, hashcatDisabled: false, gpuBudgetOk: true,
            wordlistStage: false, maskStage: true, singleSourceDictionary: false, gpuThresholdMet: false);
        Assert.Equal(new StageRouting(ExplicitGpu: true, GpuCandidate: true, SkipFastFilter: false), explicitMask);

        // 多字典合并：显式也不走 GPU，快筛照常
        StageRouting multiDictionary = ExecutionRouter.DecideStage(
            useHashcat: true, hashcatDisabled: false, gpuBudgetOk: true,
            wordlistStage: true, maskStage: false, singleSourceDictionary: false, gpuThresholdMet: true);
        Assert.Equal(new StageRouting(ExplicitGpu: true, GpuCandidate: false, SkipFastFilter: false), multiDictionary);
    }

    [Fact]
    public void DecideStageRespectsDisabledAndBudget()
    {
        // -NoGpu/-NoHashcat：即使 useHashcat 为真也一律不启用
        StageRouting disabled = ExecutionRouter.DecideStage(
            useHashcat: true, hashcatDisabled: true, gpuBudgetOk: true,
            wordlistStage: true, maskStage: false, singleSourceDictionary: true, gpuThresholdMet: true);
        Assert.Equal(new StageRouting(ExplicitGpu: false, GpuCandidate: false, SkipFastFilter: false), disabled);

        // 剩余预算不足 30 秒：不启用 GPU
        StageRouting noBudget = ExecutionRouter.DecideStage(
            useHashcat: true, hashcatDisabled: false, gpuBudgetOk: false,
            wordlistStage: true, maskStage: false, singleSourceDictionary: true, gpuThresholdMet: true);
        Assert.Equal(new StageRouting(ExplicitGpu: true, GpuCandidate: false, SkipFastFilter: false), noBudget);

        // 未显式且未达阈值：不启用
        StageRouting belowThreshold = ExecutionRouter.DecideStage(
            useHashcat: false, hashcatDisabled: false, gpuBudgetOk: true,
            wordlistStage: true, maskStage: false, singleSourceDictionary: true, gpuThresholdMet: false);
        Assert.Equal(new StageRouting(ExplicitGpu: false, GpuCandidate: false, SkipFastFilter: false), belowThreshold);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]   // 被 GPU 路由跳过
    [InlineData(false, true, false, false)] // 没有探针
    [InlineData(true, false, false, false)] // 阶段不可快筛
    public void ShouldRunFastFilterHonoursProbeEligibilityAndSkip(
        bool hasProbe, bool fastFilterEligible, bool skipFastFilter, bool expected)
    {
        Assert.Equal(expected, ExecutionRouter.ShouldRunFastFilter(hasProbe, fastFilterEligible, skipFastFilter));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ResolveCpuBackendChoosesMultiProcessWhenEligible(bool multiProcessEligible, bool expectMultiProcess)
    {
        Assert.Equal(expectMultiProcess, ExecutionRouter.ResolveCpuBackend(multiProcessEligible) == CpuBackend.WorkerProcesses);
    }

    [Theory]
    [InlineData(false, true, false, false, true, true)]   // 未安装 + 交互终端 + 未问过：问一次
    [InlineData(true, true, false, false, true, false)]   // 显式 -UseHashcat：不弹提议（直接允许）
    [InlineData(false, false, false, false, true, false)] // 已安装/非 NotInstalled：不问
    [InlineData(false, true, true, false, true, false)]   // 本进程已问过
    [InlineData(false, true, false, true, true, false)]   // 已回答过（同意或拒绝）
    [InlineData(false, true, false, false, false, false)] // 非交互终端 / CI：绝不弹
    public void ShouldOfferGpuDownloadOnlyOnInteractiveTerminalOnce(
        bool explicitGpu, bool notInstalled, bool alreadyAsked, bool consentAnswered,
        bool interactiveTerminal, bool expected)
    {
        Assert.Equal(expected, ExecutionRouter.ShouldOfferGpuDownload(
            explicitGpu, notInstalled, alreadyAsked, consentAnswered, interactiveTerminal));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void AllowGpuDownloadRequiresExplicitOrConsent(bool explicitGpu, bool consentApproved, bool expected)
    {
        Assert.Equal(expected, ExecutionRouter.AllowGpuDownload(explicitGpu, consentApproved));
    }

    [Theory]
    [InlineData(true, true, nameof(StageStatus.Found))]      // 命中优先于超时
    [InlineData(true, false, nameof(StageStatus.Found))]
    [InlineData(false, true, nameof(StageStatus.Timeout))]   // 仅到点记 Timeout
    [InlineData(false, false, nameof(StageStatus.Exhausted))]// GPU 失败回退 CPU 后未命中：Exhausted
    public void ResolveStageStatusFoundWinsThenTimeoutElseExhausted(bool found, bool timedOut, string expected)
    {
        Assert.Equal(expected, ExecutionRouter.ResolveStageStatus(found, timedOut).ToString());
    }
}