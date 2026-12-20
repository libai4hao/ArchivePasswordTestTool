namespace ArchivePasswordTestTool.Core
{
    /// <summary>一次阶梯运行的最终状态；字段与原有编排结果一一对应。</summary>
    internal sealed record StageRunState(
        IReadOnlyList<StageOutcome> Outcomes,
        StageStatus LadderStatus,
        string? FoundPassword,
        string FoundStage,
        long TotalAttempts,
        string? Error,
        TimeSpan Elapsed);

    /// <summary>
    /// 阶段管线纯策略：续跑过滤、预算扣减与阶段状态迁移。
    /// <para>
    /// 不读时钟、不打印输出、不执行候选；时间与执行动作由调用方以委托传入，
    /// 因此状态组合可以在单元测试里直接穷举，不需要真实归档或外部进程。
    /// </para>
    /// </summary>
    internal static class StagePipeline
    {
        /// <summary>
        /// 只跳过「稳定 StageId + 本轮阶段输入指纹」都与上一轮 Exhausted 记录一致的阶段。
        /// 旧账本或缺失指纹的阶段一律保留；没有已完成记录时原样返回。
        /// </summary>
        public static (IReadOnlyList<LadderStage> Stages, IReadOnlyList<string> SkippedIds, IReadOnlyList<string> SkippedNames)
            FilterCompletedStages(IReadOnlyList<LadderStage> stages, IReadOnlyDictionary<string, string>? completedStages)
        {
            ArgumentNullException.ThrowIfNull(stages);

            if (completedStages is not { Count: > 0 })
            {
                return (stages, [], []);
            }

            var kept = new List<LadderStage>(stages.Count);
            var skippedIds = new List<string>();
            var skippedNames = new List<string>();
            foreach (LadderStage stage in stages)
            {
                if (!string.IsNullOrEmpty(stage.StageId)
                    && completedStages.TryGetValue(stage.StageId, out string? previousInput)
                    && string.Equals(previousInput, stage.InputFingerprint, StringComparison.Ordinal))
                {
                    skippedIds.Add(stage.StageId);
                    skippedNames.Add(stage.Name);
                }
                else
                {
                    kept.Add(stage);
                }
            }

            return (kept, skippedIds, skippedNames);
        }

        /// <summary>阶段开始前计算预算剩余；返回 Exhausted=true 表示预算已用完，不应再启动阶段。</summary>
        public static (double? RemainingSeconds, bool Exhausted) RemainingBeforeStage(double? budgetSeconds, TimeSpan elapsed)
        {
            if (budgetSeconds is not double budget)
            {
                return (null, false);
            }

            double remaining = budget - elapsed.TotalSeconds;
            if (remaining <= 0)
            {
                return (null, true);
            }

            return (remaining, false);
        }

        /// <summary>阶段时间上限不能超过全局预算剩余时间（取两者较小值）。</summary>
        public static StageLimits ClampLimits(StageLimits limits, double? remainingSeconds)
        {
            if (remainingSeconds is not double remaining)
            {
                return limits;
            }

            double seconds = limits.TimeLimit is TimeSpan limit
                ? Math.Min(limit.TotalSeconds, remaining)
                : remaining;
            return limits with { TimeLimit = TimeSpan.FromSeconds(seconds) };
        }

        /// <summary>
        /// 执行阶段序列并归并状态：
        /// Found 立即停止；Error 立即停止并记录失败原因；Timeout 在预算耗尽时停止；
        /// 全部未命中时按是否触及预算/超时归为 Timeout 或 Exhausted。
        /// </summary>
        public static StageRunState Run(
            IReadOnlyList<LadderStage> stages,
            double? budgetSeconds,
            StageOutcome? initialOutcome,
            Func<LadderStage, StageLimits, double?, StageOutcome> execute,
            Action<LadderStage>? onStageStarting,
            Func<LadderStage, string> stageFailedMessage,
            Func<TimeSpan> elapsed)
        {
            ArgumentNullException.ThrowIfNull(stages);
            ArgumentNullException.ThrowIfNull(execute);
            ArgumentNullException.ThrowIfNull(stageFailedMessage);
            ArgumentNullException.ThrowIfNull(elapsed);

            var outcomes = new List<StageOutcome>();
            long totalAttempts = 0;
            string? foundPassword = null;
            string foundStage = string.Empty;
            StageStatus ladderStatus = StageStatus.Exhausted;
            string? error = null;
            bool budgetHit = false;
            bool lastTimedOut = false;

            if (initialOutcome is not null)
            {
                outcomes.Add(initialOutcome);
                totalAttempts += initialOutcome.Attempts;
                if (initialOutcome.Status == StageStatus.Found)
                {
                    foundPassword = initialOutcome.Password;
                    foundStage = initialOutcome.Name;
                    ladderStatus = StageStatus.Found;
                }
            }

            if (foundPassword is null)
            {
                foreach (LadderStage stage in stages)
                {
                    (double? remaining, bool exhausted) = RemainingBeforeStage(budgetSeconds, elapsed());
                    if (exhausted)
                    {
                        budgetHit = true;
                        break;
                    }

                    StageLimits limits = ClampLimits(stage.Limits, remaining);
                    onStageStarting?.Invoke(stage);

                    StageOutcome outcome = execute(stage, limits, remaining);
                    outcomes.Add(outcome);
                    totalAttempts += outcome.Attempts;

                    if (outcome.Status == StageStatus.Found)
                    {
                        foundPassword = outcome.Password;
                        foundStage = stage.Name;
                        ladderStatus = StageStatus.Found;
                        break;
                    }
                    if (outcome.Status == StageStatus.Error)
                    {
                        ladderStatus = StageStatus.Error;
                        error = stageFailedMessage(stage);
                        foundStage = stage.Name;
                        break;
                    }
                    if (outcome.Status == StageStatus.Timeout && budgetSeconds is not null)
                    {
                        budgetHit = elapsed().TotalSeconds >= budgetSeconds.Value;
                        if (budgetHit)
                        {
                            break;
                        }
                    }
                    lastTimedOut = outcome.Status == StageStatus.Timeout;
                }

                if (foundPassword is null && error is null)
                {
                    ladderStatus = (budgetHit || lastTimedOut) ? StageStatus.Timeout : StageStatus.Exhausted;
                    foundStage = outcomes.Count > 0 ? outcomes[^1].Name : string.Empty;
                }
            }

            return new StageRunState(outcomes, ladderStatus, foundPassword, foundStage, totalAttempts, error, elapsed());
        }
    }
}