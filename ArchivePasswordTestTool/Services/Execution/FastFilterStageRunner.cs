using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 「原样字典」阶段的快筛执行：逐候选只做格式签名判定（ZipCrypto 档是解 12 字节头 +
    /// 16 字节明文比对魔数），通过的候选再逐个交 7-Zip 完整解包确认。
    /// <para>
    /// 与完整测密共用同一份游标：被判错的密码不会在后续步骤重测，因此这里的
    /// 「已测条数」包含签名否决的那些（它们确实被测试过，只是用了更便宜的判据）。
    /// </para>
    /// <para>
    /// 单轮最多收集 <c>FastFilter.MaxCandidates</c> 个候选（防止筛选逻辑本身出 bug 时
    /// 把整个字典都变成待确认候选）；候选被判否后继续扫剩余部分，直到字典真的扫完。
    /// </para>
    /// </summary>
    internal sealed class FastFilterStageRunner
    {
        private readonly CandidateVerifier verifier;
        private bool noted;

        public FastFilterStageRunner(CandidateVerifier verifier)
        {
            this.verifier = verifier;
        }

        /// <summary>快筛阶段结果：命中密码、快筛判定条数、以及交给 7-Zip 确认的候选数</summary>
        internal readonly record struct FastFilterRunResult(string? Found, long Tested, int Confirmed);

        public FastFilterRunResult Run(
            LadderStage stage, ArchiveInfo info, IPasswordProbe probe, long? total, IStageProgress progress)
        {
            if (!noted)
            {
                // 说明「为什么这次跑得快」：用户看到「已测试 2500000 / 2 秒」时需要一句解释，
                // 否则会怀疑程序没真测
                Ui.WriteNote(string.Format(Resources.FastFilterStarting, probe.ContentFormat));
                noted = true;
            }

            // 快筛是纯 CPU 的密钥派生，SMT 有效：用逻辑核数（与上游实测一致），
            // 仍受 APTT_PARALLELISM 总并发上限约束（口径统一在 ResourceLimits）
            int parallelism = ResourceLimits.LogicalParallelism;
            long tested = 0;
            int confirmed = 0;
            string? found = null;

            using ICandidateCursor cursor = stage.Factory();
            progress.Run(total, scope =>
            {
                while (found is null)
                {
                    FastFilterResult result = FastFilter.Run(probe, cursor, parallelism, delta =>
                    {
                        long current = Interlocked.Add(ref tested, delta);
                        scope.Report(current);
                    });

                    // 超长/非 ASCII 密码走不了快速路径，与命中候选一起交给 7-Zip 权威确认
                    foreach (string candidate in result.Candidates
                        .Concat(result.Unsupported)
                        .Distinct(StringComparer.Ordinal))
                    {
                        confirmed++;
                        if (verifier.ConfirmCandidate(info, candidate))
                        {
                            found = candidate;
                            break;
                        }
                    }

                    if (found is null && result.Completed)
                    {
                        scope.Complete();
                        break;
                    }
                }
            });

            return new FastFilterRunResult(found, Interlocked.Read(ref tested), confirmed);
        }
    }
}