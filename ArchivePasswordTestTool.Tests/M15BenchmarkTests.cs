using System.Diagnostics;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// M15-2 基准：账本整体重写与归档/字典内容哈希。只量不设耗时阈值（重型基准，默认跳过）。
/// <para>
/// 运行：<c>$env:APTT_HEAVY_TESTS="1"; dotnet test ... --filter "FullyQualifiedName~M15BenchmarkTests"</c>；
/// 账本规模可用 <c>APTT_BENCH_LEDGER_N</c> 覆盖（默认 <c>100,1000</c>，大样本可写 <c>100,1000,10000</c>）。
/// </para>
/// </summary>
public sealed class M15BenchmarkTests(ITestOutputHelper output)
{
    [HeavyFact]
    public void LedgerRewriteScaling()
    {
        int[] sizes = ParseSizes(Environment.GetEnvironmentVariable("APTT_BENCH_LEDGER_N"), [100, 1000]);
        string dir = Path.Combine(Path.GetTempPath(), "ApttBenchLedger-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            foreach (int count in sizes)
            {
                // 与 BatchRunner 的生产接线一致：传入总目标数，>200 时启用节流（每 25 条或每 5 秒落盘）
                var writer = new LedgerWriter(
                    Path.Combine(dir, $"ledger-{count}.json"),
                    new Options(),
                    dictionaryFingerprint: "0123456789abcdef",
                    manifest: new LedgerManifest
                    {
                        StageCatalogVersion = ResumeManifest.StageCatalogVersion,
                        CandidatePlanFingerprint = "0123456789abcdef",
                        DictionarySetFingerprint = "fedcba9876543210",
                    },
                    runId: "m15bench",
                    expectedTargets: count);

                long bytesWritten = 0;
                int writes = 0;
                DateTime? lastWriteUtc = null;
                long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                var stopwatch = Stopwatch.StartNew();
                for (int i = 0; i < count; i++)
                {
                    writer.Add(CreateOutcome(i));

                    // 只在文件确实被重写（修改时间变化或首次创建）时累计逻辑写入量
                    DateTime? stamp = File.Exists(writer.Path) ? File.GetLastWriteTimeUtc(writer.Path) : null;
                    if (stamp is not null && stamp != lastWriteUtc)
                    {
                        bytesWritten += new FileInfo(writer.Path).Length;
                        writes++;
                        lastWriteUtc = stamp;
                    }
                }

                // 批次结束强制落盘：把节流攒下的最后一批计入耗时与实际写入
                writer.Flush();
                if (File.Exists(writer.Path))
                {
                    bytesWritten += new FileInfo(writer.Path).Length;
                    writes++;
                }

                stopwatch.Stop();
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                long finalBytes = new FileInfo(writer.Path).Length;
                Process process = Process.GetCurrentProcess();
                process.Refresh();

                output.WriteLine(
                    $"ledger targets={count} throttled={writer.Throttled} writes={writes} elapsedMs={stopwatch.ElapsedMilliseconds} "
                    + $"avgMsPerWrite={stopwatch.Elapsed.TotalMilliseconds / Math.Max(1, writes):F3} "
                    + $"bytesWritten={bytesWritten} finalBytes={finalBytes} "
                    + $"allocatedMB={allocated / 1048576.0:F1} peakWorkingSetMB={process.PeakWorkingSet64 / 1048576.0:F1}");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [HeavyFact]
    public void HashAndFingerprintThroughput()
    {
        const int fileSize = 256 * 1024 * 1024;
        string dir = Path.Combine(Path.GetTempPath(), "ApttBenchHash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "large.bin");

        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(fileSize);
            }

            var stopwatch = Stopwatch.StartNew();
            string fileHash = ResumeManifest.HashFileContent(path);
            stopwatch.Stop();
            output.WriteLine(
                $"hash fileMiB={fileSize / 1048576} kind=raw elapsedMs={stopwatch.ElapsedMilliseconds} "
                + $"rateMiBps={fileSize / 1048576.0 / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds):F1} hashLen={fileHash.Length}");

            stopwatch.Restart();
            ArchiveIdentity? identity = ArchiveIdentity.TryCompute(path);
            stopwatch.Stop();
            output.WriteLine(
                $"hash fileMiB={fileSize / 1048576} kind=archive-identity elapsedMs={stopwatch.ElapsedMilliseconds} "
                + $"rateMiBps={fileSize / 1048576.0 / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds):F1} ok={identity is not null}");

            stopwatch.Restart();
            string? fingerprint = ResumePlan.ContentFingerprint([path]);
            stopwatch.Stop();
            output.WriteLine(
                $"hash fileMiB={fileSize / 1048576} kind=dictionary-fingerprint elapsedMs={stopwatch.ElapsedMilliseconds} "
                + $"rateMiBps={fileSize / 1048576.0 / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds):F1} ok={fingerprint is not null}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static int[] ParseSizes(string? raw, int[] fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var sizes = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out int value) && value > 0)
            {
                sizes.Add(value);
            }
        }

        return sizes.Count > 0 ? [.. sizes] : fallback;
    }

    private static TestOutcome CreateOutcome(int index) => new(
        ArchivePath: $@"C:\bench\archives\sample-{index:D5}.7z",
        Inspected: true,
        Encrypted: true,
        Password: null,
        Tested: 1000 + index,
        Elapsed: TimeSpan.FromSeconds(12.345),
        ArchiveHash: "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        Error: null,
        Stage: "stage-2",
        Stages:
        [
            new StageOutcome(
                "fast-filter", StageStatus.Exhausted, 50 + index, TimeSpan.FromSeconds(0.5), null,
                "fastfilter", "fast-filter", "fp-fast"),
            new StageOutcome(
                "dictionary", StageStatus.Exhausted, 950, TimeSpan.FromSeconds(11.8), null,
                "threads", "dict-core", "fp-dict"),
        ],
        Status: StageStatus.Exhausted,
        Probe: new ArchiveProbe("7z", Encrypted: true, HeaderEncryption: false, Members: 3, Volumes: 1, SizeBytes: 123_456_789),
        TargetIdentity: "0123456789abcdef0123456789abcdef",
        Volumes: [new LedgerVolume { Name = $"sample-{index:D5}.7z.001", Length = 123_456_789 }]);
}
