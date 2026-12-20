using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Hashcat;
using ArchivePasswordTestTool.Proof;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>单个压缩包的测试任务：归档路径 + 可复用的字典（生成源-only 时为 null）+ 本轮选项 + 归档身份（续跑/账本用，可空）</summary>
    internal sealed record TestJob(
        string ArchivePath, PasswordDictionary? Dictionary, Options Options, ArchiveIdentity? Identity = null);

    /// <summary>
    /// 归档的只读探测快照。开测前一次性取好，供账本（-Json）等机器可读输出使用：
    /// 账本消费方关心「这是什么包」而不是「程序怎么测的」，因此不复用 ArchiveInfo 的
    /// 可变标志位（它会在测试过程中被改写，例如 header 加密判定）。
    /// </summary>
    internal sealed record ArchiveProbe(
        string Format,
        bool Encrypted,
        bool HeaderEncryption,
        uint Members,
        int Volumes,
        long SizeBytes);

    /// <summary>
    /// 单个压缩包的测试结果。批量编排（BatchRunner）据此决定汇总、结果落盘与退出码。
    /// Error 非空表示该包未能完成（格式不识别、文件损坏、7z.dll 故障等），其余字段无意义。
    /// </summary>
    internal sealed record TestOutcome(
        string ArchivePath,
        bool Inspected,
        bool Encrypted,
        string? Password,
        long Tested,
        TimeSpan Elapsed,
        string ArchiveHash,
        string? Error,
        ExtractOutcome? Extract = null,
        string Stage = "",
        IReadOnlyList<StageOutcome>? Stages = null,
        StageStatus Status = StageStatus.Exhausted,
        ArchiveProbe? Probe = null,
        bool Resumed = false,
        string TargetIdentity = "",
        IReadOnlyList<LedgerVolume>? Volumes = null,
        IReadOnlyCollection<string>? SkippedStageIds = null,
        FailureKind FailureKind = FailureKind.None)
    {
        public static TestOutcome Failed(string archivePath, string error, FailureKind kind = FailureKind.None) =>
            new(archivePath, false, true, null, 0, TimeSpan.Zero, string.Empty, error, FailureKind: kind);
    }

    /// <summary>
    /// 单个压缩包的测试主流程（S4 回退阶梯）：打开归档 → 在线密码 stage-0 → 按 effort 走阶段表
    /// （每阶段一个游标 × 一组预算）→ 命中即止 → 输出/回传/解压。
    /// 批量循环、参数解析、结果保存与下一轮交互由 BatchRunner 负责。
    /// </summary>
    internal sealed class Runner(TestJob job)
    {
        private static readonly SHA256 HashAlgorithm = SHA256.Create();

        private readonly Options options = job.Options;
        private readonly PasswordDictionary? dictionary = job.Dictionary;
        private readonly string archivePath = job.ArchivePath;
        private readonly Planner planner = new();

        private string archiveHash = string.Empty;
        private bool hashComputed;
        private bool archiveEncrypted = true;

        /// <summary>在线共享用的验证材料：提取一次、查询与回传共用（提取失败即为 null，不再重试）</summary>
        private ProofMaterial? proofMaterial;
        private bool proofMaterialRead;

        private long testedCount;
        private string? foundPassword;
        private ExtractOutcome? extractOutcome;
        private string foundStage = string.Empty;
        private StageStatus ladderStatus = StageStatus.Exhausted;
        private IReadOnlyList<StageOutcome> stageOutcomes = [];
        private readonly List<string> skippedStageIds = [];
        private ArchiveProbe? probe;
        private TimeSpan ladderElapsed;
        private bool gpuBelowThresholdNoted;

        /// <summary>
        /// 本次归档可用的快速判错器（null = 不适用，全部退回完整解密）。
        /// 只在开测前探测一次：探针内部只读文件头部的几 KB，建立后跨阶段复用。
        /// </summary>
        private IPasswordProbe? fastProbe;
        private bool fastFilterNoted;

        // ---- hashcat 后端（2.12）：导出只做一次，各阶段复用；下载需显式同意 ----
        private HashcatExport? hashcatExport;
        private bool hashcatExportResolved;
        private bool hashcatUnavailableNoted;
        private bool gpuOfferAsked;

        private const long UiRefreshIntervalMilliseconds = 50;
        private long lastUiRefreshTicks;

        public TestOutcome Run(bool saveResults, IReadOnlyDictionary<string, string>? completedStages = null)
        {
            try
            {
                return RunCore(saveResults, completedStages);
            }
            catch (Exception ex)
            {
                return TestOutcome.Failed(archivePath, ex.Message, FailureClassifier.Classify(ex));
            }
            finally
            {
                planner.DisposeAll();
            }
        }

        private TestOutcome RunCore(bool saveResults, IReadOnlyDictionary<string, string>? completedStages = null)
        {
            bool onlineEnabled = Sync.IsConfigured(options.OnlineServiceUrl);

            // 分卷断档 / 截断必须在开测前拦下：缺中间卷时 7-Zip 对每个候选都报数据错误，
            // 最终输出「未找到正确的解压密码」（退出码 0），把「包不完整」误报成「字典里没这个词」。
            ArchiveChecks.EnsureComplete(archivePath);

            using var archiveContext = new ArchiveContext(options.SevenZipDllPath, archivePath, password: null);
            var archiveInfo = archiveContext.Info;

            // 账本用的探测快照：在这里定格，之后 ArchiveInfo 的加密标志会被测试过程改写
            probe = ArchiveChecks.Probe(archiveInfo, archivePath);

            // 显式要求时把归档部分单独拷出来。放在加密判断之前：
            // 「这个文件里哪部分才是归档」与加不加密无关，未加密的包同样值得导出一份
            if (options.SeparateArchive)
            {
                TrySeparateArchive();
            }

            if (!archiveInfo.IsEncrypted)
            {
                archiveEncrypted = false;
                AnsiConsole.WriteLine(string.Format(Resources.ArchiveNotEncrypted, archivePath));
                if (saveResults)
                {
                    ComputeArchiveHash();
                }
                ladderStatus = StageStatus.Skipped;
                return BuildOutcome(inspected: true);
            }

            // 在线共享密码：作为独立 stage-0 最先测一次（不注入后续阶段）。
            // 索引键是材料算出的 id，不是整文件哈希——所以这里只读归档头（≤1 MiB），
            // 不再把几十 GB 的包整个读一遍。
            string? onlinePassword = null;
            if (options.QueryOnline)
            {
                if (onlineEnabled)
                {
                    ProofMaterial? material = ReadProofMaterial();
                    if (material is null)
                    {
                        AnsiConsole.MarkupLine($"[grey]{Resources.OnlineMaterialUnavailable}[/]");
                    }
                    else
                    {
                        onlinePassword = Sync.RequestOnlinePassword(options.OnlineServiceUrl, material, authorized: options.QueryOnline);
                    }
                }
                else
                {
                    // 未配置服务：只提示一次，不去提取材料（读头虽然便宜，但没必要）
                    AnsiConsole.MarkupLine($"[grey]{Resources.OnlineNotConfigured}[/]");
                }
            }

            if (archiveInfo.IsHeaderEncryption)
            {
                Ui.WriteWarning(Resources.FullyEncryptedArchiveWarning);
            }

            // 非 UTF-8 字典提示（仅字典路径）
            if (dictionary is not null)
            {
                foreach (var source in dictionary.Sources)
                {
                    if (source.Encoding.CodePage != Encoding.UTF8.CodePage)
                    {
                        string message = string.Format(Resources.DictionaryEncodingDetected, source.Encoding.WebName);
                        if (dictionary.Sources.Count > 1)
                        {
                            message += $" [{source.Path}]";
                        }
                        Ui.WriteWarning(message);
                    }
                }
            }

            var stages = Ladder.Build(options, archiveInfo, dictionary, archivePath);

            // -Resume：只跳过「稳定 StageId + 本轮阶段输入指纹」都与上一轮 Exhausted 记录一致的阶段
            // （校验由 ResumePlan / BatchRunner 完成，见 Resume.cs 的三层指纹）。
            // 过滤后为空说明「这一包能做的上一轮都做完了」，据此返回未找到，
            // 而不是抛「无候选源」——那会把一次正常的续跑报成错误。
            if (completedStages is { Count: > 0 })
            {
                var kept = new List<LadderStage>(stages.Count);
                var skippedNames = new List<string>();
                foreach (LadderStage stage in stages)
                {
                    if (!string.IsNullOrEmpty(stage.StageId)
                        && completedStages.TryGetValue(stage.StageId, out string? previousInput)
                        && string.Equals(previousInput, stage.InputFingerprint, StringComparison.Ordinal))
                    {
                        skippedStageIds.Add(stage.StageId);
                        skippedNames.Add(stage.Name);
                    }
                    else
                    {
                        kept.Add(stage);
                    }
                }

                if (skippedNames.Count > 0)
                {
                    Ui.WriteNote(string.Format(
                        Resources.ResumeStageSkipped, skippedNames.Count, string.Join(", ", skippedNames)));
                }

                stages = kept;
            }

            // 过滤后为空是合法的续跑终点（该包能做的上一轮都做完了），交给后面的
            // 空循环按 Exhausted 收尾；这里只拦「一开始就没有任何候选源」的真配置错误
            if (stages.Count == 0 && completedStages is not { Count: > 0 })
            {
                throw new InvalidOperationException(Resources.NoCandidateSource);
            }

            // 快速判错器只探测一次，供「原样字典」阶段复用。
            // 预算模式（-Budget）下不启用：快筛的并行循环不可中断，会让时间预算失效
            fastProbe = dictionary is not null && options.BudgetSeconds is null && FastFilter.IsEnabled
                ? PasswordProbeFactory.TryCreate(archivePath, archiveInfo)
                : null;

            // 慢速完整解码预警（仅存储 + 未加密文件名）：预计 ≥ 1 小时才提示一次
            if (dictionary is not null)
            {
                Ui.WarnSlowFullDecodeIfNeeded(archiveInfo, dictionary.WordCount);
            }

            var outcomes = new List<StageOutcome>();
            var ladderWatch = Stopwatch.StartNew();
            long totalAttempts = 0;
            bool budgetHit = false;
            bool lastTimedOut = false;
            string? error = null;

            // stage-0：在线密码
            if (!string.IsNullOrEmpty(onlinePassword))
            {
                StageOutcome online = TestOnline(onlinePassword, archiveInfo, archiveContext);
                outcomes.Add(online);
                totalAttempts += online.Attempts;
                if (online.Status == StageStatus.Found)
                {
                    foundPassword = online.Password;
                    foundStage = online.Name;
                    ladderStatus = StageStatus.Found;
                }
            }

            // 阶梯阶段
            if (foundPassword is null)
            {
                foreach (LadderStage stage in stages)
                {
                    double? remaining = null;
                    if (options.BudgetSeconds is double budget)
                    {
                        remaining = budget - ladderWatch.Elapsed.TotalSeconds;
                        if (remaining <= 0)
                        {
                            budgetHit = true;
                            break;
                        }
                    }

                    StageLimits limits = stage.Limits;
                    if (remaining is double r)
                    {
                        double seconds = limits.TimeLimit is TimeSpan t ? Math.Min(t.TotalSeconds, r) : r;
                        limits = limits with { TimeLimit = TimeSpan.FromSeconds(seconds) };
                    }

                    Ui.WriteNote(string.Format(Resources.StageStarting, stage.Name));
                    StageOutcome outcome = ExecuteStage(stage, archiveInfo, archiveContext, limits, remaining);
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
                        error = string.Format(Resources.StageFailed, stage.Name);
                        foundStage = stage.Name;
                        break;
                    }
                    if (outcome.Status == StageStatus.Timeout && options.BudgetSeconds is not null)
                    {
                        budgetHit = ladderWatch.Elapsed.TotalSeconds >= options.BudgetSeconds.Value;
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

            ladderWatch.Stop();
            ladderElapsed = ladderWatch.Elapsed;
            testedCount = totalAttempts;
            stageOutcomes = outcomes;

            // -Expect / -ExpectFile 校验：不一致记 PasswordMismatch，仍如实输出实际密码
            string? expect = ResolveExpect();
            if (expect is not null && foundPassword is not null
                && !string.Equals(foundPassword, expect, StringComparison.Ordinal))
            {
                ladderStatus = StageStatus.PasswordMismatch;
            }

            Ui.WriteOutcome(
                !string.IsNullOrEmpty(foundPassword),
                archivePath,
                dictionary?.DisplayPath ?? "(generated)",
                foundPassword,
                ladderWatch.Elapsed,
                testedCount);

            if (string.IsNullOrEmpty(foundPassword))
            {
                ConsoleTitle.ShowNotFound();
            }
            else
            {
                ConsoleTitle.ShowFound();
            }

            if (!string.IsNullOrEmpty(foundPassword) && options.ReportOnline && onlineEnabled)
            {
                if (foundStage == OnlineStageName)
                {
                    // 密码本来就是这个服务端给的：回传只会把它自己写的记录再写一遍，
                    // 却要付一次 4 GiB / 数十秒的工作量证明。命中即跳过。
                    AnsiConsole.MarkupLine($"[grey]{Resources.OnlineReportSkippedFromServer}[/]");
                }
                else
                {
                    ProofMaterial? material = ReadProofMaterial();
                    if (material is null)
                    {
                        AnsiConsole.MarkupLine($"[grey]{Resources.OnlineMaterialUnavailable}[/]");
                    }
                    else
                    {
                        Sync.ReportFoundPassword(options.OnlineServiceUrl, material, foundPassword, found: true, authorized: options.ReportOnline);
                    }
                }
            }

            if (options.ExtractEnabled && !string.IsNullOrEmpty(foundPassword))
            {
                string root = options.ExtractRoot ?? Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
                string destination = Path.Combine(root, Options.ArchiveStem(archivePath));
                extractOutcome = ArchiveContext.Extract(
                    options.SevenZipDllPath,
                    archivePath,
                    foundPassword,
                    destination,
                    new ExtractOptions(
                        options.ExtractOverwrite,
                        SkipUnsafeMembers: !options.StrictMembers,
                        Limits: ExtractLimits.FromOptions(options)));

                if (extractOutcome.Error is not null)
                {
                    Ui.WriteWarning(string.Format(Resources.ExtractFailedLine, extractOutcome.Error));
                }
                else
                {
                    Ui.WriteNote(string.Format(Resources.ExtractNoteSuccess, extractOutcome.FileCount, extractOutcome.Destination));
                }
            }

            if (saveResults)
            {
                ComputeArchiveHash();
            }

            return BuildOutcome(inspected: true);
        }

        /// <summary>stage-0 的名字：密码来自服务端时据此跳过回传（回传自己刚拿到的记录毫无意义）</summary>
        private const string OnlineStageName = "online";

        /// <summary>stage-0：单独测试在线密码（header 加密需按密码重开）</summary>
        private StageOutcome TestOnline(string password, ArchiveInfo info, ArchiveContext context)
        {
            var watch = Stopwatch.StartNew();
            bool ok;
            try
            {
                if (info.IsHeaderEncryption)
                {
                    using var reopened = new ArchiveContext(options.SevenZipDllPath, archivePath, password, info);
                    ok = reopened.TestPassword(password);
                }
                else
                {
                    ok = context.TestPassword(password);
                }
            }
            catch (ArchivePasswordException)
            {
                ok = false;
            }
            watch.Stop();
            return new StageOutcome(OnlineStageName, ok ? StageStatus.Found : StageStatus.Exhausted, 1, watch.Elapsed, ok ? password : null, "online", OnlineStageName);
        }

        /// <summary>解析期望答案：-Expect 优先，其次 -ExpectFile 中匹配本包文件名的一行</summary>
        private string? ResolveExpect()
        {
            if (options.Expect is not null)
            {
                return options.Expect;
            }

            if (options.ExpectFile is not string path)
            {
                return null;
            }

            // 参数阶段已确认文件存在且有可用行；这里仍按「读不到」降级，
            // 覆盖「解析后文件被删/被改」的竞态，不因此让主流程失败
            if (!ExpectAnswers.TryLoad(path, out ExpectAnswers answers))
            {
                return null;
            }

            string fileName = Path.GetFileName(archivePath);
            string? expected = answers.Find(fileName);
            if (expected is null && foundPassword is not null)
            {
                // 找到了密码、期望文件里却没有这个包：不静默跳过，「校验通过」不能是假象
                Ui.WriteWarning(string.Format(Resources.ExpectFileEntryMissing, fileName));
            }

            return expected;
        }

        /// <summary>
        /// 执行一个阶段：选模式（GPU/多进程/线程）→ 跑 → 归一为 StageOutcome。
        /// GPU 仅对「原样字典」与「掩码」阶段启用；默认快筛优先，-UseHashcat 时字典阶段 GPU 先于快筛。
        /// GPU 仅「到点」（调用方 CancellationToken 触发）记 Timeout；退出码 4（显存/运行错误）与
        /// 不可用/复核失败一律回退 CPU；是否下载 hashcat 只由本方法按规则决定（重定向/CI 绝不下载）。
        /// </summary>
        private StageOutcome ExecuteStage(LadderStage stage, ArchiveInfo info, ArchiveContext context, StageLimits limits, double? remaining)
        {
            var watch = Stopwatch.StartNew();
            long? total = stage.Total;
            long countForPlan = total ?? long.MaxValue;
            long testedOffset = 0;

            bool wordlistStage = stage.FastFilterEligible && stage.Mask is null;
            bool maskStage = stage.Mask is not null;
            bool explicitGpu = options.UseHashcat && !options.HashcatDisabled;

            bool gpuBudgetOk = remaining is null || remaining >= 30;
            bool singleSourceDictionary = dictionary is { Sources.Count: 1 };
            bool gpuThresholdMet = wordlistStage
                ? singleSourceDictionary && Planner.GpuWouldBeUsed(info, dictionary!.WordCount)
                : maskStage && stage.Total is long keyspace && Planner.GpuWouldBeUsed(info, keyspace);
            bool gpuCandidate = !options.HashcatDisabled
                && gpuBudgetOk
                && Planner.IsGpuStageEligible(wordlistStage, maskStage, singleSourceDictionary, explicitGpu, gpuThresholdMet);

            // 快筛：只替换「原样字典」这一级（FastFilterEligible）。
            // 命中者一律交 7-Zip 权威确认，签名匹配本身从不作为「找到密码」的依据；
            // 全被签名否决时默认就此认定字典里没有（与上游同口径，理由是完整复核要付
            // 整个字典的解密代价），要彻底复核时加 -FallbackFullDecode。
            // -UseHashcat 时 GPU 先于快筛：这一级不走快筛，直接交给 hashcat。
            bool skipFastFilter = explicitGpu && gpuCandidate && wordlistStage;
            if (fastProbe is not null && stage.FastFilterEligible && !skipFastFilter)
            {
                (string? fastFound, long fastTested) = RunFastFilter(stage, info, fastProbe, total);
                if (fastFound is not null)
                {
                    watch.Stop();
                    return new StageOutcome(stage.Name, StageStatus.Found, fastTested, watch.Elapsed, fastFound, "fastfilter", stage.StageId, stage.InputFingerprint);
                }

                if (!options.FallbackFullDecode)
                {
                    watch.Stop();
                    Ui.WriteWarning(Resources.FastFilterExhausted);
                    return new StageOutcome(stage.Name, StageStatus.Exhausted, fastTested, watch.Elapsed, null, "fastfilter", stage.StageId, stage.InputFingerprint);
                }

                Ui.WriteNote(Resources.FastFilterFallback);
                testedOffset = fastTested;
            }

            using var cts = new CancellationTokenSource();
            if (limits.TimeLimit is TimeSpan tl)
            {
                cts.CancelAfter(tl);
            }

            HashcatExport? export = null;
            bool gpuReady = false;
            bool allowDownload = false;
            string gpuReason = string.Empty;

            if (gpuCandidate)
            {
                export = ResolveHashcatExport(info);
                if (!export.IsSupported)
                {
                    if (!hashcatUnavailableNoted)
                    {
                        Ui.WriteNote(string.Format(Resources.HashcatExplicitUnavailable, export.Detail ?? export.Reason.ToString()));
                        hashcatUnavailableNoted = true;
                    }
                }
                else
                {
                    allowDownload = DecideGpuDownload(explicitGpu, out gpuReason);
                    gpuReady = HashcatInstallLocator.Locate().Success || allowDownload;
                    if (!gpuReady && string.IsNullOrEmpty(gpuReason))
                    {
                        gpuReason = Resources.HashcatNotInstalled;
                    }
                }
            }

            // 格式可加速但字典低于阈值：整包只提示一次，避免用户误以为 GPU 坏了
            // （掩码阶段不比「字典行数」，不打印这句话，否则会把键空间说成字典）
            if (!options.HashcatDisabled && wordlistStage && !explicitGpu
                && singleSourceDictionary && IsHashcatFormat(info) && dictionary is not null
                && dictionary.WordCount < Planner.GpuMinPasswordsFor(info) && !gpuBelowThresholdNoted)
            {
                Ui.WriteNote(string.Format(Resources.GpuBelowThreshold, dictionary.WordCount, Planner.GpuMinPasswordsFor(info)));
                gpuBelowThresholdNoted = true;
            }

            if (!gpuReady && gpuCandidate && !string.IsNullOrEmpty(gpuReason) && !hashcatUnavailableNoted)
            {
                Ui.WriteNote(gpuReason);
                hashcatUnavailableNoted = true;
            }

            var (mode, workerCount, threadParallelism, _) = planner.Plan(
                options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady, explicitGpu);

            using ICandidateCursor cursor = stage.Factory();
            string? found = null;
            long tested = 0;
            bool timedOut = false;
            bool failed = false;
            string engine = "threads";

            if (mode == ExecutionMode.Gpu && export is not null)
            {
                HashcatSessionResult result = stage.Mask is MaskSpec mask
                    ? RunGpuMask(export, info, mask, context, total, cts.Token, allowDownload)
                    : RunGpu(export, info, context, total, cts.Token, allowDownload);

                found = result.Password;
                tested = result.Tested;
                engine = "gpu";

                if (result.Attempt == HashcatAttempt.TimedOut)
                {
                    timedOut = true;
                }
                else if (result.Attempt is HashcatAttempt.Failed or HashcatAttempt.Unavailable)
                {
                    Ui.WriteWarning(string.Format(Resources.HashcatFailedFallback, result.Error ?? Resources.HashcatFailedGeneric));
                    using ICandidateCursor cpuCursor = stage.Factory();
                    var cpuPlan = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady: false);
                    if (cpuPlan.Mode == ExecutionMode.MultiProcess)
                    {
                        (found, tested, timedOut) = RunMultiProcess(cpuCursor, total, cpuPlan.WorkerCount, cts.Token);
                        engine = "multiprocess";
                    }
                    else
                    {
                        (found, tested, timedOut) = RunThreaded(info, cpuCursor, total, cpuPlan.ThreadParallelism, cts.Token);
                        engine = "threads";
                    }
                }
            }
            else if (mode == ExecutionMode.MultiProcess)
            {
                (found, tested, timedOut) = RunMultiProcess(cursor, total, workerCount, cts.Token);
                engine = "multiprocess";
            }
            else
            {
                (found, tested, timedOut) = RunThreaded(info, cursor, total, threadParallelism, cts.Token);
                engine = "threads";
            }

            watch.Stop();
            StageStatus status = found is not null ? StageStatus.Found
                : failed ? StageStatus.Error
                : timedOut ? StageStatus.Timeout
                : StageStatus.Exhausted;
            return new StageOutcome(stage.Name, status, tested + testedOffset, watch.Elapsed, found, engine, stage.StageId, stage.InputFingerprint);
        }

        /// <summary>归档能否走 hashcat 导出（8 模式格式集；是否真有可验证流由导出器判定）</summary>
        private static bool IsHashcatFormat(ArchiveInfo info) =>
            info.Type == SevenZipGuids.CLSID_CFormat7z
            || info.Type == SevenZipGuids.CLSID_CFormatZip
            || info.Type == SevenZipGuids.CLSID_CFormatRar
            || info.Type == SevenZipGuids.CLSID_CFormatRar5;

        /// <summary>
        /// 是否允许本次运行下载 hashcat，以及决定是否弹一次下载提议。
        /// 规则：-UseHashcat 显式允许；已定位到可用 hashcat 不弹新提议；仅「尚无可用 hashcat
        /// （NotInstalled）+ 交互终端 + 有硬件显卡 + 进程内尚未回答过」才弹一次（默认 N）；
        /// 输入/输出重定向与 CI 绝不下载。旧手动版本过旧/缺模式不自动提议（可见报错后回退 CPU）。
        /// </summary>
        private bool DecideGpuDownload(bool explicitGpu, out string reason)
        {
            reason = string.Empty;
            HashcatLocateResult located = HashcatInstallLocator.Locate();
            if (located.Success)
            {
                return false;
            }

            if (explicitGpu)
            {
                // 显式 -UseHashcat：允许走安装器（下载失败时由后端返回可见原因）
                return true;
            }

            if (located.Status == HashcatLocateStatus.NotInstalled
                && !gpuOfferAsked
                && !HashcatDownloadConsent.Answered
                && IsInteractiveTerminal())
            {
                gpuOfferAsked = true;
                HashcatDeviceInfo device = SafeDetectDevice();
                if (device.HasHardwareAdapter)
                {
                    Ui.WriteNote(string.Format(Resources.HashcatOfferDetail, device.Name));
                    bool approved = InteractivePrompts.ConfirmSingleKey(Resources.HashcatOfferPrompt, defaultYes: false);
                    HashcatDownloadConsent.Record(approved);
                }
            }

            if (HashcatDownloadConsent.Approved)
            {
                return true;
            }

            reason = located.Error ?? Resources.HashcatNotInstalled;
            return false;
        }

        private static bool IsInteractiveTerminal() =>
            !Console.IsInputRedirected
            && !Console.IsOutputRedirected
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

        private static HashcatDeviceInfo SafeDetectDevice()
        {
            try
            {
                return HashcatDeviceProbe.Detect();
            }
            catch (Exception)
            {
                return HashcatDeviceInfo.None;
            }
        }

        private HashcatExport ResolveHashcatExport(ArchiveInfo info)
        {
            if (!hashcatExportResolved)
            {
                hashcatExportResolved = true;
                try
                {
                    hashcatExport = HashcatExporter.TryExport(VolumeSet.CollectPaths(archivePath), info);
                }
                catch (Exception ex)
                {
                    hashcatExport = HashcatExport.Unsupported(HashcatUnsupportedReason.StructureUnreadable, ex.Message);
                }
            }

            return hashcatExport!;
        }

        /// <summary>命中候选的权威复核：普通加密直接复用上下文；header 加密必须按候选重开上下文。</summary>
        private Func<string, bool> CreateConfirm(ArchiveInfo info, ArchiveContext context)
        {
            return candidate =>
            {
                if (!info.IsHeaderEncryption)
                {
                    return context.TestPassword(candidate);
                }

                try
                {
                    using var fresh = new ArchiveContext(options.SevenZipDllPath, archivePath, candidate, info);
                    return fresh.TestPassword(candidate);
                }
                catch (ArchivePasswordException)
                {
                    return false;
                }
            };
        }
        /// <summary>
        /// 快筛整个「原样字典」阶段：逐候选只做格式签名判定（ZipCrypto 档是解 12 字节头 +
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
        private (string? Found, long Tested) RunFastFilter(
            LadderStage stage, ArchiveInfo info, IPasswordProbe probe, long? total)
        {
            if (!fastFilterNoted)
            {
                // 说明「为什么这次跑得快」：用户看到「已测试 2500000 / 2 秒」时需要一句解释，
                // 否则会怀疑程序没真测
                Ui.WriteNote(string.Format(Resources.FastFilterStarting, probe.ContentFormat));
                fastFilterNoted = true;
            }

            // 快筛是纯 CPU 的密钥派生，SMT 有效：用逻辑核数（与上游实测一致），
            // 仍受 APTT_PARALLELISM 总并发上限约束
            int parallelism = ParallelismLimit.Apply(Math.Max(1, Environment.ProcessorCount));
            long tested = 0;
            string? found = null;

            using ICandidateCursor cursor = stage.Factory();
            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                while (found is null)
                {
                    FastFilterResult result = FastFilter.Run(probe, cursor, parallelism, delta =>
                    {
                        long current = Interlocked.Add(ref tested, delta);

                        // 与完整测密同一套节流：回调来自多个工作线程，界面按固定节奏刷新
                        if (TryAcquireUiRefresh())
                        {
                            bar.Value = Math.Min(current, bar.MaxValue);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, current, bar.MaxValue);
                        }
                    });

                    // 超长/非 ASCII 密码走不了快速路径，与命中候选一起交给 7-Zip 权威确认
                    foreach (string candidate in result.Candidates
                        .Concat(result.Unsupported)
                        .Distinct(StringComparer.Ordinal))
                    {
                        if (ConfirmCandidate(info, candidate))
                        {
                            found = candidate;
                            break;
                        }
                    }

                    if (found is null && result.Completed)
                    {
                        bar.Value = bar.MaxValue;
                        break;
                    }
                }
            });

            return (found, Interlocked.Read(ref tested));
        }

        /// <summary>用一次真实的 7-Zip 解包确认候选（探针只覆盖非 header 加密的包）</summary>
        private bool ConfirmCandidate(ArchiveInfo info, string candidate)
        {
            ArchiveContext? context = null;
            try
            {
                context = planner.RentOrCreate(options.SevenZipDllPath, archivePath, info);
                return context.TestPassword(candidate);
            }
            catch (ArchivePasswordException)
            {
                return false;
            }
            finally
            {
                if (context is not null)
                {
                    planner.Return(context);
                }
            }
        }

        /// <summary>
        /// 把归档数据单独拷成 <c>&lt;名称&gt;[clean]&lt;扩展名&gt;</c>（<c>-SeparateArchive</c>）。
        /// <para>
        /// 三种情形明确拒绝而不是尽力而为：分卷（多个文件拼成的流，切出单文件既不符合格式也不符合预期）、
        /// 终点算不出来（该格式尾部无法从结构上确认）、本来就没有夹带数据（写一份等大副本纯属浪费磁盘）。
        /// </para>
        /// </summary>
        private void TrySeparateArchive()
        {
            try
            {
                if (VolumeSet.EnumerateSequence(archivePath).Count > 1)
                {
                    Ui.WriteWarning(Resources.SeparateArchiveMultiVolume);
                    return;
                }

                if (!ArchiveExtent.TryGet(archivePath, out long start, out long end))
                {
                    Ui.WriteWarning(Resources.SeparateArchiveUnknownEnd);
                    return;
                }

                long length = new FileInfo(archivePath).Length;
                if (start == 0 && end >= length)
                {
                    Ui.WriteWarning(Resources.SeparateArchiveNotNeeded);
                    return;
                }

                string target = ArchiveExtent.BuildTargetPath(archivePath);
                ArchiveExtent.Write(archivePath, start, end, target);
                Ui.WriteNote(string.Format(Resources.SeparateArchiveWritten, target));
            }
            catch (Exception ex)
            {
                Ui.WriteWarning(string.Format(Resources.SeparateArchiveFailed, ex.Message));
            }
        }

        private TestOutcome BuildOutcome(bool inspected)
        {
            return new TestOutcome(
                archivePath,
                inspected,
                archiveEncrypted,
                foundPassword,
                testedCount,
                ladderElapsed,
                archiveHash,
                Error: null,
                Extract: extractOutcome,
                Stage: foundStage,
                Stages: stageOutcomes,
                Status: ladderStatus,
                Probe: probe,
                TargetIdentity: job.Identity?.Fingerprint ?? string.Empty,
                Volumes: job.Identity?.Volumes,
                SkippedStageIds: skippedStageIds.Count > 0 ? [.. skippedStageIds] : null);
        }

        private bool TryAcquireUiRefresh()
        {
            long now = Environment.TickCount64;
            long last = Volatile.Read(ref lastUiRefreshTicks);
            if (now - last < UiRefreshIntervalMilliseconds)
            {
                return false;
            }
            return Interlocked.CompareExchange(ref lastUiRefreshTicks, now, last) == last;
        }

        private void ComputeArchiveHash()
        {
            if (hashComputed)
            {
                return;
            }

            using var file = File.OpenRead(archivePath);
            HashAlgorithm.Initialize();
            long fileLength = Math.Max(1, file.Length);

            CreateProgress().Start(ctx =>
            {
                var hashTask = ctx.AddTask(Resources.AnalyzingArchiveInformation, maxValue: fileLength);
                byte[] buffer = new byte[1024 * 1024];
                int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    HashAlgorithm.TransformBlock(buffer, 0, read, null, 0);
                    hashTask.Increment(read);
                    ConsoleTitle.ShowProgress(Resources.TitleAnalyzing, hashTask.Value, hashTask.MaxValue);
                }
                HashAlgorithm.TransformFinalBlock([], 0, 0);
                var hashBytes = HashAlgorithm.Hash!;
                archiveHash = Convert.ToBase64String(hashBytes);
                hashTask.Value = hashTask.MaxValue;
            });

            hashComputed = true;
        }

        /// <summary>
        /// 提取在线共享的验证材料（分卷按逻辑流读）。
        /// <para>
        /// 只读归档头与一小段密文，成本与归档体积无关；失败即返回 null 并由调用方跳过共享——
        /// 没有材料就没有 id，猜一个去查只会得到无意义的 miss。
        /// </para>
        /// </summary>
        private ProofMaterial? ReadProofMaterial()
        {
            if (proofMaterialRead)
            {
                return proofMaterial;
            }

            proofMaterialRead = true;

            try
            {
                var (format, offset) = ArchiveFormatDetector.DetectArchiveFormat(archivePath);
                IReadOnlyList<string> volumes = VolumeSet.EnumeratePresent(archivePath);
                proofMaterial = ProofMaterialReader.TryRead(volumes, format, offset);
            }
            catch (Exception)
            {
                // 材料只是附加能力：读不出来就跳过共享，绝不影响测密
                proofMaterial = null;
            }

            return proofMaterial;
        }

        /// <summary>GPU 字典模式：hashcat 派生密钥，7z.dll 最终确认。</summary>
        private HashcatSessionResult RunGpu(
            HashcatExport export, ArchiveInfo info, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            string dictionaryPath = Path.GetFullPath(dictionary!.Sources[0].Path);
            Func<string, bool> confirm = CreateConfirm(info, context);

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = HashcatBackend.RunDictionary(
                    options.SevenZipDllPath,
                    export,
                    dictionaryPath,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(guessed.Done, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    token);

                if ((result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted) && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });
            return result;
        }

        /// <summary>GPU 掩码模式：hashcat -a 3 生成候选（透传 -Charset1..4 → -1..-4），7z.dll 最终确认。</summary>
        private HashcatSessionResult RunGpuMask(
            HashcatExport export, ArchiveInfo info, MaskSpec mask, ArchiveContext context, long? total,
            CancellationToken token, bool allowDownload)
        {
            HashcatSessionResult result = new() { Attempt = HashcatAttempt.Unavailable, Error = Resources.HashcatUnavailableGeneric };
            Func<string, bool> confirm = CreateConfirm(info, context);

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = HashcatBackend.RunMask(
                    options.SevenZipDllPath,
                    export,
                    mask.Mask,
                    mask.CustomSets,
                    total ?? 0,
                    confirm,
                    allowDownload,
                    Ui.WriteNote,
                    guessed =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(guessed.Done, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    token);

                if ((result.Attempt is HashcatAttempt.Cracked or HashcatAttempt.Exhausted) && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });
            return result;
        }
        /// <summary>多进程模式：主进程分发，worker 测密。外部 token 到点停止派发（软超时）。</summary>
        private (string? Found, long Tested, bool TimedOut) RunMultiProcess(
            ICandidateCursor cursor, long? total, int workerCount, CancellationToken token)
        {
            long tested = 0;
            string? found = null;

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                MultiProcess.RunWorkers(Environment.ProcessPath!, options.SevenZipDllPath, archivePath, cursor, workerCount,
                    onTested: acked =>
                    {
                        long current = Interlocked.Add(ref tested, acked);
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(current, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    onFound: password => found = password,
                    externalToken: token);

                if (found is null && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });

            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null);
        }

        /// <summary>进程内并行：固定 worker 拉取游标，token 到点或耗尽即止。</summary>
        private (string? Found, long Tested, bool TimedOut) RunThreaded(
            ArchiveInfo info, ICandidateCursor cursor, long? total, int parallelism, CancellationToken token)
        {
            bool isFullyEncrypted = info.IsHeaderEncryption;
            long tested = 0;
            string? found = null;

            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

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
                            if (TryAcquireUiRefresh() && total is long t)
                            {
                                bar.Value = Math.Min(current, t);
                                ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, current, bar.MaxValue);
                            }
                        }
                    }
                });

                if (found is null && total is long tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });

            planner.DisposeAll();
            return (found, Interlocked.Read(ref tested), token.IsCancellationRequested && found is null);
        }

        private static Progress CreateProgress() =>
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