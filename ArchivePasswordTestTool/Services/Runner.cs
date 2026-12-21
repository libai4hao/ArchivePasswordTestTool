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
        FailureKind FailureKind = FailureKind.None,
        bool Inconclusive = false)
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
            var (keptStages, skippedIds, skippedNames) = StagePipeline.FilterCompletedStages(stages, completedStages);
            stages = [.. keptStages];
            if (skippedIds.Count > 0)
            {
                skippedStageIds.AddRange(skippedIds);
                Ui.WriteNote(string.Format(
                    Resources.ResumeStageSkipped, skippedIds.Count, string.Join(", ", skippedNames)));
            }

            // 过滤后为空是合法的续跑终点（该包能做的上一轮都做完了），交给后面的
            // 空循环按 Exhausted 收尾；这里只拦「一开始就没有任何候选源」的真配置错误
            if (stages.Count == 0 && completedStages is not { Count: > 0 })
            {
                throw new InvalidOperationException(Resources.NoCandidateSource);
            }

            // 快速判错器只探测一次，供「原样字典」阶段复用。
            // 预算模式（-Budget）下不启用：快筛的并行循环不可中断，会让时间预算失效
            IPasswordProbe? fastProbe = dictionary is not null && options.BudgetSeconds is null && FastFilter.IsEnabled
                ? PasswordProbeFactory.TryCreate(archivePath, archiveInfo)
                : null;

            // 慢速完整解码预警（仅存储 + 未加密文件名）：预计 ≥ 1 小时才提示一次
            if (dictionary is not null)
            {
                Ui.WarnSlowFullDecodeIfNeeded(archiveInfo, dictionary.WordCount);
            }

            // 单阶段执行服务持有 Planner 池与执行期一次性状态（hashcat 导出、GPU 提示等）
            using var candidateExecution = new CandidateExecutionService(options, dictionary, archivePath, fastProbe);

            var ladderWatch = Stopwatch.StartNew();

            // stage-0：在线密码作为独立 outcome 参与汇总，不注入后续阶段
            StageOutcome? onlineOutcome = null;
            if (!string.IsNullOrEmpty(onlinePassword))
            {
                onlineOutcome = TestOnline(onlinePassword, archiveInfo, archiveContext);
            }

            // 阶梯阶段：循环、预算剩余时间扣减、状态迁移统一由 StagePipeline 处理
            StageRunState stageRun = StagePipeline.Run(
                stages,
                options.BudgetSeconds,
                onlineOutcome,
                execute: (stage, limits, remaining) => candidateExecution.ExecuteStage(stage, archiveInfo, archiveContext, limits, remaining),
                onStageStarting: stage => Ui.WriteNote(string.Format(Resources.StageStarting, stage.Name)),
                stageFailedMessage: stage => string.Format(Resources.StageFailed, stage.Name),
                elapsed: () => ladderWatch.Elapsed);

            ladderWatch.Stop();
            ladderElapsed = ladderWatch.Elapsed;
            testedCount = stageRun.TotalAttempts;
            stageOutcomes = stageRun.Outcomes;
            foundPassword = stageRun.FoundPassword;
            foundStage = stageRun.FoundStage;
            ladderStatus = stageRun.LadderStatus;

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
                testedCount,
                IsInconclusive());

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
                SkippedStageIds: skippedStageIds.Count > 0 ? [.. skippedStageIds] : null,
                Inconclusive: IsInconclusive());
        }

        /// <summary>
        /// 结论是否「不确定」：没找到密码，且阶梯是因为快筛按格式签名否决整份字典而结束的
        /// （对应阶段状态 <see cref="StageStatus.ExhaustedBySignature"/>）。这类结果不是
        /// 逐条完整解密后的「确认没有」，而是启发式排除，输出与账本都必须能区分出来。
        /// </summary>
        private bool IsInconclusive()
        {
            if (!string.IsNullOrEmpty(foundPassword) || ladderStatus != StageStatus.Exhausted)
            {
                return false;
            }

            for (int i = 0; i < stageOutcomes.Count; i++)
            {
                if (stageOutcomes[i].Status == StageStatus.ExhaustedBySignature)
                {
                    return true;
                }
            }

            return false;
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

            ProgressFactory.Create().Start(ctx =>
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

    }
}