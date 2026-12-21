using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>阶段执行进度呈现口：执行器只上报进度，不直接依赖 Spectre.Console 或控制台。</summary>
    internal interface IStageProgress
    {
        /// <summary>在进度条上下文里执行 <paramref name="body"/>；<paramref name="total"/> 为 null 时进度条为 indeterminate。</summary>
        void Run(long? total, Action<IStageProgressScope> body);
    }

    /// <summary>一次进度条会话：上报当前值（内部按固定节奏节流）与完成。</summary>
    internal interface IStageProgressScope
    {
        void Report(long current);

        void Complete();
    }

    /// <summary>
    /// Spectre.Console 实现：统一进度条外观、50ms 刷新节流与窗口标题进度更新。
    /// 回调来自多个工作线程，界面只按固定节奏刷新。
    /// </summary>
    internal sealed class SpectreStageProgress : IStageProgress
    {
        private const long RefreshIntervalMilliseconds = 50;
        private long lastRefreshTicks;

        public void Run(long? total, Action<IStageProgressScope> body)
        {
            ProgressFactory.Create().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                body(new Scope(this, bar, total));
            });
        }

        private bool TryAcquireRefresh()
        {
            long now = Environment.TickCount64;
            long last = Volatile.Read(ref lastRefreshTicks);
            if (now - last < RefreshIntervalMilliseconds)
            {
                return false;
            }
            return Interlocked.CompareExchange(ref lastRefreshTicks, now, last) == last;
        }

        private sealed class Scope : IStageProgressScope
        {
            private readonly SpectreStageProgress owner;
            private readonly ProgressTask bar;
            private readonly long? total;

            public Scope(SpectreStageProgress owner, ProgressTask bar, long? total)
            {
                this.owner = owner;
                this.bar = bar;
                this.total = total;
            }

            public void Report(long current)
            {
                if (total is long t && owner.TryAcquireRefresh())
                {
                    bar.Value = Math.Min(current, t);
                    ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                }
            }

            public void Complete()
            {
                if (total is not null)
                {
                    bar.Value = bar.MaxValue;
                }
            }
        }
    }
}