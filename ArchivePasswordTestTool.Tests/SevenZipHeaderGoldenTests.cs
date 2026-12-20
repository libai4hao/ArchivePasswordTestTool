using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// SevenZipHeaderReader 的稳定 golden corpus。
/// <para>
/// 固定夹具锁住 <c>TryReadProofMaterial</c> 的完整头部字节（SHA-256）、sample 区间与
/// <c>TryRead</c> 在压缩归档上的拒绝结果；另外用真实 7z 生成的存储模式样本锁住
/// <c>SevenZipStoreLayout</c> 的字段契约（AES salt/IV 随机，只锁长度与首字节）。
/// 拆分解析器前后必须逐字段一致。
/// </para>
/// </summary>
[Collection(TestDataCollection.Name)]
public sealed class SevenZipHeaderGoldenTests(TestDataFixture fx)
{
    private static string BaselinePath =>
        Path.Combine(TestPaths.RepoRoot, "docs", "baseline", "sevenzip-header-golden.json");

    [Fact]
    public void FixtureCorpusMatchesGolden()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(BaselinePath));
        JsonElement fixtures = doc.RootElement.GetProperty("fixtures");

        Assert.True(fixtures.GetArrayLength() >= 8, "golden corpus 不得缩减到 8 个夹具以下");

        foreach (JsonElement row in fixtures.EnumerateArray())
        {
            string name = row.GetProperty("fixture").GetString()!;
            string path = fx.Archive(name);
            (_, long signatureOffset) = ArchiveFormatDetector.DetectArchiveFormat(path);

            Assert.Equal(row.GetProperty("signatureOffset").GetInt64(), signatureOffset);

            using var stream = File.OpenRead(path);
            SevenZipProofLayout? proof = SevenZipHeaderReader.TryReadProofMaterial(stream, signatureOffset);
            Assert.NotNull(proof);
            Assert.Equal(row.GetProperty("headerLength").GetInt32(), proof!.Header.Length);
            Assert.Equal(
                row.GetProperty("headerSha256").GetString(),
                Convert.ToHexString(SHA256.HashData(proof.Header)).ToLowerInvariant());
            Assert.Equal(row.GetProperty("sampleOffset").GetInt64(), proof.SampleOffset);
            Assert.Equal(row.GetProperty("sampleSize").GetInt64(), proof.SampleSize);
            Assert.Equal(row.GetProperty("hasSample").GetBoolean(), proof.HasSample);

            JsonElement expectedStore = row.GetProperty("storeLayout");
            SevenZipStoreLayout? store = SevenZipHeaderReader.TryRead(path, signatureOffset);
            Assert.Equal(expectedStore.ValueKind == JsonValueKind.Null, store is null);
        }
    }

    [Fact]
    public void StoreSampleLayoutMatchesGolden()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(BaselinePath));
        JsonElement expected = doc.RootElement.GetProperty("storeSample");

        string dir = Path.Combine(Path.GetTempPath(), "ApttGoldenStore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            byte[] payload = new byte[4096];
            payload[3] = 0x18;
            Encoding.ASCII.GetBytes("ftyp").CopyTo(payload, 4);
            Encoding.ASCII.GetBytes("isom").CopyTo(payload, 8);

            string input = Path.Combine(dir, "Sample.mp4");
            File.WriteAllBytes(input, payload);
            string archive = Path.Combine(dir, "Sample.7z");

            var startInfo = new ProcessStartInfo(fx.SevenZipExe, $"a -t7z -mx=0 -pCorrect123! -y \"{archive}\" \"{input}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using (Process process = Process.Start(startInfo)!)
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                Assert.True(process.WaitForExit(30_000), "7z.exe 生成 store 样本超时");
                Assert.True(process.ExitCode == 0, $"7z.exe 生成 store 样本失败（{process.ExitCode}）：{stdout}{stderr}");
            }

            SevenZipStoreLayout? layout = SevenZipHeaderReader.TryRead(archive, signatureOffset: 0);

            Assert.NotNull(layout);
            byte[] aesProperties = layout!.AesProperties;
            Assert.Equal(expected.GetProperty("aesPropertiesLength").GetInt32(), aesProperties.Length);
            Assert.Equal(
                expected.GetProperty("aesPropertiesFirstByteHex").GetString(),
                Convert.ToHexString(aesProperties.AsSpan(0, 1)).ToLowerInvariant());
            Assert.Equal(expected.GetProperty("packedOffset").GetInt64(), layout.PackedOffset);
            Assert.Equal(expected.GetProperty("packedSize").GetInt64(), layout.PackedSize);
            Assert.Equal(expected.GetProperty("entryName").GetString(), layout.EntryName);
            Assert.Equal(
                expected.GetProperty("contentMethodHex").GetString(),
                Convert.ToHexString(layout.ContentMethod).ToLowerInvariant());

            JsonElement contentProperties = expected.GetProperty("contentPropertiesHex");
            Assert.Equal(
                contentProperties.ValueKind == JsonValueKind.Null ? null : contentProperties.GetString(),
                layout.ContentProperties is null ? null : Convert.ToHexString(layout.ContentProperties).ToLowerInvariant());
            Assert.Equal(expected.GetProperty("contentSize").GetUInt64(), layout.ContentSize);
            Assert.Equal(expected.GetProperty("isCopyContent").GetBoolean(), layout.IsCopyContent);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}