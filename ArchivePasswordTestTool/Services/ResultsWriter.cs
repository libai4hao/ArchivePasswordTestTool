using ArchivePasswordTestTool.Properties;
using System.Diagnostics;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 测试结果落盘（批量开始前统一确认一次，逐包写出 .txt；单包时可再询问是否定位文件）
    /// </summary>
    internal static class ResultsWriter
    {
        /// <summary>结果文件路径：与压缩包同目录，追加固定后缀</summary>
        public static string ResultPath(string archivePath) => $"{archivePath}[results].txt";

        /// <summary>
        /// 写出单个压缩包的结果。调用方负责在批量开始前询问一次是否保存，
        /// 并保证 <see cref="TestOutcome.ArchiveHash"/> 已计算（Runner 在 saveResults=true 时完成）。
        /// </summary>
        /// <param name="redactPasswords">
        /// -RedactPasswords：找到的密码非空时写脱敏行而不是明文（未加密/未找到的语义行不变）。
        /// </param>
        public static void Write(TestOutcome outcome, string dictionaryDisplayPath, bool redactPasswords = false)
        {
            string resultPath = ResultPath(outcome.ArchivePath);

            using StreamWriter testOut = new(resultPath, false);
            testOut.WriteLine(string.Format(Resources.TestResultArchive, outcome.ArchivePath));
            testOut.WriteLine(string.Format(Resources.TestResultDictionary, dictionaryDisplayPath));
            testOut.WriteLine(string.Format(Resources.TestResultElapsedTime, outcome.Elapsed));
            testOut.WriteLine(string.Format(Resources.TestResultArchiveHash, outcome.ArchiveHash));
            testOut.WriteLine(BuildPasswordLine(outcome.Password, outcome.Encrypted, redactPasswords));

            // 快筛签名否定得到的「未找到」并非逐条完整解密的结果：落盘报告里也写明，避免被当成确认结论
            if (outcome.Encrypted && string.IsNullOrEmpty(outcome.Password) && outcome.Inconclusive)
            {
                testOut.WriteLine(Resources.FastFilterExhausted);
            }

            // 阶梯明细：命中阶段 + 逐阶段状态/已测/耗时（出了"没找到"也能看出停在哪一级）
            if (outcome.Stages is { Count: > 0 } stages)
            {
                testOut.WriteLine(string.Format(Resources.StageResultLine, outcome.Stage, outcome.Status));
                foreach (StageOutcome stage in stages)
                {
                    testOut.WriteLine(string.Format(Resources.StageDetailLine, stage.Name, stage.Status, stage.Attempts, stage.Elapsed));
                }
            }

            if (outcome.Status == StageStatus.PasswordMismatch)
            {
                testOut.WriteLine(Resources.ExpectMismatchLine);
            }

            if (outcome.Extract is { } extract)
            {
                testOut.WriteLine(extract.Error is not null
                    ? string.Format(Resources.ExtractFailedLine, extract.Error)
                    : string.Format(Resources.ExtractResultLine, extract.Destination, extract.FileCount, extract.TotalBytes));
            }
        }

        /// <summary>单包批量结束后的"是否打开报告"确认；非交互终端静默跳过</summary>
        public static void OfferOpen(string resultPath)
        {
            if (!AnsiConsole.Profile.Out.IsTerminal || !AnsiConsole.Profile.Capabilities.Interactive)
            {
                return;
            }

            if (!InteractivePrompts.ConfirmSingleKey(Resources.ViewTestReportPrompt, true))
            {
                return;
            }

            Process.Start("explorer.exe", $"/select, \"{resultPath}\"");
        }

        /// <summary>
        /// 结果文件的密码行，三态：找到密码 / 加密但未找到 / 归档未加密。
        /// <para>
        /// 未加密必须单列一态：它的 password 是空串，若按「空即未找到」处理会写成
        /// 「未找到正确的解压密码」——不是找不到，是压根没有密码，会误导用户。
        /// 旧实现用 <c>password != null</c> 判定，未加密包甚至会留下一行空密码。
        /// </para>
        /// </summary>
        internal static string BuildPasswordLine(string? password, bool archiveEncrypted, bool redactPassword = false)
        {
            if (!archiveEncrypted)
            {
                return Resources.TestResultArchiveNotEncrypted;
            }

            if (string.IsNullOrEmpty(password))
            {
                return Resources.TestResultPasswordNotFound;
            }

            if (redactPassword)
            {
                return Resources.TestResultPasswordRedacted;
            }

            return string.Format(Resources.TestResultDecompressionPassword, password);
        }
    }
}
