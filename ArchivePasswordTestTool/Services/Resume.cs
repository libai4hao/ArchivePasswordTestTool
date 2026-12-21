using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ArchivePasswordTestTool.Candidates;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 续跑清单（Manifest v2）的版本常量与指纹计算。
    /// <para>
    /// 原则：<b>任何可能改变归档内容、候选全集或阶段语义的输入变化，都不允许沿用旧结论</b>。
    /// 因此续跑不再只比「字典元信息短指纹 + 阶段名」，而是三层校验：
    /// 任务级（阶段目录版本 / 候选计划 / 字典内容摘要）→ 目标级（归档或分卷集合的身份）→
    /// 阶段级（稳定 StageId + 阶段输入指纹）。任一层缺失或不一致一律 fail-closed：重跑。
    /// </para>
    /// </summary>
    internal static class ResumeManifest
    {
        /// <summary>账本 schema 版本；2 起带 manifest 与内容级指纹</summary>
        public const int SchemaVersion = 2;

        /// <summary>
        /// 阶段目录版本：阶段表定义（顺序/参数/默认规则）有任何变化时手动递增，
        /// 让旧账本的整体阶段跳过自动失效。
        /// </summary>
        public const string StageCatalogVersion = "stage-catalog-2";

        /// <summary>归档身份方案标识（写进账本，便于以后演进）</summary>
        public const string TargetIdentityScheme = "sha256-volset-v1";

        /// <summary>短摘要：取 SHA-256 前 16 字节的十六进制（与既有账本指纹长度口径一致）</summary>
        public static string ShortHash(string text)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
        }

        public static string HashFileContent(string path, Action<long>? progress = null)
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // 复用共享缓冲区：多卷归档/多字典文件逐个调用时避免每份文件都分配 1 MiB（LOH）
            byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                long total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    total += read;
                    progress?.Invoke(total);
                }

                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// 候选计划指纹：显式候选参数、规则集、内置库清单、增量字符集与长度、
        /// 掩码与自定义字符集、数字范围与步长、effort 档位、阶梯开关与快筛语义版本。
        /// 任何一项变化都会让整份旧账本的阶段跳过失效（比逐阶段比较更保守）。
        /// </summary>
        public static string CandidatePlanFingerprint(Options options)
        {
            var sb = new StringBuilder();
            sb.Append("candidate-plan-v2\n");
            sb.Append("catalog=").Append(StageCatalogVersion).Append('\n');
            sb.Append("effort=").Append(options.Effort?.ToString().ToLowerInvariant() ?? "auto").Append('\n');
            sb.Append("noFallback=").Append(options.NoFallback ? '1' : '0').Append('\n');
            sb.Append("fallbackFullDecode=").Append(options.FallbackFullDecode ? '1' : '0').Append('\n');
            sb.Append("fastFilter=").Append(FastFilter.IsEnabled ? '1' : '0').Append('\n');
            sb.Append("hasDictionary=").Append(options.DictionaryPaths.Count > 0 ? '1' : '0').Append('\n');

            sb.Append("literals=").Append(options.LiteralPasswords.Count).Append(':');
            foreach (string literal in options.LiteralPasswords)
            {
                sb.Append(literal.Length).Append(':').Append(literal).Append('|');
            }
            sb.Append('\n');

            sb.Append("mask=").Append(options.Mask is null ? "-" : "1:" + options.Mask).Append('\n');
            for (int i = 0; i < 4; i++)
            {
                string? charset = i < options.CustomCharsets.Length ? options.CustomCharsets[i] : null;
                sb.Append("charset").Append(i + 1).Append('=')
                    .Append(charset is null ? "-" : charset.Length + ":" + charset).Append('\n');
            }

            if (options.Range is { } range)
            {
                sb.Append("range=").Append(range.Start.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(range.End.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(range.Width?.ToString(CultureInfo.InvariantCulture) ?? "-")
                    .Append(':').Append(range.Step.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            else
            {
                sb.Append("range=-\n");
            }

            sb.Append("incremental=")
                .Append(options.IncrementalMaxLen?.ToString(CultureInfo.InvariantCulture) ?? "-")
                .Append(':').Append(options.IncrementalMinLen.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(options.IncrementalCharset is null ? "-" : options.IncrementalCharset.Length + ":" + options.IncrementalCharset)
                .Append('\n');

            sb.Append("rules=").Append(options.Rules.Count).Append(':');
            foreach (string rule in options.Rules)
            {
                sb.Append(rule).Append('+');
            }
            sb.Append('\n');

            sb.Append("builtins=").Append(options.Builtins.Count).Append(':');
            foreach (string builtin in options.Builtins)
            {
                sb.Append(builtin.Trim().ToLowerInvariant()).Append('+');
            }
            sb.Append('\n');

            return ShortHash(sb.ToString());
        }

        /// <summary>
        /// 阶段输入指纹：阶段目录版本 + 阶段自身候选参数 + 外部上下文（字典内容摘要等）。
        /// 与 StageId 分开：ID 表示「这是哪个阶段」，指纹表示「这次阶段的候选集合/预算语义是什么」。
        /// </summary>
        public static string StageInputFingerprint(string stageId, ICandidateSource source, string context = "")
        {
            var sb = new StringBuilder();
            sb.Append("stage-input-v2\n");
            sb.Append("catalog=").Append(StageCatalogVersion).Append('\n');
            sb.Append("id=").Append(stageId).Append('\n');
            sb.Append("ctx=").Append(context).Append('\n');
            sb.Append("src=").Append(Describe(source)).Append('\n');
            return ShortHash(sb.ToString());
        }

        /// <summary>无候选源的阶段（wordlist 直接用字典内存词表）的阶段输入指纹</summary>
        public static string DictionaryStageInputFingerprint(string stageId, string dictionaryContentFingerprint)
        {
            return ShortHash($"stage-input-v2\ncatalog={StageCatalogVersion}\nid={stageId}\nctx={dictionaryContentFingerprint}\nsrc=wordlist\n");
        }

        /// <summary>把候选源解析成确定性描述串；未知源退回 Name + Total（仍能感知变化）</summary>
        internal static string Describe(ICandidateSource source)
        {
            switch (source)
            {
                case LiteralSource literal:
                    {
                        var sb = new StringBuilder("literal:");
                        sb.Append(literal.Words.Count).Append(':');
                        foreach (string word in literal.Words)
                        {
                            sb.Append(word.Length).Append(':').Append(word).Append('|');
                        }
                        return sb.ToString();
                    }
                case MaskSource mask:
                    {
                        var sb = new StringBuilder("mask:");
                        sb.Append(mask.Mask.Length).Append(':').Append(mask.Mask);
                        for (int i = 1; i <= 4; i++)
                        {
                            string set = mask.CustomSets.TryGetValue(i, out string? value) ? value : string.Empty;
                            sb.Append("|c").Append(i).Append('=').Append(set.Length).Append(':').Append(set);
                        }
                        return sb.ToString();
                    }
                case NumericRangeSource range:
                    return $"range:{range.Start}:{range.End}:{range.Width}:{range.Step}:{(range.Descending ? 1 : 0)}";
                case IncrementalSource incremental:
                    return $"incremental:{incremental.Charset.Length}:{incremental.Charset}:{incremental.MinLength}:{incremental.MaxLength}";
                case DateSource dates:
                    return $"dates:{dates.StartYear}:{dates.EndYear}:{string.Join(",", dates.Formats)}";
                case RulesSource rules:
                    return $"rules:{(rules.IncludeOriginal ? 1 : 0)}:{string.Join(",", rules.Rules)}:{Describe(rules.Base)}";
                case DictionarySnapshotSource snapshot:
                    return $"dict-snapshot:{snapshot.Name}:{snapshot.Total}";
                case ChainSource chain:
                    return "chain:" + string.Join("||", chain.Sources.Select(Describe));
                default:
                    return $"src:{source.Name}:{source.Total}";
            }
        }
    }

    /// <summary>
    /// 本轮续跑校验的上下文（任务级）：候选计划指纹 + 字典集合内容指纹。
    /// 任一字段与账本 manifest 不一致，阶段级跳过整体失效（只有身份匹配的已找到目标仍可跳过）。
    /// </summary>
    internal sealed record ResumeContext(
        string CandidatePlanFingerprint,
        string? DictionarySetFingerprint,
        bool HasDictionary)
    {
        public static ResumeContext For(Options options, string? dictionarySetFingerprint, bool hasDictionary) =>
            new(ResumeManifest.CandidatePlanFingerprint(options), dictionarySetFingerprint, hasDictionary);
    }

    /// <summary>
    /// 归档身份（单文件或整个分卷集合）：SHA-256 覆盖「卷文件名 + 长度 + 内容」与顺序。
    /// 任何一卷被换/删/改序，身份就变。计算失败返回 null——调用方按「无法证明同一归档」处理（fail-closed）。
    /// </summary>
    internal sealed record ArchiveIdentity(string Fingerprint, IReadOnlyList<LedgerVolume> Volumes)
    {
        public static ArchiveIdentity? TryCompute(string archivePath, Action<long>? progress) =>
            TryCompute(archivePath, Directory.EnumerateFiles, progress);

        public static ArchiveIdentity? TryCompute(string archivePath) =>
            TryCompute(archivePath, Directory.EnumerateFiles, progress: null);

        /// <summary>允许测试注入目录枚举委托：枚举失败必须 fail-closed（返回 null），不得退化为只凭首卷算身份</summary>
        internal static ArchiveIdentity? TryCompute(
            string archivePath,
            Func<string, IEnumerable<string>> enumerateFiles,
            Action<long>? progress = null)
        {
            try
            {
                if (!VolumeSet.TryCollectPaths(archivePath, enumerateFiles, out IReadOnlyList<string> paths, out _)
                    || paths.Count == 0)
                {
                    return null;
                }

                var volumes = new List<LedgerVolume>(paths.Count);
                var canonical = new StringBuilder();
                canonical.Append(ResumeManifest.TargetIdentityScheme).Append('\n');
                long hashedBytes = 0;

                foreach (string path in paths)
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        return null;
                    }

                    long baseBytes = hashedBytes;
                    string contentHash = ResumeManifest.HashFileContent(
                        path,
                        progress is null ? null : bytes => progress(baseBytes + bytes));
                    hashedBytes += Math.Max(0, info.Length);
                    volumes.Add(new LedgerVolume { Name = info.Name, Length = info.Length });
                    canonical.Append(info.Name).Append('|').Append(info.Length.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(contentHash).Append('\n');
                }

                return new ArchiveIdentity(ResumeManifest.ShortHash(canonical.ToString()), volumes);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// <c>-Resume</c> 的续跑计划：把上一轮账本（Manifest v2）读成「哪些目标已找到、哪些阶段已跑完」。
    /// <para>
    /// 三条安全边界（v2 起全部要求内容级指纹，缺失即 fail-closed）：
    /// <list type="number">
    /// <item>只有 <c>found</c> 且归档身份（含分卷集合）与当前一致的目标准整包跳过——密码是事实，但只对同一份归档成立；</item>
    /// <item>只有 <c>not-found</c> 的目标才敢跳阶段：<c>error</c> 可能中途崩在某个阶段里，<c>timeout</c> 的阶段根本没跑完；</item>
    /// <item>任务级（阶段目录/候选计划/字典内容）与阶段级（StageId + 输入指纹）全部一致时才跳过该阶段。</item>
    /// </list>
    /// 旧版账本（无 schemaVersion 2 / 无 manifest）只作为历史记录读取，不跳过任何目标或阶段。
    /// </para>
    /// </summary>
    internal sealed class ResumePlan
    {
        private readonly Dictionary<string, LedgerTarget> _targets;

        private ResumePlan(
            Dictionary<string, LedgerTarget> targets, bool legacy, bool stagesUsable, int foundCount)
        {
            _targets = targets;
            Legacy = legacy;
            StagesUsable = stagesUsable;
            FoundCount = foundCount;
        }

        /// <summary>账本里已找到、本轮会整包跳过的目标数（用于开工前一行汇总）</summary>
        public int FoundCount { get; }

        /// <summary>旧版账本（无 Manifest v2）：只读历史，不跳过任何目标或阶段</summary>
        public bool Legacy { get; }

        /// <summary>任务级校验通过，阶段级跳过可用；否则只按身份跳过已找到的目标</summary>
        public bool StagesUsable { get; }

        /// <summary>
        /// 读账本并构建计划。返回 false 时 <paramref name="problem"/> 是本地化好的原因
        /// （账本不存在/解析失败），调用方据此降级为「按新批次执行」而不是中止整批任务。
        /// </summary>
        public static bool TryLoad(
            string? ledgerPath,
            ResumeContext current,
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

            if (!LedgerSchema.TryValidate(document, out _))
            {
                problem = Properties.Resources.ResumeLedgerInvalid;
                return false;
            }

            // 路径大小写不敏感（Windows 同一文件可能以不同大小写出现在命令行里）
            var targets = new Dictionary<string, LedgerTarget>(StringComparer.OrdinalIgnoreCase);
            foreach (LedgerTarget target in document!.Targets)
            {
                if (!string.IsNullOrEmpty(target.Path))
                {
                    targets[target.Path] = target;
                }
            }

            bool legacy = document.SchemaVersion < ResumeManifest.SchemaVersion || document.Manifest is null;
            bool stagesUsable = false;
            if (!legacy && document.Manifest is { } manifest)
            {
                // 有字典却算不出内容指纹（文件消失/不可读）→ fail-closed
                bool dictionaryOk = current.HasDictionary
                    ? current.DictionarySetFingerprint is not null
                      && string.Equals(manifest.DictionarySetFingerprint, current.DictionarySetFingerprint, StringComparison.Ordinal)
                    : manifest.DictionarySetFingerprint is null;
                stagesUsable = dictionaryOk
                    && string.Equals(manifest.StageCatalogVersion, ResumeManifest.StageCatalogVersion, StringComparison.Ordinal)
                    && string.Equals(manifest.CandidatePlanFingerprint, current.CandidatePlanFingerprint, StringComparison.Ordinal);
            }

            int found = targets.Values.Count(target => target.Status == "found");

            plan = new ResumePlan(targets, legacy, stagesUsable, found);
            return true;
        }

        /// <summary>该目标上一轮已找到且归档身份一致（密码与其阶段轨迹原样带回）</summary>
        public bool TryGetFound(string archivePath, ArchiveIdentity? identity, out LedgerTarget target)
        {
            if (!Legacy
                && identity is not null
                && TryGetTarget(archivePath, out LedgerTarget previous)
                && previous.Status == "found"
                && !string.IsNullOrEmpty(previous.Password)
                && !string.IsNullOrEmpty(previous.TargetIdentity)
                && string.Equals(previous.TargetIdentity, identity.Fingerprint, StringComparison.Ordinal))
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
        /// 该目标上一轮「未找到」时，可信任的已完成阶段：StageId → 阶段输入指纹。
        /// 任务级校验不通过、旧账本、归档身份不一致、上一轮不是 not-found、
        /// 阶段缺 StageId/输入指纹或不是 Exhausted / ExhaustedBySignature，一律不返回（全部重跑）。
        /// 调用方仍需把每个 StageId 对应的输入指纹与<b>本轮</b>阶段的输入指纹逐一比对。
        /// </summary>
        public IReadOnlyDictionary<string, string> CompletedStages(string archivePath, ArchiveIdentity? identity)
        {
            if (Legacy
                || !StagesUsable
                || identity is null
                || !_targets.TryGetValue(archivePath, out LedgerTarget? previous)
                || previous.Status != "not-found"
                || string.IsNullOrEmpty(previous.TargetIdentity)
                || !string.Equals(previous.TargetIdentity, identity.Fingerprint, StringComparison.Ordinal))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var completed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (LedgerStage stage in previous.Stages)
            {
                // 只认 Exhausted / ExhaustedBySignature：Timeout 是预算截断、Error 是半途失败，都不算跑完。
                // ExhaustedBySignature 同样是对整个阶段输入跑完后的结论，可复用；若本轮改用
                // -FallbackFullDecode，候选计划指纹变化会让 StagesUsable 失效，不会误跳过。
                bool settled = string.Equals(stage.Status, nameof(StageStatus.Exhausted), StringComparison.Ordinal)
                    || string.Equals(stage.Status, nameof(StageStatus.ExhaustedBySignature), StringComparison.Ordinal);
                if (settled
                    && !string.IsNullOrEmpty(stage.StageId)
                    && !string.IsNullOrEmpty(stage.InputFingerprint))
                {
                    completed[stage.StageId] = stage.InputFingerprint;
                }
            }

            return completed;
        }

        /// <summary>把上一轮的账本条目还原成本轮结果：密码、阶段轨迹、累计尝试数与归档身份都带走</summary>
        public static TestOutcome ToFoundOutcome(string archivePath, LedgerTarget previous)
        {
            var stages = previous.Stages
                .Select(ToStageOutcome)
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
                Resumed: true,
                TargetIdentity: previous.TargetIdentity ?? string.Empty,
                Volumes: previous.Volumes);
        }

        /// <summary>
        /// 续跑后的结果合并：把「这次没跑但上一轮已跑完」的阶段补回轨迹前面，
        /// 尝试数累加。不合并的话账本会在每次续跑后丢掉这些阶段，
        /// 下一次 <c>-Resume</c> 又得把它们重跑一遍——续跑链条就断了。
        /// <paramref name="skippedStageIds"/> 是本轮按 StageId + 输入指纹实际跳过的阶段。
        /// </summary>
        public static TestOutcome MergePrevious(
            string archivePath, TestOutcome current, IReadOnlyCollection<string> skippedStageIds, LedgerTarget previous)
        {
            if (skippedStageIds.Count == 0)
            {
                return current;
            }

            var skipped = new HashSet<string>(skippedStageIds, StringComparer.Ordinal);
            var restored = previous.Stages
                .Where(stage => skipped.Contains(stage.StageId))
                .Select(ToStageOutcome)
                .ToList();

            // 阶段顺序以账本为准：先补回被跳过的，再接本轮实际跑的
            var merged = new List<StageOutcome>(restored.Count + (current.Stages?.Count ?? 0));
            merged.AddRange(restored);
            if (current.Stages is { Count: > 0 } stages)
            {
                merged.AddRange(stages.Where(stage => !skipped.Contains(stage.StageId)));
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
        /// 旧版短指纹（路径 + 长度 + 最后写入时间）：仅作为账本的展示/兼容字段保留，
        /// <b>不再</b>作为阶段跳过的依据（v2 起改用内容摘要 <see cref="ContentFingerprint"/>）。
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
            return ResumeManifest.ShortHash(string.Join('\n', lines));
        }

        /// <summary>
        /// 字典集合内容指纹：按输入顺序流式读取每份字典的完整内容做 SHA-256，
        /// 再对「长度 + 内容摘要」序列求短摘要。只改内容而保持长度/时间戳不变也会被识别。
        /// 空列表、文件缺失或读取失败返回 null（调用方按 fail-closed 处理）。
        /// </summary>
        public static string? ContentFingerprint(IEnumerable<string> paths, Action<long>? progress = null)
        {
            var list = paths.ToList();
            if (list.Count == 0)
            {
                return null;
            }

            try
            {
                var canonical = new StringBuilder();
                canonical.Append("dictionary-set-v2\n");
                long hashedBytes = 0;
                foreach (string path in list)
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        return null;
                    }

                    long baseBytes = hashedBytes;
                    string contentHash = ResumeManifest.HashFileContent(
                        path,
                        progress is null ? null : bytes => progress(baseBytes + bytes));
                    hashedBytes += Math.Max(0, info.Length);
                    canonical.Append(info.Length.ToString(CultureInfo.InvariantCulture))
                        .Append('|').Append(contentHash).Append('\n');
                }

                return ResumeManifest.ShortHash(canonical.ToString());
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static StageOutcome ToStageOutcome(LedgerStage stage) =>
            new(stage.Name,
                ParseStatus(stage.Status),
                stage.Attempts,
                TimeSpan.FromSeconds(stage.ElapsedSeconds),
                null,
                stage.Engine,
                stage.StageId,
                stage.InputFingerprint);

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