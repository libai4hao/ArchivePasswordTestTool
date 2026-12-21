using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// Spectre.Console 界面输出辅助，集中处理标题、信息面板与结果面板
    /// </summary>
    internal static class Ui
    {
        /// <summary>
        /// 转义文本中的标记字符，防止路径等内容破坏 Markup 解析
        /// </summary>
        public static string Escape(string? value)
        {
            return Markup.Escape(value ?? string.Empty);
        }

        /// <summary>
        /// 终端支持 ANSI 且支持备用屏幕缓冲时，在备用屏幕中执行 action：
        /// 进入时自动切换（CSI ?1049h），委托返回或异常时在 finally 中自动切回主屏
        /// （CSI ?1049l），主屏原始内容完整保留。
        /// 任一能力不可用（不支持 ANSI 的终端/输出被重定向）时静默回退：
        /// 直接在当前主屏执行——传统模式，行为与旧版完全一致
        /// </summary>
        public static void RunInAlternateScreenWhenSupported(Action action)
        {
            bool alternateScreenSupported = AnsiConsole.Profile.Capabilities.Ansi
                && AnsiConsole.Profile.Capabilities.AlternateBuffer;

            if (!alternateScreenSupported)
            {
                action();
                return;
            }

            AnsiConsole.AlternateScreen(() =>
            {
                // 切换缓冲区会重置窗口字体：conhost 的备用缓冲区有独立的一份字体，
                // 在外面设好的字体会被恢复成控制台默认字体（中文 Windows 是新宋体，
                // 会把 ± · × 这类歧义宽度字符画成两格）。必须在首帧绘制前再修正一次，
                // 否则进度画面会逐帧错位。非 Windows / 重定向时该方法内部直接返回。
                WindowsNativeMethods.EnsureNarrowAmbiguousWidth();

                action();
            });
        }

        /// <summary>
        /// 立刻退回主屏。仅用于无法等 <see cref="RunInAlternateScreenWhenSupported"/> 正常返回的
        /// 路径（Ctrl+C 接管后要替换自身并重启，不能把结果画在即将被丢弃的缓冲区里）。
        /// 与进入时对称：先发退出备用缓冲区序列，再把光标交还给用户。
        /// 环境本就未进备用屏时什么都不做——凭空发一次退出序列会把当前屏幕清掉。
        /// </summary>
        public static void LeaveAlternateScreen()
        {
            if (!AnsiConsole.Profile.Capabilities.Ansi || !AnsiConsole.Profile.Capabilities.AlternateBuffer)
            {
                return;
            }

            AnsiConsole.Write("\u001b[?1049l");
            AnsiConsole.Cursor.Show();
        }

        /// <summary>
        /// 程序头部：ASCII 标题 + 版本/作者/主页分隔线
        /// </summary>
        public static void WriteHeader()
        {
            AnsiConsole.WriteLine(Banner.Text);

            var footer = new Rule($"[grey]v{Escape(Program.VersionText)} · {Escape(Resources.Developer)} · {Escape(Resources.AppHomePage)}[/]")
            {
                Style = Style.Parse("grey dim"),
                Justification = Justify.Left,
            };
            AnsiConsole.Write(footer);
        }

        /// <summary>
        /// 压缩包与测试参数信息面板（开始测试前展示）。
        /// archiveHash 为 null 表示哈希尚未按需计算（离线且不需要写结果文件时），此时整行省略
        /// </summary>
        public static void WriteArchiveInfo(
            string archivePath,
            string? archiveHash,
            string format,
            uint fileCount,
            bool headerEncryption,
            bool supportsQuickTest,
            string dictionaryPath,
            long passwordCount,
            int parallelism,
            string acceleration)
        {
            var grid = new Grid();
            grid.AddColumn();
            grid.AddColumn();

            AddRow(grid, Resources.InfoArchive, archivePath);
            AddRow(grid, Resources.InfoFormat, format);
            AddRow(grid, Resources.InfoFiles, fileCount.ToString());
            AddRow(grid, Resources.InfoEncryption, headerEncryption ? Resources.ValueHeaderEncryption : Resources.ValueYes);
            AddRow(grid, Resources.InfoQuickTest, supportsQuickTest ? Resources.ValueYes : Resources.ValueNo);
            if (archiveHash is not null)
            {
                AddRow(grid, Resources.InfoHash, archiveHash);
            }
            AddRow(grid, Resources.InfoDictionary, dictionaryPath);
            AddRow(grid, Resources.InfoAcceleration, acceleration);
            AddRow(grid, Resources.InfoParallelism, parallelism.ToString());
            AddRow(grid, Resources.InfoPasswords, passwordCount.ToString());

            var panel = new Panel(grid)
                .Header($"[bold cyan]{Escape(Resources.InfoTitle)}[/]")
                .RoundedBorder()
                .BorderColor(Color.Cyan1);

            AnsiConsole.WriteLine();
            AnsiConsole.Write(panel);
            AnsiConsole.WriteLine();
        }

        /// <summary>
        /// 测试结果面板：成功绿色、失败红色；快筛签名否定导致的不确定结论用黄色，避免被读成「已确认没有」
        /// </summary>
        public static void WriteOutcome(bool found, string archivePath, string dictionaryPath, string? password, TimeSpan elapsed, long tested, bool inconclusive = false)
        {
            string speed = elapsed.TotalSeconds > 0
                ? string.Format(Resources.ResultPwPerSec, Math.Round(tested / elapsed.TotalSeconds, 1).ToString("N0"))
                : "-";

            var grid = new Grid();
            grid.AddColumn();
            grid.AddColumn();

            AddRow(grid, Resources.InfoArchive, archivePath);
            AddRow(grid, Resources.InfoDictionary, dictionaryPath);
            AddRow(grid, Resources.ResultTested, tested.ToString());
            AddRow(grid, Resources.ResultElapsed, elapsed.ToString());
            AddRow(grid, Resources.ResultSpeed, speed);

            bool uncertain = !found && inconclusive;
            string header = found
                ? $"[bold green]√ {Escape(string.Format(Resources.PasswordFoundSuccess, password))}[/]"
                : uncertain
                    ? $"[bold yellow]! {Escape(Resources.PasswordNotFoundInconclusive)}[/]"
                    : $"[bold red]× {Escape(Resources.PasswordNotFound)}[/]";

            var panel = new Panel(grid)
                .Header(header)
                .RoundedBorder()
                .BorderColor(found ? Color.Green : uncertain ? Color.Yellow : Color.Red);

            AnsiConsole.WriteLine();
            AnsiConsole.Write(panel);
        }

        /// <summary>
        /// 批量进度提示：当前是第几个压缩包。只有一个包时不打印，避免与单包输出重复。
        /// </summary>
        public static void WriteBatchPosition(int index, int total, string archivePath)
        {
            if (total <= 1)
            {
                return;
            }

            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[bold cyan]{Escape(string.Format(Resources.BatchPosition, index, total, archivePath))}[/]");
        }

        /// <summary>
        /// 文件夹展开后的跳过统计。没有跳过项时不输出。
        /// </summary>
        public static void WriteBatchSkipped(IReadOnlyList<SkippedEntry> skipped)
        {
            if (skipped.Count == 0)
            {
                return;
            }

            int unrecognized = skipped.Count(entry => entry.Reason == ArchiveSkipReason.Unrecognized);
            int nonFirstVolume = skipped.Count(entry => entry.Reason == ArchiveSkipReason.NonFirstVolume);
            int hiddenOrSystem = skipped.Count(entry => entry.Reason == ArchiveSkipReason.HiddenOrSystem);
            int inaccessible = skipped.Count(entry => entry.Reason == ArchiveSkipReason.Inaccessible);

            // -Exclude 单独计数：用户改了排除规则后，需要能看出它到底吃掉了多少文件
            int excluded = skipped.Count(entry => entry.Reason == ArchiveSkipReason.Excluded);

            Ui.WriteWarning(string.Format(
                Resources.BatchSkippedFiles,
                skipped.Count,
                unrecognized,
                nonFirstVolume,
                hiddenOrSystem,
                inaccessible,
                excluded));
        }

        /// <summary>
        /// 批量结果汇总表。单包时由调用方跳过，避免与结果面板重复。
        /// </summary>
        public static void WriteBatchSummary(IReadOnlyList<TestOutcome> outcomes)
        {
            var table = new Table()
                .Border(TableBorder.Rounded)
                .Title($"[bold cyan]{Escape(Resources.BatchSummaryTitle)}[/]");

            table.AddColumn($"[grey]{Escape(Resources.BatchSummaryArchive)}[/]");
            table.AddColumn($"[grey]{Escape(Resources.BatchSummaryResult)}[/]");
            table.AddColumn($"[grey]{Escape(Resources.BatchSummaryStage)}[/]");
            table.AddColumn($"[grey]{Escape(Resources.BatchSummaryElapsed)}[/]");
            table.AddColumn($"[grey]{Escape(Resources.BatchSummaryExtract)}[/]");

            foreach (var outcome in outcomes)
            {
                bool uncertain = outcome.Error is null && outcome.Inconclusive && string.IsNullOrEmpty(outcome.Password);
                string result = outcome.Error is not null
                    ? outcome.Error
                    : !outcome.Encrypted
                        ? Resources.TestResultArchiveNotEncrypted
                        : !string.IsNullOrEmpty(outcome.Password)
                            ? string.Format(Resources.PasswordFoundSuccess, outcome.Password)
                            : uncertain
                                ? Resources.PasswordNotFoundInconclusive
                                : Resources.PasswordNotFound;

                string extract = outcome.Extract is null
                    ? "-"
                    : outcome.Extract.Error is not null
                        ? outcome.Extract.Error
                        : string.Format(Resources.ExtractSummaryCell, outcome.Extract.FileCount, outcome.Extract.TotalBytes);

                table.AddRow(
                    $"[white]{Escape(outcome.ArchivePath)}[/]",
                    outcome.Error is not null
                        ? $"[red]{Escape(result)}[/]"
                        : outcome.Password is { Length: > 0 } && outcome.Encrypted
                            ? $"[green]{Escape(result)}[/]"
                            : uncertain
                                ? $"[yellow]{Escape(result)}[/]"
                                : $"[grey]{Escape(result)}[/]",
                    $"[white]{Escape(outcome.Stage.Length > 0 ? outcome.Stage : "-")}[/]",
                    $"[white]{Escape(outcome.Elapsed.ToString())}[/]",
                    $"[white]{Escape(extract)}[/]");
            }

            AnsiConsole.WriteLine();
            AnsiConsole.Write(table);
        }

        /// <summary>灰色提示（不改变退出码，用于 GPU 回退等非错误信息）</summary>
        public static void WriteNote(string message)
        {
            AnsiConsole.MarkupLine($"[grey]{Escape(message)}[/]");
        }

        /// <summary>
        /// 红色错误信息（转义后输出）
        /// </summary>
        public static void WriteError(string message)
        {
            AnsiConsole.MarkupLine($"[red]{Escape(message)}[/]");
        }

        /// <summary>
        /// 黄色警告信息（转义后输出）
        /// </summary>
        public static void WriteWarning(string message)
        {
            AnsiConsole.MarkupLine($"[yellow]{Escape(message)}[/]");
        }

        /// <summary>
        /// 慢速完整解码预警：归档为「仅存储（Copy/Store）+ 文件名未加密」时，
        /// 每个错误密码都要解完整份数据才能靠 CRC 判错。预计耗时 ≥ 1 小时才提示一次。
        /// 仅预警，不参与判定逻辑。
        /// </summary>
        public static void WarnSlowFullDecodeIfNeeded(ArchiveInfo info, long passwordCount)
        {
            if (!info.FailureRequiresFullDecode || info.IsHeaderEncryption || info.FailurePathBytes == 0)
            {
                return;
            }

            TimeSpan estimate = CostEstimate.Estimate(passwordCount, info.FailurePathBytes);
            if (!CostEstimate.ShouldWarn(estimate))
            {
                return;
            }

            Ui.WriteWarning(string.Format(
                Resources.SlowFullDecodeWarning,
                CostEstimate.FormatBytes(info.FailurePathBytes),
                CostEstimate.FormatDuration(estimate)));
        }

        private static void AddRow(Grid grid, string label, string value)
        {
            grid.AddRow($"[grey]{Escape(label)}[/]", $"[white]{Escape(value)}[/]");
        }
    }
}
