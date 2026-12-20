using System.Text.Json;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 失败清单记录（扁平字段，走 JSON 源生成 WorkerJsonContext，AOT 安全）。
    /// 阶段明细以文本进结果文件，不进 JSONL。
    /// 安全提示：extract-failed 等场景默认会明文记录 password（与结果文件既有行为一致）；
    /// 传 -RedactPasswords 后改为记录 &lt;redacted&gt;。
    /// </summary>
    internal sealed class FailureRecord
    {
        public string Time { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public long Attempts { get; set; }
        public string Stage { get; set; } = string.Empty;
        public double Elapsed { get; set; }
        public long Size { get; set; }
        public string? Reason { get; set; }
        public string? Password { get; set; }
    }

    /// <summary>
    /// 失败清单 JSONL（只追加）：&lt;目标目录&gt;/aptt-failures.jsonl，-FailureLog 改路径，-NoFailureLog 关闭。
    /// kind ∈ not-found | timeout | password-mismatch | extract-failed | archive-error。
    /// 目录不可写时改写系统临时目录。
    /// </summary>
    internal static class FailureLog
    {
        public static void Append(TestOutcome outcome, Options options)
        {
            if (options.NoFailureLog)
            {
                return;
            }

            string? kind = Classify(outcome);
            if (kind is null)
            {
                return;
            }

            var record = new FailureRecord
            {
                Time = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Name = Path.GetFileName(outcome.ArchivePath),
                Path = outcome.ArchivePath,
                Kind = kind,
                Status = outcome.Status.ToString(),
                Attempts = outcome.Tested,
                Stage = outcome.Stage,
                Elapsed = Math.Round(outcome.Elapsed.TotalSeconds, 3),
                Size = SafeLength(outcome.ArchivePath),
                Reason = outcome.Error ?? outcome.Extract?.Error,
                // -RedactPasswords 时失败记录里的密码同样脱敏（例如 extract-failed 会带出命中密码）
                Password = SecretRedaction.Apply(outcome.Password, options.RedactPasswords),
            };

            string line = JsonSerializer.Serialize(record, WorkerJsonContext.Default.FailureRecord) + Environment.NewLine;
            string primary = options.FailureLogPath
                ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outcome.ArchivePath))!, "aptt-failures.jsonl");

            if (TryAppend(primary, line))
            {
                return;
            }

            // 目录不可写：退到系统临时目录
            TryAppend(Path.Combine(Path.GetTempPath(), "aptt-failures.jsonl"), line);
        }

        private static string? Classify(TestOutcome outcome)
        {
            if (outcome.Error is not null)
            {
                return "archive-error";
            }
            if (!outcome.Encrypted)
            {
                return null; // 未加密，非失败
            }
            if (outcome.Status == StageStatus.PasswordMismatch)
            {
                return "password-mismatch";
            }
            if (outcome.Extract?.Error is not null)
            {
                return "extract-failed";
            }
            if (string.IsNullOrEmpty(outcome.Password))
            {
                return outcome.Status == StageStatus.Timeout ? "timeout" : "not-found";
            }
            return null; // 找到且解压正常
        }

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        private static bool TryAppend(string path, string line)
        {
            try
            {
                File.AppendAllText(path, line);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}