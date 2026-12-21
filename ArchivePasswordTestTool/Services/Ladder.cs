using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool
{
    /// <summary>阶段状态（archpass CrackStatus 对齐，另加 PasswordMismatch 供 -Expect）</summary>
    internal enum StageStatus
    {
        Found,
        Exhausted,

        /// <summary>
        /// 快筛按文件格式签名否决了整份字典、未做逐条完整解密（-FallbackFullDecode 未开）。
        /// 与 Exhausted 区分开：结论是「不确定」，不是「确认密码不在字典里」。
        /// </summary>
        ExhaustedBySignature,
        Timeout,
        Error,
        Skipped,
        Interrupted,
        PasswordMismatch,

        /// <summary>只读扫描（-Scan）：探测过、没有测密，既非命中也不是未找到</summary>
        Scanned,
    }

    /// <summary>
    /// 单阶段结果。<paramref name="Engine"/> 记录这一阶段实际用的执行器
    /// （fastfilter / gpu / multiprocess / threads / online）——排查「为什么这包慢」
    /// 时第一个要看的就是它，而进程内模式从外部看不出来。
    /// </summary>
    internal sealed record StageOutcome(
        string Name, StageStatus Status, long Attempts, TimeSpan Elapsed, string? Password,
        string Engine = "",
        string StageId = "",
        string InputFingerprint = "",
        int WorkerFailures = 0,
        int RequeuedBatches = 0,
        int RequeuedPasswords = 0,
        long FastFilterTested = 0,
        long FullDecodeTested = 0,
        bool FastFilterFallback = false);

    /// <summary>整条阶梯结果</summary>
    internal sealed record LadderOutcome(
        StageStatus Status, string? Password, string Stage, long Attempts,
        IReadOnlyList<StageOutcome> Stages, string? Error);

    /// <summary>阶段预算：尝试数软上限 + 时间上限</summary>
    internal readonly record struct StageLimits(long? MaxAttempts, TimeSpan? TimeLimit);

    /// <summary>阶梯档位</summary>
    internal enum Effort
    {
        Quick,
        Standard,
        Deep,
    }

    /// <summary>
    /// 一级阶梯：名称 + 游标工厂（重跑时新建而非复用）+ 预算 + 总量。
    /// <para>
    /// <see cref="FastFilterEligible"/> 为真表示这一级是「原样字典」——候选集就是
    /// 字典里的字符串本身（不含变形），因此可以用格式签名快筛替代完整解密
    /// （见 Runner.FastFilter）。派生阶段（wordlist-rules、掩码、日期等）不标：
    /// 它们的候选同样任意，但上游快筛只覆盖原样字典，把变形候选也算进来会放大漏判面。
    /// </para>
    /// <para>
    /// <see cref="Mask"/> 非空表示这一级的候选全部来自掩码：可以整条交给 hashcat
    /// （<c>-a 3</c>）在 GPU 上生成，不必经 CPU 展开后逐条经 stdin 灌入。
    /// </para>
    /// </summary>
    internal sealed record LadderStage(
        string Name,
        Func<ICandidateCursor> Factory,
        StageLimits Limits,
        long? Total,
        bool FastFilterEligible = false,
        MaskSpec? Mask = null,
        string StageId = "",
        string InputFingerprint = "");

    /// <summary>
    /// 回退阶梯构建（archpass strategies.default_stages 对齐，v3 定稿）：
    /// 显式候选（-p/-Mask/-Range/-Incremental/-Builtin）最先；其后按 effort 升级。
    /// wordlist-rules 默认 lower/upper/capitalize/leet 且 include_original=false（修掉 archpass 重测正本的缺陷）；
    /// 显式给了 -Rules 时按用户规则（-Rules 必须配 -D，由 Options.Parse 前置校验）。
    /// </summary>
    internal static class Ladder
    {
        /// <summary>effort 档判定用的 ZIP AES 字典阈值（与 GPU 回本点常量语义独立，勿共用）</summary>
        private const long EffortAesDictThreshold = 500_000;

        private static readonly string[] WordlistRules = ["lower", "upper", "capitalize", "leet"];

        public static Effort ParseEffort(string? value)
        {
            return (value ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "quick" => Effort.Quick,
                "standard" => Effort.Standard,
                "deep" => Effort.Deep,
                "" => Effort.Standard, // 占位，实际由 DefaultEffort 覆盖
                _ => throw new ArgumentException($"unknown effort '{value}' (choose from quick, standard, deep)"),
            };
        }

        /// <summary>按格式取默认档（v3 §4.3.3）：ZipCrypto=standard；ZIP AES=standard(&lt;50万)/quick；7z/RAR=quick</summary>
        public static Effort DefaultEffort(ArchiveInfo info, string archivePath, long dictionaryCount)
        {
            if (FormatCapabilities.For(info.Type).DefaultEffort == DefaultEffortRule.Zip)
            {
                bool aes = ZipAesHashReader.TryRead(archivePath, out _, out _);
                if (aes)
                {
                    return dictionaryCount < EffortAesDictThreshold ? Effort.Standard : Effort.Quick;
                }
                return Effort.Standard;
            }

            return Effort.Quick;
        }

        /// <summary>
        /// 构建阶段表。dictionary 为 null 时跳过 wordlist/wordlist-rules。
        /// NoFallback 时只保留显式候选（含 -D 词表），不升级；一个都没有则返回空（调用方报错）。
        /// </summary>
        public static List<LadderStage> Build(Options options, ArchiveInfo info, PasswordDictionary? dictionary, string archivePath)
        {
            var stages = new List<LadderStage>();
            long dictCount = dictionary?.WordCount ?? 0;

            // 阶段输入指纹的外部上下文：字典内容摘要（空字典/无字典为空串）。
            // 算不出来（文件消失等）时内容指纹为 null → 续跑侧 fail-closed（不会误跳过）。
            string dictContext = dictionary?.ContentFingerprint ?? string.Empty;

            // ① 显式候选最先（-p/-Mask/-Range/-Incremental/-Builtin）
            foreach (ICandidateSource source in options.BuildExplicitSources())
            {
                stages.Add(FromSource(source.Name, source, new StageLimits(null, null), source.Name, context: string.Empty));
            }

            // ② -D 词表作为 wordlist 阶段（无论是否 NoFallback）
            if (dictionary is not null)
            {
                stages.Add(new LadderStage(
                    "wordlist",
                    () => { dictionary.Reset(null); return new MaterializedCursor(dictionary); },
                    new StageLimits(null, TimeSpan.FromSeconds(600)),
                    dictCount,
                    FastFilterEligible: true,
                    StageId: "wordlist",
                    InputFingerprint: ResumeManifest.DictionaryStageInputFingerprint("wordlist", dictContext)));
            }

            if (options.NoFallback)
            {
                return stages;
            }

            Effort effort = options.Effort ?? DefaultEffort(info, archivePath, dictCount);

            // ③ wordlist-rules（复用内存词表快照，不带原词）
            if (dictionary is not null)
            {
                string[] ruleSet = options.Rules.Count > 0 ? [.. options.Rules] : WordlistRules;
                var rules = new RulesSource(new DictionarySnapshotSource(dictionary), ruleSet, includeOriginal: false);
                stages.Add(FromSource("wordlist-rules", rules, new StageLimits(null, TimeSpan.FromSeconds(600)),
                    "wordlist-rules", context: dictContext));
            }

            // ④ 内置库（quick 起）
            stages.Add(FromSource("common", BuiltinLibraries.AsSource("common"), Sec(60), "common"));
            stages.Add(FromSource("common-zh", BuiltinLibraries.AsSource("common-zh"), Sec(60), "common-zh"));
            stages.Add(FromSource("keyboard", BuiltinLibraries.AsSource("keyboard"), Sec(60), "keyboard"));

            // ⑤ standard 起
            if (effort is Effort.Standard or Effort.Deep)
            {
                stages.Add(FromSource("dates", new DateSource(1970, 2035), Sec(120), "dates"));
                stages.Add(FromSource("pin-4", new NumericRangeSource(0, 9999, width: 4), Sec(30), "pin-4"));
                stages.Add(FromSource("mask-llll", new MaskSource("?l?l?l?l"), Sec(60), "mask-llll"));
                stages.Add(FromSource("pin-6", new NumericRangeSource(0, 999999, width: 6), Sec(180), "pin-6"));
            }

            // ⑥ deep
            if (effort is Effort.Deep)
            {
                stages.Add(FromSource("mask-dddddd", new MaskSource("?d?d?d?d?d?d"), Sec(300), "mask-dddddd"));
                stages.Add(FromSource("mask-word-dd", new MaskSource("?u?l?l?l?l?d?d"), Sec(900), "mask-word-dd"));
                stages.Add(FromSource("incremental-4", new IncrementalSource(Options.DefaultIncrementalCharset, 1, 4), Sec(900), "incremental-4"));
            }

            return stages;
        }

        private static StageLimits Sec(int seconds) => new(null, TimeSpan.FromSeconds(seconds));

        private static LadderStage FromSource(
            string name, ICandidateSource source, StageLimits limits, string stageId, string context = "")
        {
            string fingerprint = ResumeManifest.StageInputFingerprint(stageId, source, context);
            return new LadderStage(name, () => new StreamingCursor(source), limits, source.Total,
                Mask: source is MaskSource mask ? MaskSpec.From(mask) : null,
                StageId: stageId,
                InputFingerprint: fingerprint);
        }
    }
}