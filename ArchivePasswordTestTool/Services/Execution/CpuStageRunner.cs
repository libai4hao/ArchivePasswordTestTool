using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool
{
    /// <summary>CPU 阶段执行：多进程（7z 大字典）与进程内并行线程；只上报进度，不直接操作控制台。</summary>
    internal sealed class CpuStageRunner
    {
        private readonly Options options;
        private readonly Planner planner;
        private readonly string archivePath;
        private readonly IStageProgress progress;

        public CpuStageRunner(Options options, Planner planner, string archivePath, IStageProgress progress)
        {
            this.options = options;
            this.planner = planner;
            this.archivePath = archivePath;
            this.progress = progress;
        }

        /// <summary>多进程模式：主进程分发，worker 测密。外部 token 到点停止派发（软超时）。</summary>
        public (string? Found, long Tested, bool TimedOut, MultiProcessStats Stats) RunMultiProcess(
            ICandidateCursor cursor, long? total, int workerCount, CancellationToken token)
        {
            long tested = 0;
            string? found = null;
            MultiProcessStats stats = MultiProcessStats.Empty;

            progress.Run(total, scope =>
            {
                stats = MultiProcess.RunWorkers(Environment.ProcessPath!, options.SevenZipDllPath, archivePath, cursor, workerCount,
                    onTested: acked =>
                    {
                        long current = Interlocked.Add(ref tested, acked);
                        scope.Report(current);
                    },
                    onFound: password => found = password,
                    externalToken: token);

                if (found is null)
                {
                    scope.Complete();
                }
            });

            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null, stats);
        }

        /// <summary>进程内并行：固定 worker 拉取游标，token 到点或耗尽即止。</summary>
        public (string? Found, long Tested, bool TimedOut, MultiProcessStats Stats) RunThreaded(
            ArchiveInfo info, ICandidateCursor cursor, long? total, int parallelism, CancellationToken token)
        {
            bool isFullyEncrypted = info.IsHeaderEncryption;
            long tested = 0;
            string? found = null;

            progress.Run(total, scope =>
            {
                Parallel.For(0, parallelism, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, (_, state) =>
                {
                    while (!state.IsStopped)
                    {
                        if (token.IsCancellationRequested)
                        {
                            state.Stop();
                            break;
                        }

                        string? password = cursor.Pop();
                        if (password is null)
                        {
                            break;
                        }

                        ArchiveContext? context = null;
                        try
                        {
                            context = isFullyEncrypted
                                ? new ArchiveContext(options.SevenZipDllPath, archivePath, password, info)
                                : planner.RentOrCreate(options.SevenZipDllPath, archivePath, info);

                            if (context.TestPassword(password))
                            {
                                found = password;
                                state.Stop();
                            }
                        }
                        catch (ArchivePasswordException)
                        {
                            // 预期内的密码不匹配
                        }
                        finally
                        {
                            if (!isFullyEncrypted && context != null)
                            {
                                planner.Return(context);
                            }
                            else
                            {
                                context?.Dispose();
                            }

                            long current = Interlocked.Increment(ref tested);
                            scope.Report(current);
                        }
                    }
                });

                if (found is null)
                {
                    scope.Complete();
                }
            });

            planner.DisposeAll();
            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null, MultiProcessStats.Empty);
        }
    }
}