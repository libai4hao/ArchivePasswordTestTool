using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// <c>-Resume</c> 的续跑计划：把上一轮账本读成「哪些目标已找到、哪些阶段已跑完」。
    /// <para>
    /// 粒度刻意只到「目标 × 阶梯阶段」（2.6.x 决议）：候选级偏移要记录每个阶段消费到第几条，
    /// 那既要求候选生成完全可复现（日期源依赖当前年份、增量源依赖运行时参数），
    /// 也会让账本变成一份隐式的游标状态机。阶段级的漏做面是「该阶段重跑一次」，
    /// 代价可控且语义简单。
    /// </para>
    /// <para>
    /// 三条安全边界：
    /// <list type="number">
    /// <item>只有 <c>found</c> 的目标整包跳过——密码是事实，与字典无关；</item>
    /// <item>只有 <c>not-found</c> 的目标才敢跳阶段：<c>error</c> 可能中途崩在某个阶段里，
    /// <c>timeout</c> 的阶段根本没跑完；</item>
    /// <item>只有<b>字典指纹一致</b>时才敢跳阶段：同一路径换了内容（补了几万行、重下了一份），
    /// 「已耗尽」的结论就不再成立。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal sealed class ResumePlan
    {
        private readonly Dictionary<string, LedgerTarget> _targets;

        private ResumePlan(Dictionary<string, LedgerTarget> targets, bool stagesUsable, int foundCount)
        {
            _targets = targets;
            StagesUsable = stagesUsable;
            FoundCount = foundCount;
        }

        /// <summary>账本里已找到、本轮会整包跳过的目标数（用于开工前一行汇总）</summary>
        public int FoundCount { get; }

        /// <summary>字典指纹一致，阶段级跳过可用；不一致时只跳过已找到的目标</summary>
        public bool StagesUsable { get; }

        /// <summary>
        /// 读账本并构建计划。返回 false 时 <paramref name="problem"/> 是本地化好的原因
        /// （账本不存在/解析失败），调用方据此降级为「按新批次执行」而不是中止整批任务。
        /// </summary>
        public static bool TryLoad(
            string? ledgerPath,
            string? currentFingerprint,
            out ResumePlan plan,
            out string problem)
        {
            plan = null!;
            problem = string.Empty;

            if (string.IsNullOrEmpty(ledgerPath) || !File.Exists(ledgerPath))
            {
                problem = Properties.Resources.ResumeNoLedger;
                return false;
            }

            LedgerDocument? document;
            try
            {
                string json = File.ReadAllText(ledgerPath, Encoding.UTF8);
                document = JsonSerializer.Deserialize(json, LedgerJsonContext.Default.LedgerDocument);
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                problem = Properties.Resources.ResumeLedgerInvalid;
                return false;
            }

            if (document is null || document.Targets.Count == 0)
            {
                problem = Properties.Resources.ResumeLedgerInvalid;
                return false;
            }

            // 路径大小写不敏感（Windows 同一文件可能以不同大小写出现在命令行里）
            var targets = new Dictionary<string, LedgerTarget>(StringComparer.OrdinalIgnoreCase);
            foreach (LedgerTarget target in document.Targets)
            {
                if (!string.IsNullOrEmpty(target.Path))
                {
                    targets[target.Path] = target;
                }
            }

            bool stagesUsable = string.Equals(
                document.DictionaryFingerprint, currentFingerprint, StringComparison.Ordinal);
            int found = targets.Values.Count(target => target.Status == "found");

            plan = new ResumePlan(targets, stagesUsable, found);
            return true;
        }

        /// <summary>该目标上一轮已找到（密码与其阶段轨迹原样带回）</summary>
        public bool TryGetFound(string archivePath, out LedgerTarget target)
        {
            if (TryGetTarget(archivePath, out LedgerTarget previous)
                && previous.Status == "found"
                && !string.IsNullOrEmpty(previous.Password))
            {
                target = previous;
                return true;
            }

            target = null!;
            return false;
        }

        /// <summary>该路径在上一轮账本里的条目（不论状态）</summary>
        public bool TryGetTarget(string archivePath, out LedgerTarget target) =>
            _targets.TryGetValue(archivePath, out target!);

        /// <summary>
        /// 该目标上一轮「未找到」时，已完整跑完（Exhausted）的阶段名。
        /// 字典指纹不一致、或上一轮不是 not-found，一律返回空集（全部重跑）。
        /// </summary>
        public IReadOnlyCollection<string> CompletedStages(string archivePath)
        {
            if (!StagesUsable
                || !_targets.TryGetValue(archivePath, out LedgerTarget? previous)
                || previous.Status != "not-found")
            {
                return [];
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (LedgerStage stage in previous.Stages)
            {
                // 只认 Exhausted：Timeout 是预算截断、Error 是半途失败，都不算跑完
                if (string.Equals(stage.Status, nameof(StageStatus.Exhausted), StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(stage.Name))
                {
                    names.Add(stage.Name);
                }
            }

            return names;
        }

        /// <summary>把上一轮的账本条目还原成本轮结果：密码、阶段轨迹与累计尝试数都带走</summary>
        public static TestOutcome ToFoundOutcome(string archivePath, LedgerTarget previous)
        {
            var stages = previous.Stages
                .Select(stage => new StageOutcome(
                    stage.Name,
                    ParseStatus(stage.Status),
                    stage.Attempts,
                    TimeSpan.FromSeconds(stage.ElapsedSeconds),
                    null,
                    stage.Engine))
                .ToList();

            return new TestOutcome(
                archivePath,
                Inspected: true,
                Encrypted: true,
                Password: previous.Password,
                Tested: previous.Attempts,
                Elapsed: TimeSpan.FromSeconds(previous.ElapsedSeconds),
                ArchiveHash: string.Empty,
                Error: null,
                Extract: null,
                Stage: previous.Stage,
                Stages: stages,
                Status: StageStatus.Found,
                Probe: ToProbe(previous.Probe),
                Resumed: true);
        }

        /// <summary>
        /// 续跑后的结果合并：把「这次没跑但上一轮已跑完」的阶段补回轨迹前面，
        /// 尝试数累加。不合并的话账本会在每次续跑后丢掉这些阶段，
        /// 下一次 <c>-Resume</c> 又得把它们重跑一遍——续跑链条就断了。
        /// </summary>
        public static TestOutcome MergePrevious(
            string archivePath, TestOutcome current, IReadOnlyCollection<string> skipped, LedgerTarget previous)
        {
            if (skipped.Count == 0)
            {
                return current;
            }

            var restored = previous.Stages
                .Where(stage => skipped.Contains(stage.Name))
                .Select(stage => new StageOutcome(
                    stage.Name,
                    ParseStatus(stage.Status),
                    stage.Attempts,
                    TimeSpan.FromSeconds(stage.ElapsedSeconds),
                    null,
                    stage.Engine))
                .ToList();

            // 阶段顺序以账本为准：先补回被跳过的，再接本轮实际跑的
            var merged = new List<StageOutcome>(restored.Count + (current.Stages?.Count ?? 0));
            merged.AddRange(restored);
            if (current.Stages is { Count: > 0 } stages)
            {
                merged.AddRange(stages.Where(stage => !skipped.Contains(stage.Name)));
            }

            long restoredAttempts = restored.Sum(stage => stage.Attempts);

            return current with
            {
                Stages = merged,
                Tested = current.Tested + restoredAttempts,
                Stage = current.Stage.Length > 0 ? current.Stage : previous.Stage,
                Resumed = true,
            };
        }

        /// <summary>
        /// 字典指纹：路径 + 长度 + 最后写入时间。不读内容——几十万行的字典算一次全量哈希
        /// 要几秒，而「同一路径、同样长度、同样的写入时刻」已经足以排除「换了一份字典」。
        /// 目录已在上游展开成文件列表，这里只处理文件。
        /// </summary>
        public static string? Fingerprint(IEnumerable<string> paths)
        {
            var lines = new List<string>();
            foreach (string path in paths)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        // 文件在参数校验后消失（并发删除）：指纹不可靠，返回 null 让阶段跳过失效
                        return null;
                    }

                    lines.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}|{1}|{2}",
                        info.FullName.ToLowerInvariant(),
                        info.Length,
                        info.LastWriteTimeUtc.Ticks));
                }
                catch (Exception)
                {
                    return null;
                }
            }

            if (lines.Count == 0)
            {
                return null;
            }

            lines.Sort(StringComparer.Ordinal);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)));

            // 账本里只留 16 个十六进制字符：够区分「换没换字典」，也不至于让人误以为它是安全摘要
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        private static StageStatus ParseStatus(string status) =>
            Enum.TryParse(status, ignoreCase: true, out StageStatus parsed) ? parsed : StageStatus.Exhausted;

        private static ArchiveProbe? ToProbe(LedgerProbe? probe) => probe is null
            ? null
            : new ArchiveProbe(
                probe.Format,
                probe.Encrypted,
                probe.HeaderEncryption,
                probe.Members,
                probe.Volumes,
                probe.SizeBytes);
    }
}
