using ArchivePasswordTestTool.Candidates;
using ArchivePasswordTestTool.Proof;
using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>单个压缩包的测试任务：归档路径 + 可复用的字典（生成源-only 时为 null）+ 本轮选项</summary>
    internal sealed record TestJob(string ArchivePath, PasswordDictionary? Dictionary, Options Options);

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
        bool Resumed = false)
    {
        public static TestOutcome Failed(string archivePath, string error) =>
            new(archivePath, false, true, null, 0, TimeSpan.Zero, string.Empty, error);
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
        private ArchiveProbe? probe;
        private TimeSpan ladderElapsed;
        private bool gpuBelowThresholdNoted;

        /// <summary>
        /// 本次归档可用的快速判错器（null = 不适用，全部退回完整解密）。
        /// 只在开测前探测一次：探针内部只读文件头部的几 KB，建立后跨阶段复用。
        /// </summary>
        private IPasswordProbe? fastProbe;
        private bool fastFilterNoted;

        private const long UiRefreshIntervalMilliseconds = 50;
        private long lastUiRefreshTicks;

        public TestOutcome Run(bool saveResults, IReadOnlyCollection<string>? skipStages = null)
        {
            try
            {
                return RunCore(saveResults, skipStages);
            }
            catch (Exception ex)
            {
                return TestOutcome.Failed(archivePath, ex.Message);
            }
            finally
            {
                planner.DisposeAll();
            }
        }

        private TestOutcome RunCore(bool saveResults, IReadOnlyCollection<string>? skipStages = null)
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
                        onlinePassword = Sync.RequestOnlinePassword(options.OnlineServiceUrl, material);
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

            // -Resume：上一个批次里已经跑完（Exhausted）的阶段不再重跑。
            // 过滤后为空说明「这一包能做的上一轮都做完了」，据此返回未找到，
            // 而不是抛「无候选源」——那会把一次正常的续跑报成错误。
            if (skipStages is { Count: > 0 })
            {
                var kept = stages.Where(stage => !skipStages.Contains(stage.Name)).ToList();
                if (kept.Count != stages.Count)
                {
                    var skippedNames = stages
                        .Where(stage => skipStages.Contains(stage.Name))
                        .Select(stage => stage.Name)
                        .ToList();
                    Ui.WriteNote(string.Format(
                        Resources.ResumeStageSkipped, skippedNames.Count, string.Join(", ", skippedNames)));
                    stages = kept;
                }
            }

            // 过滤后为空是合法的续跑终点（该包能做的上一轮都做完了），交给后面的
            // 空循环按 Exhausted 收尾；这里只拦「一开始就没有任何候选源」的真配置错误
            if (stages.Count == 0 && skipStages is not { Count: > 0 })
            {
                throw new InvalidOperationException(Resources.NoCandidateSource);
            }

            // 快速判错器只探测一次，供「原样字典」阶段复用。
            // 预算模式（-Budget）下不启用：快筛的并行循环不可中断，会让时间预算失效
            fastProbe = dictionary is not null && options.BudgetSeconds is null && FastFilter.IsEnabled
                ? PasswordProbeFactory.TryCreate(archivePath, archiveInfo)
                : null;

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
                        Sync.ReportFoundPassword(options.OnlineServiceUrl, material, foundPassword, found: true);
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
                    new ExtractOptions(options.ExtractOverwrite, SkipUnsafeMembers: !options.StrictMembers));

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
            return new StageOutcome(OnlineStageName, ok ? StageStatus.Found : StageStatus.Exhausted, 1, watch.Elapsed, ok ? password : null, "online");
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
        /// GPU 失败（非到点）回退 CPU 时新建游标重跑；到点（退出码 4）记 Timeout 不回退。
        /// </summary>
        private StageOutcome ExecuteStage(LadderStage stage, ArchiveInfo info, ArchiveContext context, StageLimits limits, double? remaining)
        {
            var watch = Stopwatch.StartNew();
            long? total = stage.Total;
            long countForPlan = total ?? long.MaxValue;
            long testedOffset = 0;

            // 快筛：只替换「原样字典」这一级（FastFilterEligible）。
            // 命中者一律交 7-Zip 权威确认，签名匹配本身从不作为「找到密码」的依据；
            // 全被签名否决时默认就此认定字典里没有（与上游同口径，理由是完整复核要付
            // 整个字典的解密代价），要彻底复核时加 -FallbackFullDecode。
            if (fastProbe is not null && stage.FastFilterEligible)
            {
                (string? fastFound, long fastTested) = RunFastFilter(stage, info, fastProbe, total);
                if (fastFound is not null)
                {
                    watch.Stop();
                    return new StageOutcome(stage.Name, StageStatus.Found, fastTested, watch.Elapsed, fastFound, "fastfilter");
                }

                if (!options.FallbackFullDecode)
                {
                    watch.Stop();
                    Ui.WriteWarning(Resources.FastFilterExhausted);
                    return new StageOutcome(stage.Name, StageStatus.Exhausted, fastTested, watch.Elapsed, null, "fastfilter");
                }

                Ui.WriteNote(Resources.FastFilterFallback);
                testedOffset = fastTested;
            }

            using var cts = new CancellationTokenSource();
            if (limits.TimeLimit is TimeSpan tl)
            {
                cts.CancelAfter(tl);
            }

            // 剩余预算 < 30s 不启 GPU（预热会吃光预算）
            bool gpuAllowed = !options.NoGpu && (remaining is null || remaining >= 30);
            bool gpuEligible = gpuAllowed && Planner.GpuWouldBeUsed(info, countForPlan);
            GpuHashJob job = default!;
            HashcatInstallation installation = default!;
            string gpuReason = string.Empty;
            bool gpuReady = false;

            if (gpuEligible)
            {
                gpuReady = GpuPasswordTester.TryPrepare(options, archivePath, info, out job, out installation, out gpuReason);
            }
            // 格式可加速但字典低于阈值：整包只提示一次，避免用户误以为 GPU 坏了
            // （掩码阶段不比「字典行数」，不打印这句话，否则会把键空间说成字典）
            if (!options.NoGpu && stage.Mask is null && GpuPasswordTester.IsCandidateFormat(info)
                && countForPlan < Planner.GpuMinPasswordsFor(info) && !gpuBelowThresholdNoted)
            {
                Ui.WriteNote(string.Format(Resources.GpuBelowThreshold, countForPlan, Planner.GpuMinPasswordsFor(info)));
                gpuBelowThresholdNoted = true;
            }
            if (!gpuReady && !options.NoGpu && GpuPasswordTester.IsCandidateFormat(info) && !string.IsNullOrEmpty(gpuReason))
            {
                Ui.WriteNote(gpuReason);
            }

            var (mode, workerCount, threadParallelism, _) = planner.Plan(options.SevenZipDllPath, info, archivePath, countForPlan, gpuReady);

            using ICandidateCursor cursor = stage.Factory();
            string? found = null;
            long tested = 0;
            bool timedOut = false;
            bool failed = false;
            string engine = "threads";

            if (mode == ExecutionMode.Gpu)
            {
                int? runtime = limits.TimeLimit is TimeSpan t ? (int)Math.Max(1, Math.Ceiling(t.TotalSeconds)) : null;

                // 掩码阶段整条交给 hashcat -a 3（键空间在 GPU 内部生成），
                // 其余阶段仍按候选流走 stdin
                HashcatRunResult result = stage.Mask is MaskSpec mask
                    ? RunGpuMask(job, installation, info, mask, context, total, runtime)
                    : RunGpu(job, installation, info, cursor, context, total, runtime);
                found = result.Password;
                tested = result.Submitted;
                timedOut = result.TimedOut;
                failed = result.Failed;
                engine = "gpu";

                if (failed)
                {
                    Ui.WriteWarning(string.Format(Resources.GpuSessionFailed, result.Error));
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
                    failed = false;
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
            return new StageOutcome(stage.Name, status, tested + testedOffset, watch.Elapsed, found, engine);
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
                Probe: probe);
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

        /// <summary>GPU 模式：hashcat 派生密钥，7z.dll 最终确认。返回结果含 TimedOut（退出码 4）。</summary>
        private HashcatRunResult RunGpu(
            GpuHashJob job, HashcatInstallation installation, ArchiveInfo info,
            ICandidateCursor cursor, ArchiveContext context, long? total, int? runtimeSeconds)
        {
            HashcatRunResult result = default!;
            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = GpuPasswordTester.Run(job, installation, archivePath, info, cursor,
                    options.SevenZipDllPath, context,
                    submitted =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(submitted, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    runtimeSeconds);

                if (!result.Failed && string.IsNullOrEmpty(result.Password) && total is long tt && result.Submitted >= tt)
                {
                    bar.Value = bar.MaxValue;
                }
            });
            return result;
        }

        /// <summary>GPU 掩码模式：hashcat -a 3 生成候选，7z.dll 最终确认。</summary>
        private HashcatRunResult RunGpuMask(
            GpuHashJob job, HashcatInstallation installation, ArchiveInfo info, MaskSpec mask,
            ArchiveContext context, long? total, int? runtimeSeconds)
        {
            HashcatRunResult result = default!;
            CreateProgress().Start(ctx =>
            {
                var bar = ctx.AddTask(Resources.TestingPasswordProgress, maxValue: total ?? 1);
                if (total is null)
                {
                    bar.IsIndeterminate = true;
                }

                result = GpuPasswordTester.RunMask(job, installation, archivePath, info, mask, total,
                    options.SevenZipDllPath, context,
                    guessed =>
                    {
                        if (TryAcquireUiRefresh() && total is long t)
                        {
                            bar.Value = Math.Min(guessed, t);
                            ConsoleTitle.ShowProgress(Resources.TestingPasswordProgress, bar.Value, bar.MaxValue);
                        }
                    },
                    runtimeSeconds);

                if (!result.Failed && string.IsNullOrEmpty(result.Password) && total is long tt)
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