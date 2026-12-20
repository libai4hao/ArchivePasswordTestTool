using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool.Tests;

public sealed class StagePipelineTests
{
    private static LadderStage Stage(string name, string id = "", string fingerprint = "")
        => new(name, () => throw new InvalidOperationException("fake stage factory should not run"),
            new StageLimits(null, null), Total: null, StageId: id, InputFingerprint: fingerprint);

    private static StageOutcome Outcome(string name, StageStatus status, long attempts = 1, string? password = null)
        => new(name, status, attempts, TimeSpan.FromMilliseconds(10), password);

    [Fact]
    public void FilterCompletedStagesSkipsOnlyMatchingStageIdAndFingerprint()
    {
        LadderStage done = Stage("wordlist", "wordlist", "fp-a");
        LadderStage changed = Stage("wordlist", "wordlist", "fp-b");
        LadderStage unknown = Stage("mask", "mask-llll", "fp-c");
        var completed = new Dictionary<string, string>
        {
            ["wordlist"] = "fp-a",
            ["mask-llll"] = "fp-old",
        };

        var (stages, skippedIds, skippedNames) =
            StagePipeline.FilterCompletedStages([done, changed, unknown], completed);

        Assert.Equal([changed, unknown], stages);
        Assert.Equal(["wordlist"], skippedIds);
        Assert.Equal(["wordlist"], skippedNames);
    }

    [Fact]
    public void FilterCompletedStagesKeepsStagesWithoutId()
    {
        LadderStage noId = Stage("legacy", "", "");
        var (stages, skippedIds, skippedNames) =
            StagePipeline.FilterCompletedStages([noId], new Dictionary<string, string> { [""] = "" });

        Assert.Equal([noId], stages);
        Assert.Empty(skippedIds);
        Assert.Empty(skippedNames);
    }

    [Fact]
    public void FilterCompletedStagesReturnsAllWhenNoResumeRecord()
    {
        LadderStage stage = Stage("wordlist", "wordlist", "fp");
        foreach (IReadOnlyDictionary<string, string>? completed in new IReadOnlyDictionary<string, string>?[] { null, new Dictionary<string, string>() })
        {
            var (stages, skippedIds, skippedNames) = StagePipeline.FilterCompletedStages([stage], completed);
            Assert.Equal([stage], stages);
            Assert.Empty(skippedIds);
            Assert.Empty(skippedNames);
        }
    }

    [Fact]
    public void RemainingBeforeStageHandlesNoBudgetAndExhaustedBudget()
    {
        Assert.Equal((null, false), StagePipeline.RemainingBeforeStage(null, TimeSpan.FromHours(1)));
        Assert.Equal((30.0, false), StagePipeline.RemainingBeforeStage(60, TimeSpan.FromSeconds(30)));
        Assert.Equal((null, true), StagePipeline.RemainingBeforeStage(60, TimeSpan.FromSeconds(60)));
        Assert.Equal((null, true), StagePipeline.RemainingBeforeStage(60, TimeSpan.FromSeconds(90)));
    }

