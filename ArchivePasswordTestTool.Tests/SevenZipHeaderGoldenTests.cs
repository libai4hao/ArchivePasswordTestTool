using System.Security.Cryptography;
using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// SevenZipHeaderReader 的自包含 golden corpus。
/// <para>
/// <c>docs/baseline/sevenzip-header-golden.json</c> 内嵌 7 份由 7-Zip 26.05 生成的小型归档
/// （plain、store、header 加密、multi 三种形态、带前缀的 SFX），当前解析器对每份归档的
/// <c>TryReadProofMaterial</c> / <c>TryRead</c> 输出已逐字段固定。字节在仓库内固定，
/// 不依赖现场重建的 TestData（其盐/IV 与 payload 随机，无法跨机器比对哈希）。
/// </para>
/// </summary>
public sealed class SevenZipHeaderGoldenTests
{
    private static string BaselinePath =>
        Path.Combine(TestPaths.RepoRoot, "docs", "baseline", "sevenzip-header-golden.json");

    [Fact]
    public void CorpusMatchesGolden()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(BaselinePath));
        JsonElement archives = doc.RootElement.GetProperty("archives");

        Assert.True(archives.GetArrayLength() >= 7, "golden corpus 不得缩减到 7 份归档以下");

        string dir = Path.Combine(Path.GetTempPath(), "ApttGoldenCorpus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            foreach (JsonElement row in archives.EnumerateArray())
            {
                string name = row.GetProperty("name").GetString()!;
                string path = Path.Combine(dir, name);
                File.WriteAllBytes(path, Convert.FromBase64String(row.GetProperty("archiveBase64").GetString()!));

                (_, long detectedOffset) = ArchiveFormatDetector.DetectArchiveFormat(path);
                long signatureOffset = row.GetProperty("signatureOffset").GetInt64();
                Assert.Equal(signatureOffset, detectedOffset);

                using var stream = File.OpenRead(path);
                SevenZipProofLayout? proof = SevenZipHeaderReader.TryReadProofMaterial(stream, signatureOffset);
                JsonElement expectedProof = row.GetProperty("proof");
                Assert.NotNull(proof);
                Assert.Equal(expectedProof.GetProperty("headerLength").GetInt32(), proof!.Header.Length);
                Assert.Equal(
                    expectedProof.GetProperty("headerSha256").GetString(),
                    Convert.ToHexString(SHA256.HashData(proof.Header)).ToLowerInvariant());
                Assert.Equal(expectedProof.GetProperty("sampleOffset").GetInt64(), proof.SampleOffset);
                Assert.Equal(expectedProof.GetProperty("sampleSize").GetInt64(), proof.SampleSize);
                Assert.Equal(expectedProof.GetProperty("hasSample").GetBoolean(), proof.HasSample);

                SevenZipStoreLayout? store = SevenZipHeaderReader.TryRead(path, signatureOffset);
                JsonElement expectedStore = row.GetProperty("storeLayout");
                if (expectedStore.ValueKind == JsonValueKind.Null)
                {
                    Assert.Null(store);
                    continue;
                }

                Assert.NotNull(store);
                Assert.Equal(expectedStore.GetProperty("aesPropertiesHex").GetString(), Hex(store!.AesProperties));
                Assert.Equal(expectedStore.GetProperty("packedOffset").GetInt64(), store.PackedOffset);
                Assert.Equal(expectedStore.GetProperty("packedSize").GetInt64(), store.PackedSize);
                Assert.Equal(expectedStore.GetProperty("entryName").GetString(), store.EntryName);
                Assert.Equal(expectedStore.GetProperty("contentMethodHex").GetString(), Hex(store.ContentMethod));

                JsonElement contentProperties = expectedStore.GetProperty("contentPropertiesHex");
                Assert.Equal(
                    contentProperties.ValueKind == JsonValueKind.Null ? null : contentProperties.GetString(),
                    store.ContentProperties is null ? null : Hex(store.ContentProperties));
                Assert.Equal(expectedStore.GetProperty("contentSize").GetUInt64(), store.ContentSize);
                Assert.Equal(expectedStore.GetProperty("isCopyContent").GetBoolean(), store.IsCopyContent);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}