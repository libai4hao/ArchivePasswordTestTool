using ArchivePasswordTestTool.Properties;
using System.Globalization;
using System.Text;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 运行日志（-Log）：一行一条记录、UTF-8 无 BOM、只追加。
    /// <para>
    /// 与账本（-Json）的分工：账本是「一次任务的完整状态快照」，每包整体重写；
    /// 日志是「按时间顺序发生过什么」的流水，跨多次运行追加在同一个文件里，
    /// 适合事后排查「上周那批包是什么时候跑的、哪一步失败的」。
    /// 因此日志不做原子重写，也从不删除历史行。
    /// </para>
    /// <para>
    /// 字段用制表符分隔而不是 JSON：日志的消费方式通常是 <c>Select-String</c> / <c>awk</c>，
    /// 一眼能扫；需要结构化时用账本。密码默认以明文记录（与结果文件、失败清单一致），
/// 传 -RedactPasswords 后记为 &lt;redacted&gt;。
    /// </para>
    /// </summary>
    internal sealed class RunLogWriter(string path, bool redactPasswords = false, string? runId = null)
    {
        private bool warned;

        /// <summary>日志路径（提示与测试用）</summary>
        public string Path => path;

        /// <summary>写入会话头：工具版本、开始时间、目标数与生效的关键开关</summary>
        public void WriteHeader(Options options, int archiveCount)
        {
            var fields = new List<string>
            {
                "# ArchivePasswordTestTool",
                Program.VersionText,
                Now(),
                $"archives={archiveCount}",
                $"strictExitCodes={options.StrictExitCodes}",
                $"effort={options.Effort?.ToString().ToLowerInvariant() ?? "auto"}",
                $"scan={options.Scan}",
            };
            if (!string.IsNullOrEmpty(runId))
            {
                fields.Add($"runId={runId}");
            }

            Append(string.Join('\t', fields));
        }

        /// <summary>追加一个目标的处理结果（前 8 列契约不变；多进程异常计数非 0 时在末尾追加键值列）</summary>
        public void Add(TestOutcome outcome)
        {
            var fields = new List<string>
            {
                Now(),
                Ledger.StatusOf(outcome),
                Clean(System.IO.Path.GetFileName(outcome.ArchivePath)),
                outcome.Tested.ToString(CultureInfo.InvariantCulture),
                outcome.Elapsed.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture),
                Clean(outcome.Stage),
                Clean(SecretRedaction.Apply(outcome.Password, redactPasswords) ?? string.Empty),
                Clean(outcome.Error ?? outcome.Extract?.Error ?? string.Empty),
            };

            if (outcome.Stages is { Count: > 0 } stages)
            {
                int workerFailures = stages.Sum(stage => stage.WorkerFailures);
                int requeuedPasswords = stages.Sum(stage => stage.RequeuedPasswords);
                if (workerFailures > 0 || requeuedPasswords > 0)
                {
                    fields.Add($"workerFailures={workerFailures}");
                    fields.Add($"requeuedPasswords={requeuedPasswords}");
                }
            }

            Append(string.Join('\t', fields));
        }

        /// <summary>追加会话尾：各状态计数与结束时间</summary>
        public void WriteSummary(IReadOnlyList<TestOutcome> outcomes)
        {
            int Count(Func<TestOutcome, bool> predicate) => outcomes.Count(predicate);

            Append(string.Join('\t',
                "# done",
                Now(),
                $"found={Count(outcome => Ledger.StatusOf(outcome) == "found")}",
                $"notFound={Count(outcome => Ledger.StatusOf(outcome) == "not-found")}",
                $"skipped={Count(outcome => Ledger.StatusOf(outcome) == "skipped")}",
                $"mismatch={Count(outcome => Ledger.StatusOf(outcome) == "password-mismatch")}",
                $"error={Count(outcome => Ledger.StatusOf(outcome) == "error")}",
                $"scanned={Count(outcome => Ledger.StatusOf(outcome) == "scanned")}"));
        }

        private void Append(string line)
        {
            try
            {
                string? directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch (Exception ex)
            {
                if (warned)
                {
                    return;
                }

                warned = true;
                Ui.WriteWarning(string.Format(Resources.LogWriteFailed, ex.Message));
            }
        }

        /// <summary>制表符/换行会把一行记录拆坏（密码与文件名都可能带）；替换成空格</summary>
        private static string Clean(string value) =>
            value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

        private static string Now() =>
            DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    }
}
