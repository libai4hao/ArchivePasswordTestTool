using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 批量编排：参数解析（一次）→ 展开压缩包 → 逐包执行 Runner → 汇总 → 交互式下一轮。
    /// <para>
    /// 与 Runner 的职责边界：Runner 只处理一个压缩包并返回 TestOutcome；
    /// 本类负责跨包状态（字典复用、保存答复、退出码、循环），因此包与包之间不会
    /// 串用哈希、密码或 Planner 上下文。
    /// </para>
    /// </summary>
    internal sealed class BatchRunner(string[] args)
    {
        /// <summary>会话入口：标题、备用屏幕、异常兜底；返回进程退出码</summary>
        public int Run()
        {
            int exitCode = 1;

            // Ctrl+C 默认是「立刻杀进程」：备用缓冲区留在原地一堆半帧，已下好的更新
            // 也就永远等不到下次启动。这里只在有更新待应用时接管一次做收尾，
            // 其余情况保持系统默认（用户按 Ctrl+C 就是要马上停）。
            ConsoleCancelEventHandler? onCancel = null;
            if (!Console.IsInputRedirected)
            {
                onCancel = (_, e) => OnCancelKeyPress(e, args);
                Console.CancelKeyPress += onCancel;
            }

            try
            {
                ConsoleTitle.Initialize();

                if (SelfCheck.IsRequested(args))
                {
                    // 自检输出必须留在主屏：备用缓冲区退出时会整块丢弃，
                    // 且 -Check 的典型用法是管道里 grep，绕开备用屏与清屏才拿得到结果
                    exitCode = SelfCheck.Run(args);
                }
                else if (IsScanRequested(args))
                {
                    // 扫描的输出就是交付物（格式/加密/成员清单），同样不能进备用屏：
                    // 退出时缓冲区丢弃，用户等于什么都没看到
                    exitCode = RunSession();
                }
                else
                {
                    if (AnsiConsole.Profile.Out.IsTerminal)
                    {
                        AnsiConsole.Clear();
                    }

                    Ui.RunInAlternateScreenWhenSupported(() => exitCode = RunSession());
                }
            }
            catch (Exception ex)
            {
                // 启动期错误（参数缺失、7z.dll 不可用等）：与单包时代一致，打印后 exit 1
                Ui.WriteError(ex.Message);
                exitCode = 1;
            }
            finally
            {
                if (onCancel is not null)
                {
                    Console.CancelKeyPress -= onCancel;
                }

                ConsoleTitle.Restore();
            }

            // 备用屏已退出：此刻替换并重启，新进程的版本号才落在主屏上（看得见）。
            // 重定向场景不重启：无人值守的脚本要的是本次的运行结果与退出码，
            // 换一个进程重跑一遍只会打乱调用方解析。
            if (PendingUpdate.IsReady
                && !Console.IsInputRedirected
                && !Console.IsOutputRedirected
                && PendingUpdate.TryApplyAndRestart(args))
            {
                return 0;
            }

            return exitCode;
        }

        /// <summary>
        /// Ctrl+C 接管：既然用户要「现在结束」，顺手把已下好的更新换上并重启，
        /// 省掉一次「下次启动才生效」的等待。
        /// <para>
        /// 没有待应用更新时直接返回、不设 <c>e.Cancel</c>——保持默认的中断语义，
        /// 否则用户按 Ctrl+C 得不到任何反应（尤其是卡在解压/大字典遍历时）。
        /// </para>
        /// </summary>
        private static void OnCancelKeyPress(ConsoleCancelEventArgs e, string[] args)
        {
            if (!PendingUpdate.IsReady)
            {
                return;
            }

            e.Cancel = true;

            // 先把屏幕与标题还给 shell，再替换：替换成功后当前进程立即退出，
            // 备用缓冲区里的内容随缓冲区一起丢弃（新进程的输出去主屏）
            Ui.LeaveAlternateScreen();
            ConsoleTitle.Restore();

            // Environment.Exit 不跑 finally/ProcessExit 之外的收尾：字体与代码页由
            // Main 注册的 ProcessExit 兜底（见 Program.Main）
            Environment.Exit(PendingUpdate.TryApplyAndRestart(args) ? 0 : 130);
        }

        private int RunSession()
        {
            Ui.WriteHeader();

            // 上一次启动完成了自我替换：明确告知，避免用户误以为「版本号变了但没更新」
            if (PendingUpdate.JustUpdated)
            {
                Ui.WriteWarning(string.Format(Resources.UpgradeApplied, Program.VersionText));
            }

            // 更新检查在后台发起：网络耗时与后续引导、测密重叠，不阻塞首屏
            Upgrade.StartBackgroundCheck();

            try
            {
                var options = Options.Parse(args);
                SevenZip.Initialize(options.SevenZipDllPath);

                var enumeration = ArchiveEnumerator.Expand(options.ArchiveInputs, options.Selection);
                if (enumeration.Archives.Count == 0)
                {
                    Ui.WriteError(Resources.BatchNoArchives);
                    return 1;
                }

                Ui.WriteBatchSkipped(enumeration.Skipped);

                // 账本/运行日志一次创建、跨轮累积：交互式「下一轮」换的是目标，
                // 不是一次新的任务记录（账本等字典指纹算完再建，见下）
                string runId = NewRunId();
                var runLog = options.LogPath is { } logPath ? new RunLogWriter(logPath, options.RedactPasswords, runId) : null;
                runLog?.WriteHeader(options, enumeration.Archives.Count);

                // -Scan 走独立分支：不建字典、不问「保存结果」、不测密
                if (options.Scan)
                {
                    LedgerWriter? scanLedger = options.JsonPath is { } scanJsonPath
                        ? new LedgerWriter(scanJsonPath, options, runId: runId, expectedTargets: enumeration.Archives.Count)
                        : null;
                    return Scanner.Run(enumeration.Archives, options, scanLedger, runLog);
                }

                bool interactive = IsInteractive();
                bool saveResults = interactive
                    && InteractivePrompts.ConfirmSingleKey(Resources.SaveTestResultsPrompt, true);

                // 字典只构建一次（合并/去重/编码探测），每个压缩包开始前 Reset 回起点；
                // 生成源-only（无 -D）时为 null，阶梯仅跑显式候选与内置库等
                using PasswordDictionary? dictionary = options.DictionaryPaths.Count > 0
                    ? new PasswordDictionary(options.DictionaryPaths)
                    : null;

                // 字典指纹：写进账本（兼容/展示字段），v2 续跑改用内容摘要（ResumeContext / Manifest）
                string? fingerprint = dictionary is null ? null : ResumePlan.Fingerprint(dictionary.Paths);

                // v2 续跑上下文与任务级 manifest：字典内容摘要是惰性计算、跨处复用同一份缓存值。
                // 交互终端下显示哈希进度；重定向输出保持原样（HashingProgress 内部按终端判断退化）
                string? dictionaryContentFingerprint = dictionary is null
                    ? null
                    : HashingProgress.Run(
                        Resources.AnalyzingDictionaryContents,
                        HashingProgress.TotalBytes(dictionary.Paths),
                        progress => dictionary.GetContentFingerprint(progress));
                ResumeContext resumeContext = ResumeContext.For(options, dictionaryContentFingerprint, dictionary is not null);
                LedgerManifest? manifest = options.JsonPath is null
                    ? null
                    : new LedgerManifest
                    {
                        StageCatalogVersion = ResumeManifest.StageCatalogVersion,
                        CandidatePlanFingerprint = resumeContext.CandidatePlanFingerprint,
                        DictionarySetFingerprint = dictionary is null ? null : dictionaryContentFingerprint,
                    };

                LedgerWriter? ledger = options.JsonPath is { } jsonPath
                    ? new LedgerWriter(jsonPath, options, fingerprint, manifest, runId, expectedTargets: enumeration.Archives.Count)
                    : null;

                ResumePlan? resume = null;
                if (options.Resume)
                {
                    if (ResumePlan.TryLoad(options.JsonPath, resumeContext, out ResumePlan loaded, out string problem))
                    {
                        resume = loaded;
                        // 0 个已找到时不打这行：会读成「续跑什么都没做」，而阶段级跳过另有提示
                        if (loaded.FoundCount > 0)
                        {
                            Ui.WriteNote(string.Format(Resources.ResumeSummary, loaded.FoundCount));
                        }

                        if (loaded.Legacy)
                        {
                            // 旧版账本没有内容级指纹：只读历史，不跳过任何目标或阶段（fail-closed）
                            Ui.WriteWarning(Resources.ResumeLedgerLegacy);
                        }
                        else if (!loaded.StagesUsable)
                        {
                            Ui.WriteWarning(Resources.ResumeLedgerChanged);
                        }
                    }
                    else
                    {
                        // 账本缺失/损坏不该让整批任务失败：降级为正常跑完，并明确告知
                        Ui.WriteWarning(string.Format(Resources.ResumeIgnored, problem));
                    }
                }

                // 显式 opt-in 的在线共享 / 落盘脱敏：任务开始前各提示一次，说明什么会出网、什么会落盘
                Sync.AnnounceOptIn(options.OnlineServiceUrl, options.QueryOnline, options.ReportOnline);
                if (options.RedactPasswords)
                {
                    Ui.WriteNote(Resources.RedactPasswordsNote);
                }

                // 命中率统计只在用户显式选择该顺序时维护：它会长期记录「这台机器上跑过哪些字典」
                DictHistory? dictHistory = options.DictionaryOrder == DictionaryOrder.HitRate && dictionary is not null
                    ? DictHistory.Load(options.DictHistoryPath)
                    : null;

                int exitCode = 0;

                while (true)
                {
                    var outcomes = RunBatch(
                        enumeration.Archives, options, dictionary, saveResults, ledger, runLog, dictHistory, resume);

                    dictHistory?.Save();

                    exitCode = ExitCodes.Compute(outcomes, options.StrictExitCodes);

                    if (outcomes.Count > 1)
                    {
                        Ui.WriteBatchSummary(outcomes);
                    }

                    // 更新提示先于本轮结束时的阻塞式确认（打开报告、下一轮）消费；
                    // 后者若让用户停留或直接关窗口，排在后面的更新提示就再也没机会出现
                    Upgrade.CompleteBackgroundCheck();

                    if (saveResults && outcomes.Count == 1
                        && outcomes[0].Error is null && outcomes[0].Inspected)
                    {
                        ResultsWriter.OfferOpen(ResultsWriter.ResultPath(outcomes[0].ArchivePath));
                    }

                    // 仅交互终端进入下一轮；带参批处理/管道调用跑完即退出
                    if (!interactive || !InteractivePrompts.ConfirmSingleKey(Resources.BatchNextRoundPrompt, true))
                    {
                        break;
                    }

                    // 下一轮沿用上一轮的字典与其他开关，只重新选择压缩包/文件夹。
                    // 选到空文件夹/全是无法识别的文件时重新询问，而不是直接结束会话
                    while (true)
                    {
                        var inputs = InteractivePrompts.AskArchiveInputs();
                        if (inputs.Count == 0)
                        {
                            return exitCode;
                        }

                        var candidate = ArchiveEnumerator.Expand(inputs);
                        if (candidate.Archives.Count == 0)
                        {
                            Ui.WriteError(Resources.BatchNoArchives);
                            continue;
                        }

                        enumeration = candidate;
                        break;
                    }

                    Ui.WriteBatchSkipped(enumeration.Skipped);
                }

                return exitCode;
            }
            finally
            {
                // 更新提示在本轮所有阻塞式确认之后消费，避免提示被保存/打开报告的询问淹没
                Upgrade.CompleteBackgroundCheck();
            }
        }

        private static List<TestOutcome> RunBatch(
            IReadOnlyList<string> archives,
            Options options,
            PasswordDictionary? dictionary,
            bool saveResults,
            LedgerWriter? ledger,
            RunLogWriter? runLog,
            DictHistory? dictHistory,
            ResumePlan? resume = null)
        {
            var outcomes = new List<TestOutcome>(archives.Count);

            for (int i = 0; i < archives.Count; i++)
            {
                string archivePath = archives[i];
                Ui.WriteBatchPosition(i + 1, archives.Count, archivePath);

                // 归档身份（内容级）：续跑与账本都需要；算不出来（null）时续跑侧 fail-closed，不跳过
                ArchiveIdentity? identity = null;
                if (ledger is not null || resume is not null)
                {
                    long identityBytes = VolumeSet.TryCollectPaths(archivePath, out IReadOnlyList<string> volumePaths, out _)
                        ? HashingProgress.TotalBytes(volumePaths)
                        : 0;
                    identity = HashingProgress.Run(
                        Resources.AnalyzingArchiveInformation,
                        identityBytes,
                        progress => ArchiveIdentity.TryCompute(archivePath, progress));
                }

                // 上次已找到且归档身份一致：整包跳过。结果文件与命中率统计也一并跳过——那两件事上一轮
                // 已经做过一次，重复 append / 重复计数都会把统计口径弄脏
                if (resume is not null && resume.TryGetFound(archivePath, identity, out LedgerTarget found))
                {
                    var resumed = ResumePlan.ToFoundOutcome(archivePath, found);
                    outcomes.Add(resumed);
                    Ui.WriteNote(string.Format(Resources.ResumeTargetSkipped, resumed.Password ?? string.Empty));
                    ledger?.Add(resumed);
                    runLog?.Add(resumed);
                    continue;
                }

                // 同路径但归档身份变了（被替换/分卷变动）：明确告知旧结论不复用
                if (resume is not null
                    && resume.TryGetTarget(archivePath, out LedgerTarget oldFound)
                    && oldFound.Status == "found")
                {
                    Ui.WriteWarning(identity is null
                    ? Resources.ResumeIdentityUnavailable
                    : Resources.ResumeIdentityMismatch);
                }

                // 上次「未找到」且任务级/归档身份/阶段输入指纹全部一致：已完成阶段不再重跑
                IReadOnlyDictionary<string, string> completed =
                    resume?.CompletedStages(archivePath, identity)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
                var outcome = new Runner(new TestJob(archivePath, dictionary, options, identity)).Run(saveResults, completed);

                if (outcome.SkippedStageIds is { Count: > 0 } skipped
                    && resume is not null
                    && resume.TryGetTarget(archivePath, out LedgerTarget previous))
                {
                    // 被跳过的阶段补回轨迹，账本才记得「这些已经跑过」，下一次续跑仍然有效
                    outcome = ResumePlan.MergePrevious(archivePath, outcome, skipped, previous);
                }

                outcomes.Add(outcome);

                FailureLog.Append(outcome, options);

                // 每包一次整体重写：中断/断电最多丢当前这一个包，而不是整场记录
                ledger?.Add(outcome);
                runLog?.Add(outcome);
                RecordDictionaryStats(dictHistory, dictionary, outcome);

                if (outcome.Error is not null)
                {
                    Ui.WriteError($"{archivePath}: {outcome.Error}");
                    continue;
                }

                if (saveResults && outcome.Inspected)
                {
                    try
                    {
                        ResultsWriter.Write(outcome, dictionary?.DisplayPath ?? "(generated)", options.RedactPasswords);
                    }
                    catch (Exception ex)
                    {
                        // 单个结果文件写失败（只读目录、磁盘满）不应中断整批
                        Ui.WriteWarning($"{archivePath}: {ex.Message}");
                    }
                }
            }

            runLog?.WriteSummary(outcomes);
            // 大批次账本节流后把最后未落盘的目标补写出去
            ledger?.Flush();
            return outcomes;
        }

        /// <summary>
        /// 字典命中率记账：每个真正测过的目标记一次 run；密码命中 wordlist 阶段时，
        /// 回溯它实际来自哪份字典，只给那份记 hit（找不到归属就只记 run）。
        /// <para>
        /// 「真正测过」以 <see cref="TestOutcome.Tested"/> &gt; 0 为准：未加密被跳过、
        /// 截断/缺卷报错的包一个候选都没试过，把它们算进分母会把命中率一路稀释到 0，
        /// 排序也就失去意义。
        /// </para>
        /// </summary>
        private static void RecordDictionaryStats(
            DictHistory? history, PasswordDictionary? dictionary, TestOutcome outcome)
        {
            if (history is null || dictionary is null || !ShouldCountAsParticipated(outcome))
            {
                return;
            }

            history.RecordRuns(dictionary.Paths);

            if (outcome.Stage == "wordlist"
                && !string.IsNullOrEmpty(outcome.Password)
                && dictionary.TryLocateSourceCached(outcome.Password!, out string? source))
            {
                history.RecordHit(source!);
            }
        }

        /// <summary>这个目标是否消耗过字典（跳过/报错的目标测试数为 0）</summary>
        internal static bool ShouldCountAsParticipated(TestOutcome outcome) => outcome.Tested > 0;

        /// <summary>任务级关联 ID（M10）：一次 BatchRunner 会话一个，用于把账本/日志同一次运行串起来</summary>
        internal static string NewRunId() => Guid.NewGuid().ToString("N")[..16];

        /// <summary>循环与保存询问需要真实终端；管道/重定向下全部退化（与单包时代一致）</summary>
        private static bool IsInteractive()
        {
            return !Console.IsInputRedirected
                && !Console.IsOutputRedirected
                && AnsiConsole.Profile.Capabilities.Interactive;
        }

        /// <summary>-Scan 需要在进入备用屏之前分流（输出必须留在主屏）</summary>
        private static bool IsScanRequested(string[] args)
        {
            return args.Any(arg => arg.Equals("-Scan", StringComparison.OrdinalIgnoreCase));
        }
    }
}
