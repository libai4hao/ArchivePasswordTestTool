using System.Security.Cryptography;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// M15-3：启动阶段大文件哈希（归档身份 / 字典内容摘要）的进度回调。
/// 只验证回调语义与哈希结果不变；进度条渲染仅在真实交互终端出现。
/// </summary>
public sealed class HashingProgressTests
{
    [Fact]
    public void HashFileContentReportsCumulativeProgressAndMatchesBaseline()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApttHashProgress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "sample.bin");
            byte[] data = CreateData(2_500_000);
            File.WriteAllBytes(path, data);
            string expected = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

            var reports = new List<long>();
            string actual = ResumeManifest.HashFileContent(path, reports.Add);

            Assert.Equal(expected, actual);
            AssertProgressReports(reports, data.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ArchiveIdentityProgressSpansVolumesAndKeepsSameFingerprint()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApttIdentityProgress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, "big.7z.001");
            string second = Path.Combine(dir, "big.7z.002");
            byte[] data1 = CreateData(1_500_000);
            byte[] data2 = CreateData(600_000);
            File.WriteAllBytes(first, data1);
            File.WriteAllBytes(second, data2);

            ArchiveIdentity? baseline = ArchiveIdentity.TryCompute(first);
            Assert.NotNull(baseline);

            var reports = new List<long>();
            ArchiveIdentity? withProgress = ArchiveIdentity.TryCompute(first, reports.Add);

            Assert.NotNull(withProgress);
            Assert.Equal(baseline!.Fingerprint, withProgress!.Fingerprint);
            Assert.Equal(2, withProgress.Volumes.Count);
            AssertProgressReports(reports, data1.Length + data2.Length);
            Assert.Contains(reports, bytes => bytes > data1.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DictionaryContentFingerprintReportsProgressAcrossFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ApttDictProgress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string first = Path.Combine(dir, "a.dict");
            string second = Path.Combine(dir, "b.dict");
            byte[] data1 = CreateData(1_300_000);
            byte[] data2 = CreateData(450_000);
            File.WriteAllBytes(first, data1);
            File.WriteAllBytes(second, data2);

            string? baseline = ResumePlan.ContentFingerprint([first, second]);
            Assert.NotNull(baseline);

            var reports = new List<long>();
            string? withProgress = ResumePlan.ContentFingerprint([first, second], reports.Add);

            Assert.Equal(baseline, withProgress);
            AssertProgressReports(reports, data1.Length + data2.Length);
            Assert.Contains(reports, bytes => bytes > data1.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 31 + 7);
        }

        return data;
    }

    private static void AssertProgressReports(List<long> reports, long expectedTotal)
    {
        Assert.NotEmpty(reports);
        Assert.Equal(expectedTotal, reports[^1]);
        long previous = 0;
        foreach (long bytes in reports)
        {
            Assert.True(bytes > previous, $"进度回调必须严格递增：上一条 {previous}，当前 {bytes}");
            Assert.True(bytes <= expectedTotal, $"进度回调超过总字节数：{bytes} > {expectedTotal}");
            previous = bytes;
        }
    }
}
