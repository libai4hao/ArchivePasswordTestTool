using ArchivePasswordTestTool.Core;
using ArchivePasswordTestTool.Properties;
using Spectre.Console;
using System.Globalization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 只读扫描（-Scan）：只回答「这是什么包」，不测任何一个密码。
    /// <para>
    /// 用途是「先摸底再决定怎么跑」：几万个包里有多少加密、多少 header 加密、
    /// 哪些是 SFX、哪些分卷缺卷。这些信息在开测前就能拿到，成本只有打开归档头，
    /// 与字典大小无关。
    /// </para>
    /// <para>
    /// 与测密完全隔离：不建字典、不查在线服务、不解压、不写失败清单；
    /// 只写显式给的账本（-Json，status=scanned）与运行日志（-Log）。
    /// 退出码：默认 0；-StrictExitCodes 下有扫描错误返回 3（扫描没有「命中」概念）。
    /// </para>
    /// </summary>
    internal static class Scanner
    {
        public static int Run(
            IReadOnlyList<string> archives,
            Options options,
            LedgerWriter? ledger,
            RunLogWriter? runLog)
        {
            var outcomes = new List<TestOutcome>(archives.Count);
            int errors = 0;

            for (int i = 0; i < archives.Count; i++)
            {
                string archivePath = archives[i];
                Ui.WriteBatchPosition(i + 1, archives.Count, archivePath);

                TestOutcome outcome;
                try
                {
                    ArchiveChecks.EnsureComplete(archivePath);
                    using var context = new ArchiveContext(options.SevenZipDllPath, archivePath, password: null);
                    ArchiveInfo info = context.Info;
                    ArchiveProbe probe = ArchiveChecks.Probe(info, archivePath);

                    AnsiConsole.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        Resources.ScanLine,
                        archivePath,
                        probe.Format,
                        probe.Encrypted,
                        probe.HeaderEncryption,
                        probe.Members,
                        probe.Volumes,
                        probe.SizeBytes));

                    outcome = new TestOutcome(
                        archivePath,
                        Inspected: true,
                        Encrypted: probe.Encrypted,
                        Password: null,
                        Tested: 0,
                        Elapsed: TimeSpan.Zero,
                        ArchiveHash: string.Empty,
                        Error: null,
                        Extract: null,
                        Stage: string.Empty,
                        Stages: null,
                        Status: StageStatus.Scanned,
                        Probe: probe);
                }
                catch (Exception ex)
                {
                    errors++;
                    AnsiConsole.WriteLine(string.Format(
                        Resources.ScanError, archivePath, ex.Message));
                    outcome = TestOutcome.Failed(archivePath, ex.Message, FailureClassifier.Classify(ex));
                }

                outcomes.Add(outcome);
                ledger?.Add(outcome);
                runLog?.Add(outcome);
            }

            ledger?.Flush();
            AnsiConsole.WriteLine(string.Format(Resources.ScanSummary, outcomes.Count, errors));
            runLog?.WriteSummary(outcomes);

            return options.StrictExitCodes && errors > 0 ? 3 : 0;
        }
    }
}
