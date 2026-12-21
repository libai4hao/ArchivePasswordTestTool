using ArchivePasswordTestTool.Properties;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 结构化账本的根文档（-Json）。字段沿用 aptt 的骨架：任务级元数据 + 逐目标结果，
    /// 并补齐 C# 独有的探测快照（格式/成员数/分卷）与解压结果。
    /// <para>
    /// 与 <c>&lt;名称&gt;[results].txt</c> 的分工：txt 给人看，账本给脚本看；两者都由同一个
    /// <see cref="TestOutcome"/> 生成，不各自计算一遍（避免两份真相）。
    /// </para>
    /// <para>
    /// 密码是明文（与结果文件既有行为一致）：账本落在用户显式给的路径上，
    /// 程序不额外把它写进临时目录或日志。
    /// </para>
    /// </summary>
    internal sealed class LedgerDocument
    {
        public string Tool { get; set; } = "ArchivePasswordTestTool";
        public string Version { get; set; } = string.Empty;

        /// <summary>任务级关联 ID（M10）：一次 BatchRunner 会话生成一个；旧账本缺失时为 null（omit）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? RunId { get; set; }

        /// <summary>账本 schema 版本；v2 起带 <see cref="Manifest"/> 与内容级指纹。缺字段时默认为当前版本，缺 manifest 的旧账本读取时按历史记录（legacy）处理</summary>
        public int SchemaVersion { get; set; } = ResumeManifest.SchemaVersion;

        public string StartedAt { get; set; } = string.Empty;
        public string UpdatedAt { get; set; } = string.Empty;
        public double ElapsedSeconds { get; set; }
        public string Effort { get; set; } = "auto";
        public double? BudgetSeconds { get; set; }
        public bool StrictExitCodes { get; set; }
        public List<string> Dictionaries { get; set; } = [];

        /// <summary>
        /// 任务级续跑清单（v2）：阶段目录版本、候选计划指纹、字典内容摘要。
        /// <c>-Resume</c> 按它判断旧账本的阶段跳过是否还成立；缺失则 fail-closed。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LedgerManifest? Manifest { get; set; }

        /// <summary>
        /// 旧版字典短指纹（路径 + 长度 + 写入时刻）：仅作展示/兼容字段保留，
        /// 不参与 v2 续跑判定（改用 <see cref="LedgerManifest.DictionarySetFingerprint"/>）。
        /// 没有字典文件（纯生成式候选）时为 null，不写进账本。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DictionaryFingerprint { get; set; }

        public LedgerCounts Counts { get; set; } = new();
        public List<LedgerTarget> Targets { get; set; } = [];
    }

    /// <summary>任务级续跑清单（v2）</summary>
    internal sealed class LedgerManifest
    {
        public string StageCatalogVersion { get; set; } = string.Empty;
        public string CandidatePlanFingerprint { get; set; } = string.Empty;

        /// <summary>字典集合内容摘要；无字典时为 null（omit）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DictionarySetFingerprint { get; set; }

        public string TargetIdentityScheme { get; set; } = ResumeManifest.TargetIdentityScheme;
    }

    /// <summary>分卷集合的一份卷（名字 + 长度；内容由 TargetIdentity 覆盖）</summary>
    internal sealed class LedgerVolume
    {
        public string Name { get; set; } = string.Empty;
        public long Length { get; set; }
    }

    /// <summary>任务级计数（状态口径与 <see cref="Ledger.StatusOf"/> 一致）</summary>
    internal sealed class LedgerCounts
    {
        public int Found { get; set; }
        public int NotFound { get; set; }
        public int Skipped { get; set; }
        public int Mismatch { get; set; }
        public int Error { get; set; }

        /// <summary>-Scan 的目标：探测过但没有测密</summary>
        public int Scanned { get; set; }

        /// <summary>
        /// 快筛按格式签名否定、未做完整解密的 not-found 目标数（是 <see cref="NotFound"/> 的子集，单独列出便于下游区分「确认没有」与「不确定」）。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Inconclusive { get; set; }
    }

    /// <summary>单个目标的账本条目</summary>
    internal sealed class LedgerTarget
    {
        public string Path { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public LedgerProbe? Probe { get; set; }
        public string? Password { get; set; }
        public string Stage { get; set; } = string.Empty;
        public long Attempts { get; set; }
        public double ElapsedSeconds { get; set; }
        public List<LedgerStage> Stages { get; set; } = [];
        public LedgerExtract? Extract { get; set; }
        public string? Reason { get; set; }

        /// <summary>
        /// 本轮是「按账本续跑」而非真跑：该目标整包跳过（上次已找到）。
        /// 只在 true 时写出——默认 false 的字段写出来只会让账本变长。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Resumed { get; set; }

        /// <summary>
        /// 归档身份（v2）：单文件为整文件 SHA-256 摘要，分卷为整个卷集合（名+长度+内容+顺序）摘要。
        /// <c>-Resume</c> 的整包跳过与阶段跳过都要求它与当前归档一致；缺失即不跳过。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TargetIdentity { get; set; }

        /// <summary>分卷集合清单（v2；单文件或身份算不出时为 null）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LedgerVolume>? Volumes { get; set; }

        /// <summary>
        /// 结论不确定：status 为 not-found，但原因是快筛按格式签名否决整份字典、未逐条完整解密
        /// （<c>-FallbackFullDecode</c> 未开）。为 false 时省略，不影响旧账本与既有消费方。
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Inconclusive { get; set; }
    }

    /// <summary>探测快照（开测前定格，不受测试过程改写）</summary>
    internal sealed class LedgerProbe
    {
        public string Format { get; set; } = "unknown";
        public bool Encrypted { get; set; }
        public bool HeaderEncryption { get; set; }
        public uint Members { get; set; }
        public int Volumes { get; set; }
        public long SizeBytes { get; set; }
    }

    /// <summary>阶梯阶段明细</summary>
    internal sealed class LedgerStage
    {
        public string Name { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public long Attempts { get; set; }
        public double ElapsedSeconds { get; set; }

        /// <summary>实际执行器：fastfilter / gpu / multiprocess / threads / online</summary>
        public string Engine { get; set; } = string.Empty;

        /// <summary>稳定阶段 ID（v2 续跑用；展示名 <see cref="Name"/> 不充当身份）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string StageId { get; set; } = string.Empty;

        /// <summary>阶段输入指纹（v2 续跑用：候选参数/字典内容摘要/阶段目录版本）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string InputFingerprint { get; set; } = string.Empty;

        /// <summary>多进程阶段 worker 异常退出/坏回复次数（M10；0 时省略，兼容旧账本）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int WorkerFailures { get; set; }

        /// <summary>多进程阶段整批重投次数（M10；0 时省略）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RequeuedBatches { get; set; }

        /// <summary>多进程阶段整批重投的密码条数（M10；0 时省略）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RequeuedPasswords { get; set; }

        /// <summary>快筛签名比对的密码条数（fastfilter 阶段；0 时省略）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long FastFilterTested { get; set; }

        /// <summary>快筛命中候选（含无法走快筛的条目）交 7-Zip 完整确认的尝试次数（0 时省略）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long FullDecodeTested { get; set; }

        /// <summary>快筛全否后是否追加了完整解码回退（-FallbackFullDecode；false 省略）</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool FastFilterFallback { get; set; }
    }

    /// <summary>解压结果（未开解压时为 null，而不是「空成功」）</summary>
    internal sealed class LedgerExtract
    {
        public bool Ok { get; set; }
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
        public int Skipped { get; set; }
        public string Destination { get; set; } = string.Empty;
        public string? Error { get; set; }
    }

    /// <summary>
    /// 账本反序列化后的结构校验：JSON 语法有效但结构不合法（null 集合、数组中 null 项、
    /// 未知的 schema 版本）时给出统一判定，让 <c>-Resume</c> 走「无效账本降级为新批次」，
    /// 而不是在后续属性访问处抛未捕获异常。
    /// </summary>
    internal static class LedgerSchema
    {
        /// <summary>可读取的最高 schema 版本；高于它的一律按无效处理（fail-closed，不尝试复用结论）</summary>
        public const int MaxSupportedVersion = ResumeManifest.SchemaVersion;

        /// <summary>校验根文档、全部目标与阶段数组；失败时 <paramref name="reason"/> 为诊断原因（不直接展示给用户）</summary>
        public static bool TryValidate(LedgerDocument? document, out string reason)
        {
            reason = string.Empty;

            if (document is null)
            {
                reason = "document is null";
                return false;
            }

            if (document.SchemaVersion < 0 || document.SchemaVersion > MaxSupportedVersion)
            {
                reason = $"unsupported schemaVersion {document.SchemaVersion}";
                return false;
            }

            if (document.Targets is null)
            {
                reason = "targets is null";
                return false;
            }

            if (document.Targets.Count == 0)
            {
                reason = "targets is empty";
                return false;
            }

            for (int i = 0; i < document.Targets.Count; i++)
            {
                LedgerTarget? target = document.Targets[i];
                if (target is null)
                {
                    reason = $"targets[{i}] is null";
                    return false;
                }

                if (target.Stages is null)
                {
                    reason = $"targets[{i}].stages is null";
                    return false;
                }

                for (int j = 0; j < target.Stages.Count; j++)
                {
                    if (target.Stages[j] is null)
                    {
                        reason = $"targets[{i}].stages[{j}] is null";
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>
    /// 账本构建与原子落盘。写失败只警告一次、不中断整批：
    /// 账本是附加产物，不该让已经在跑的测密因为磁盘满而作废。
    /// </summary>
    internal static class Ledger
    {
        /// <summary>状态口径（与失败清单的 kind 不同：这里是「结果」，那里只记失败）</summary>
        public static string StatusOf(TestOutcome outcome)
        {
            if (outcome.Error is not null)
            {
                return "error";
            }
            if (outcome.Status == StageStatus.Scanned)
            {
                // 扫描没有测密：既不是 found 也不是 not-found，混进两者都会让下游误判
                return "scanned";
            }
            if (!outcome.Encrypted)
            {
                return "skipped";
            }
            if (outcome.Status == StageStatus.PasswordMismatch)
            {
                return "password-mismatch";
            }
            return string.IsNullOrEmpty(outcome.Password) ? "not-found" : "found";
        }

        /// <summary>由本轮全部结果构建文档（纯函数，便于单测；不做 IO）</summary>
        /// <param name="dictionaryFingerprint">
        /// 字典指纹（见 <see cref="ResumePlan.Fingerprint"/>）：<c>-Resume</c> 据此判断「已耗尽」
        /// 的阶段还算不算数。null = 本轮没有字典文件（纯生成式候选），阶段跳过不依赖它。
        /// </param>
        public static LedgerDocument Build(
            IReadOnlyList<TestOutcome> outcomes, Options options, DateTimeOffset started, DateTimeOffset updated,
            string? dictionaryFingerprint = null, LedgerManifest? manifest = null, string? runId = null)
        {
            var document = new LedgerDocument
            {
                Version = Program.VersionText,
                RunId = string.IsNullOrEmpty(runId) ? null : runId,
                SchemaVersion = ResumeManifest.SchemaVersion,
                Manifest = manifest,
                // 与失败清单同一时间口径（UTC + Z）：本地时间会带 +08:00，被 JSON 编码器转义成
                // \u002B，虽然合法但对人和 jq 之外的工具都不好读；需要本地时间看 ElapsedSeconds 即可
                StartedAt = started.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                UpdatedAt = updated.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ElapsedSeconds = Round((updated - started).TotalSeconds),
                Effort = options.Effort?.ToString().ToLowerInvariant() ?? "auto",
                BudgetSeconds = options.BudgetSeconds,
                StrictExitCodes = options.StrictExitCodes,
                Dictionaries = [.. options.DictionaryPaths],
                DictionaryFingerprint = dictionaryFingerprint,
            };

            foreach (TestOutcome outcome in outcomes)
            {
                string status = StatusOf(outcome);
                document.Targets.Add(new LedgerTarget
                {
                    Path = outcome.ArchivePath,
                    Name = Path.GetFileName(outcome.ArchivePath),
                    Status = status,
                    Probe = ToProbe(outcome.Probe),
                    // -RedactPasswords：账本里的命中密码同样脱敏（续跑整包跳过时打印的也是占位符）
                    Password = SecretRedaction.Apply(outcome.Password, options.RedactPasswords),
                    Stage = outcome.Stage,
                    Attempts = outcome.Tested,
                    ElapsedSeconds = Round(outcome.Elapsed.TotalSeconds),
                    Stages = outcome.Stages is { Count: > 0 } stages
                        ? [.. stages.Select(stage => new LedgerStage
                        {
                            Name = stage.Name,
                            Status = stage.Status.ToString(),
                            Attempts = stage.Attempts,
                            ElapsedSeconds = Round(stage.Elapsed.TotalSeconds),
                            Engine = stage.Engine,
                            StageId = stage.StageId,
                            InputFingerprint = stage.InputFingerprint,
                            WorkerFailures = stage.WorkerFailures,
                            RequeuedBatches = stage.RequeuedBatches,
                            RequeuedPasswords = stage.RequeuedPasswords,
                            FastFilterTested = stage.FastFilterTested,
                            FullDecodeTested = stage.FullDecodeTested,
                            FastFilterFallback = stage.FastFilterFallback,
                        })]
                        : [],
                    Extract = outcome.Extract is { } extract
                        ? new LedgerExtract
                        {
                            Ok = extract.Error is null,
                            FileCount = extract.FileCount,
                            TotalBytes = extract.TotalBytes,
                            Skipped = extract.Skipped.Count,
                            Destination = extract.Destination,
                            Error = extract.Error,
                        }
                        : null,
                    Reason = outcome.Error ?? outcome.Extract?.Error,
                    Resumed = outcome.Resumed,
                    TargetIdentity = string.IsNullOrEmpty(outcome.TargetIdentity) ? null : outcome.TargetIdentity,
                    Volumes = outcome.Volumes is { Count: > 0 } volumes
                        ? [.. volumes.Select(volume => new LedgerVolume { Name = volume.Name, Length = volume.Length })]
                        : null,
                    Inconclusive = outcome.Inconclusive && status == "not-found",
                });

                switch (status)
                {
                    case "found":
                        document.Counts.Found++;
                        break;
                    case "not-found":
                        document.Counts.NotFound++;
                        if (outcome.Inconclusive)
                        {
                            document.Counts.Inconclusive++;
                        }
                        break;
                    case "skipped":
                        document.Counts.Skipped++;
                        break;
                    case "password-mismatch":
                        document.Counts.Mismatch++;
                        break;
                    case "scanned":
                        document.Counts.Scanned++;
                        break;
                    default:
                        document.Counts.Error++;
                        break;
                }
            }

            return document;
        }

        /// <summary>
        /// 原子写：同目录临时文件 + 覆盖式改名。中途被杀不会留下半截 JSON
        /// （半截账本比没有账本更糟：解析方会把它当成「本次只有这么多目标」）。
        /// </summary>
        public static void Write(string path, LedgerDocument document)
        {
            string full = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(document, LedgerJsonContext.Default.LedgerDocument);
            string temporary = $"{full}.{Environment.ProcessId}.tmp";

            try
            {
                File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporary, full, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (Exception)
                {
                    // 清理临时文件失败无关紧要：下次写入会用不同的进程号覆盖自己的临时名
                }
            }
        }

        private static LedgerProbe? ToProbe(ArchiveProbe? probe)
        {
            return probe is null ? null : new LedgerProbe
            {
                Format = probe.Format,
                Encrypted = probe.Encrypted,
                HeaderEncryption = probe.HeaderEncryption,
                Members = probe.Members,
                Volumes = probe.Volumes,
                SizeBytes = probe.SizeBytes,
            };
        }

        private static double Round(double seconds) => Math.Round(seconds, 3);
    }

    /// <summary>
    /// 会话级账本写入器：每完成一个目标整体重写一次（大批次按阈值节流，见 <see cref="Add"/>）。
    /// <para>
    /// 为什么按包重写而不是攒到最后：账本最大的用户是「跑了 8 小时被 Ctrl+C / 断电打断」的
    /// 场景，攒到最后等于一次都不落盘。文件是几十 KB 量级，重写成本可以忽略；但目标数上万时
    /// 每次重写都线性变慢（O(N²) 字节），因此目标数超过 <see cref="ThrottleTargetThreshold"/> 时
    /// 改为每 <see cref="ThrottleBatchTargets"/> 个目标或每 <see cref="ThrottleInterval"/> 落盘一次，
    /// 收尾时由调用方 <see cref="Flush"/>。
    /// </para>
    /// </summary>
    internal sealed class LedgerWriter(
        string path, Options options, string? dictionaryFingerprint = null, LedgerManifest? manifest = null, string? runId = null,
        int expectedTargets = 0, Func<DateTimeOffset>? clock = null)
    {
        /// <summary>目标数不超过该值时保持「每目标落盘」（中断最多丢当前一个目标）</summary>
        internal const int ThrottleTargetThreshold = 200;

        /// <summary>大批次下最多攒多少个目标强制落盘一次</summary>
        internal const int ThrottleBatchTargets = 25;

        /// <summary>大批次下两次落盘的最大时间间隔</summary>
        internal static readonly TimeSpan ThrottleInterval = TimeSpan.FromSeconds(5);

        private readonly List<TestOutcome> outcomes = [];
        private readonly DateTimeOffset started = DateTimeOffset.Now;
        private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);
        private DateTimeOffset lastWrite = clock?.Invoke() ?? DateTimeOffset.Now;
        private int pending;
        private bool warned;

        /// <summary>账本路径（测试与提示用）</summary>
        public string Path => path;

        /// <summary>本次批次是否启用大批次节流（目标数 &gt; <see cref="ThrottleTargetThreshold"/>）</summary>
        public bool Throttled => expectedTargets > ThrottleTargetThreshold;

        /// <summary>
        /// 追加一个结果：常规批次立即落盘；大批次攒够 <see cref="ThrottleBatchTargets"/> 个
        /// 或距上次落盘超过 <see cref="ThrottleInterval"/> 才落盘（失败只警告一次）。
        /// </summary>
        public void Add(TestOutcome outcome)
        {
            outcomes.Add(outcome);
            pending++;

            if (Throttled && pending < ThrottleBatchTargets && now() - lastWrite < ThrottleInterval)
            {
                return;
            }

            Flush();
        }

        /// <summary>把尚未落盘的结果写出（没有待写内容时不触碰文件）</summary>
        public void Flush()
        {
            if (pending == 0)
            {
                return;
            }

            pending = 0;
            lastWrite = now();

            try
            {
                Ledger.Write(path, Ledger.Build(outcomes, options, started, now(), dictionaryFingerprint, manifest, runId));
            }
            catch (Exception ex)
            {
                if (warned)
                {
                    return;
                }

                warned = true;
                Ui.WriteWarning(string.Format(Resources.LedgerWriteFailed, ex.Message));
            }
        }
    }

    /// <summary>Json 源生成：账本序列化不依赖反射，IL 裁剪后可用（AOT 冒烟会兜住遗漏）</summary>
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(LedgerDocument))]
    internal partial class LedgerJsonContext : JsonSerializerContext
    {
    }
}
