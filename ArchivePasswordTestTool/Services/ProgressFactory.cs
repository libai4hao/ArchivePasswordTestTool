using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>统一的终端进度条外观；Runner 的哈希计算与候选执行共用。</summary>
    internal static class ProgressFactory
    {
        public static Progress Create() =>
            AnsiConsole.Progress()
                .AutoClear(true)
                .HideCompleted(true)
                .Columns([
                    new TaskDescriptionColumn(),
                    new ProgressBarColumn(),
                    new PercentageColumn(),
                    new ElapsedTimeColumn(),
                    new RemainingTimeColumn(),
                    new SpinnerColumn()
                ]);
    }
}