    [Fact]
    public void ClampLimitsTakesSmallerOfStageLimitAndRemainingBudget()
    {
        StageLimits limit60 = new(null, TimeSpan.FromSeconds(60));
        StageLimits limit5 = new(null, TimeSpan.FromSeconds(5));
        StageLimits unlimited = new(null, null);

        Assert.Equal(TimeSpan.FromSeconds(30), StagePipeline.ClampLimits(limit60, 30).TimeLimit);
        Assert.Equal(TimeSpan.FromSeconds(5), StagePipeline.ClampLimits(limit5, 30).TimeLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), StagePipeline.ClampLimits(unlimited, 30).TimeLimit);
        Assert.Equal(limit60, StagePipeline.ClampLimits(limit60, null));
    }

    [Fact]
    public void RunStopsOnFoundAndAccumulatesAttempts()
    {
        var executed = new List<string>();
        StageRunState state = StagePipeline.Run(
            [Stage("a", "a", "1"), Stage("b", "b", "2"), Stage("c", "c", "3")],
            budgetSeconds: null,
            initialOutcome: null,
            execute: (stage, _, _) =>
            {
                executed.Add(stage.Name);
                return stage.Name == "b" ? Outcome("b", StageStatus.Found, 7, "pw") : Outcome(stage.Name, StageStatus.Exhausted, 2);
            },
            onStageStarting: null,
            stageFailedMessage: stage => "failed " + stage.Name,
            elapsed: () => TimeSpan.FromSeconds(1));

        Assert.Equal(["a", "b"], executed);
        Assert.Equal(StageStatus.Found, state.LadderStatus);
        Assert.Equal("pw", state.FoundPassword);
        Assert.Equal("b", state.FoundStage);
        Assert.Equal(9, state.TotalAttempts);
        Assert.Null(state.Error);
        Assert.Equal(2, state.Outcomes.Count);
    }

    [Fact]
    public void RunStopsOnErrorAndReportsFormattedMessage()
    {
        var executed = new List<string>();
        StageRunState state = StagePipeline.Run(
            [Stage("a"), Stage("b")],
            budgetSeconds: null,
            initialOutcome: null,
            execute: (stage, _, _) =>
            {
                executed.Add(stage.Name);
                return Outcome(stage.Name, StageStatus.Error, 3);
            },
            onStageStarting: null,
            stageFailedMessage: stage => "failed " + stage.Name,
            elapsed: () => TimeSpan.Zero);

        Assert.Equal(["a"], executed);
        Assert.Equal(StageStatus.Error, state.LadderStatus);
        Assert.Equal("failed a", state.Error);
        Assert.Equal("a", state.FoundStage);
        Assert.Null(state.FoundPassword);
        Assert.Equal(3, state.TotalAttempts);
    }

    [Fact]
    public void RunDoesNotStartStageWhenBudgetAlreadyExhausted()
    {
        bool executed = false;
        StageRunState state = StagePipeline.Run(
            [Stage("a")],
            budgetSeconds: 10,
            initialOutcome: null,
            execute: (_, _, _) => { executed = true; return Outcome("a", StageStatus.Exhausted); },
            onStageStarting: null,
            stageFailedMessage: stage => "failed",
            elapsed: () => TimeSpan.FromSeconds(10));

        Assert.False(executed);
        Assert.Equal(StageStatus.Timeout, state.LadderStatus);
        Assert.Empty(state.Outcomes);
        Assert.Equal(string.Empty, state.FoundStage);
        Assert.Equal(0, state.TotalAttempts);
    }

    [Fact]
    public void RunStopsWhenTimeoutConsumesBudget()
    {
        var executed = new List<string>();
        int completed = 0;
        StageRunState state = StagePipeline.Run(
            [Stage("a"), Stage("b")],
            budgetSeconds: 10,
            initialOutcome: null,
            execute: (stage, _, _) =>
            {
                executed.Add(stage.Name);
                completed++;
                return Outcome(stage.Name, StageStatus.Timeout, 4);
            },
            onStageStarting: null,
            stageFailedMessage: stage => "failed",
            elapsed: () => TimeSpan.FromSeconds(completed == 0 ? 0 : 12));

        Assert.Equal(["a"], executed);
        Assert.Equal(StageStatus.Timeout, state.LadderStatus);
        Assert.Equal("a", state.FoundStage);
        Assert.Equal(4, state.TotalAttempts);
    }

    [Fact]
    public void RunContinuesAfterNonBudgetTimeoutAndResetsFinalTimeout()
    {
        var executed = new List<string>();
        StageRunState state = StagePipeline.Run(
            [Stage("a"), Stage("b")],
            budgetSeconds: null,
            initialOutcome: null,
            execute: (stage, _, _) =>
            {
                executed.Add(stage.Name);
                return stage.Name == "a"
                    ? Outcome("a", StageStatus.Timeout, 2)
                    : Outcome("b", StageStatus.Exhausted, 5);
            },
            onStageStarting: null,
            stageFailedMessage: stage => "failed",
            elapsed: () => TimeSpan.Zero);

        Assert.Equal(["a", "b"], executed);
        Assert.Equal(StageStatus.Exhausted, state.LadderStatus);
        Assert.Equal("b", state.FoundStage);
        Assert.Equal(7, state.TotalAttempts);
    }

    [Fact]
    public void RunReportsTimeoutWhenLastStageTimedOutWithoutBudget()
    {
        StageRunState state = StagePipeline.Run(
            [Stage("a")],
            budgetSeconds: null,
            initialOutcome: null,
            execute: (stage, _, _) => Outcome(stage.Name, StageStatus.Timeout, 1),
            onStageStarting: null,
            stageFailedMessage: stage => "failed",
            elapsed: () => TimeSpan.Zero);

        Assert.Equal(StageStatus.Timeout, state.LadderStatus);
        Assert.Equal("a", state.FoundStage);
    }

    [Fact]
    public void RunSkipsStagesWhenOnlineInitialOutcomeAlreadyFound()
    {
        bool executed = false;
        StageRunState state = StagePipeline.Run(
            [Stage("a")],
            budgetSeconds: null,
            initialOutcome: Outcome("online", StageStatus.Found, 1, "online-pw"),
            execute: (_, _, _) => { executed = true; return Outcome("a", StageStatus.Exhausted); },
            onStageStarting: null,
            stageFailedMessage: stage => "failed",
            elapsed: () => TimeSpan.FromSeconds(2));

        Assert.False(executed);
        Assert.Equal(StageStatus.Found, state.LadderStatus);
        Assert.Equal("online-pw", state.FoundPassword);
        Assert.Equal("online", state.FoundStage);
        Assert.Equal(1, state.TotalAttempts);
        Assert.Single(state.Outcomes);
    }
}