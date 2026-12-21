using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace ArchivePasswordTestTool.Tests;

/// <summary>
/// 归档头解析异常输入鲁棒性（M13）：固定随机种子，不依赖外部 fuzz 框架。
/// <para>
/// 目标不是验证某个合法字段，而是保证 7z / ZIP / RAR4 / RAR5 的解析入口面对
/// 截断、位翻转、超大长度/偏移与纯随机字节时只返回“解析失败/空结果”，
/// 不抛未处理异常、不产出越界条目、不因畸形长度字段把内存/时间撑爆。
/// </para>
/// </summary>
public sealed class HeaderParsingRobustnessTests
{
    [Fact]
    public void SevenZipParsersSurviveMutatedGoldenCorpusAndRandomBytes()
    {
        string baselinePath = Path.Combine(TestPaths.RepoRoot, "docs", "baseline", "sevenzip-header-golden.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(baselinePath));
        JsonElement archives = doc.RootElement.GetProperty("archives");

        var rng = new DeterministicRng(0x7A11_0F13_2026_1221UL);
        string tempDir = Path.Combine(Path.GetTempPath(), "ApttHeaderFuzz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            int fileIndex = 0;
            foreach (JsonElement row in archives.EnumerateArray())
            {
                byte[] seedArchive = Convert.FromBase64String(row.GetProperty("archiveBase64").GetString()!);

                for (int i = 0; i < 80; i++)
                {
                    byte[] mutated = Mutate(seedArchive, ref rng);
                    using (var stream = new MemoryStream(mutated, writable: false))
                    {
                        SevenZipProofLayout? proof = SevenZipHeaderReader.TryReadProofMaterial(stream, 0);
                        AssertProofLayoutIsSane(proof);

                        SevenZipHashLayout? hash = SevenZipHeaderReader.TryReadHashLayout(stream, 0);
                        Assert.True(hash is null || hash.Folders is not null);
                    }

                    // 文件入口（public TryRead(path)）走与流入口不同的 FileStream 分支；
                    // 抽少量变异落盘覆盖整条链路，控制临时文件 IO 数量。
                    if (i < 16)
                    {
                        string path = Path.Combine(tempDir, $"m{fileIndex++}.7z");
                        File.WriteAllBytes(path, mutated);
                        SevenZipStoreLayout? store = SevenZipHeaderReader.TryRead(path, 0);
                        if (store is not null)
                        {
                            Assert.True(store.PackedOffset >= 0);
                            Assert.True(store.PackedSize >= 0);
                        }
                    }
                }
            }

            for (int i = 0; i < 120; i++)
            {
                byte[] random = RandomBytes(0, 512, ref rng);
                if (random.Length >= 6 && i % 2 == 0)
                {
                    new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }.CopyTo(random, 0);
                }

                using var stream = new MemoryStream(random, writable: false);
                AssertProofLayoutIsSane(SevenZipHeaderReader.TryReadProofMaterial(stream, 0));
                _ = SevenZipHeaderReader.TryReadHashLayout(stream, 0);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SevenZipParsersRejectOverflowingNextHeaderOffset()
    {
        // nextHeaderOffset 落点还在 long 内，但 + nextHeaderSize 时越过 long.MaxValue：
        // 旧实现里的 `position + size > length` 会溢出成负数而误判为“未越界”。
        byte[] bytes = new byte[32];
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12), (ulong)(long.MaxValue - 40));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(20), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 0);

        using var stream = new MemoryStream(bytes, writable: false);
        Assert.Null(SevenZipHeaderReader.TryReadProofMaterial(stream, 0));
        Assert.Null(SevenZipHeaderReader.TryReadHashLayout(stream, 0));
        Assert.Null(SevenZipHeaderReader.TryReadProofMaterial(stream, -1));
        Assert.Null(SevenZipHeaderReader.TryReadProofMaterial(stream, long.MaxValue));
        Assert.Null(SevenZipHeaderReader.TryReadHashLayout(stream, long.MaxValue));

        string path = Path.Combine(Path.GetTempPath(), $"ApttOverflow{Guid.NewGuid():N}.7z");
        try
        {
            File.WriteAllBytes(path, bytes);
            Assert.Null(SevenZipHeaderReader.TryRead(path, 0));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ZipParsersSurviveMalformedCentralDirectoryAndLocalHeaders()
    {
        byte[] validZip = CreateMinimalZip();
        var rng = new DeterministicRng(0x21F0_AA50_2026_1221UL);

        for (int i = 0; i < 240; i++)
        {
            byte[] data = i < 200
                ? Mutate(validZip, ref rng)
                : RandomBytes(0, 1024, ref rng);
            if (i >= 180 && i % 3 == 0 && data.Length >= 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data, 0x04034B50);
            }

            using var stream = new MemoryStream(data, writable: false);
            AssertZipEntriesAreSane(ZipCentralDirectory.ReadEntries(stream, 0, maxEntries: 64), 64);
            AssertZipEntriesAreSane(ZipEntryReader.ReadEntries(stream, 0, maxEntries: 64), 64);
        }

        // 显式畸形：EOCD 存在但指向不存在的中央目录 / ZIP64 定位器缺失 / 中央目录长度巨大。
        List<byte[]> malformed =
        [
            [],
            [0x50, 0x4B, 0x05, 0x06],
            BuildEocd(entryCount: 0, directorySize: 0, directoryOffset: 0),
            BuildEocd(entryCount: 0xFFFF, directorySize: 1, directoryOffset: 0),
            BuildEocd(entryCount: 1, directorySize: uint.MaxValue, directoryOffset: uint.MaxValue),
            BuildEocd(entryCount: 1, directorySize: 46, directoryOffset: uint.MaxValue - 1),
        ];

        foreach (byte[] bytes in malformed)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            AssertZipEntriesAreSane(ZipCentralDirectory.ReadEntries(stream, 0, maxEntries: 64), 64);
            AssertZipEntriesAreSane(ZipEntryReader.ReadEntries(stream, 0, maxEntries: 64), 64);
        }
    }

    [Fact]
    public void Rar4LayoutReaderSurvivesMalformedInputs()
    {
        var rng = new DeterministicRng(0x4A44_2026_1221UL);
        for (int i = 0; i < 300; i++)
        {
            byte[] data = RandomBytes(0, 600, ref rng);
            if (data.Length >= Rar4HeaderReader.SignatureSize + Rar4HeaderReader.MainHeaderBaseSize)
            {
                Rar4HeaderReader.Signature.CopyTo(data, 0);
                // 一半样本把主头类型/长度/头加密位填成看似合法的值，逼解析器走更深路径
                if (i % 2 == 0)
                {
                    data[9] = Rar4HeaderReader.TypeMain;
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)(rng.NextInt(4) == 0 ? Rar4HeaderReader.MhdPassword : 0));
                    BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(Rar4HeaderReader.MainHeaderBaseSize + rng.NextInt(64)));
                }
            }

            using var stream = new MemoryStream(data, writable: false);
            bool ok = Rar4HeaderReader.TryReadLayout(stream, 0, out Rar4ArchiveLayout layout);
            if (!ok)
            {
                continue;
            }

            Assert.NotNull(layout.Files);
            Assert.NotNull(layout.HeaderSalt);
            Assert.True(layout.HeaderCipherAvailable >= 0);
            Assert.True(layout.HeaderCipherOffset >= -1);
            foreach (Rar4FileEntry file in layout.Files)
            {
                Assert.NotNull(file.Name);
                Assert.NotNull(file.Salt);
                Assert.True(file.DataOffset >= 0);
            }
        }
    }

    [Fact]
    public void Rar5HeaderAndCryptReadersSurviveMalformedInputs()
    {
        var rng = new DeterministicRng(0x5A55_2026_1221UL);
        for (int i = 0; i < 320; i++)
        {
            byte[] data = RandomBytes(0, 700, ref rng);
            if (data.Length >= 8 && i % 2 == 0)
            {
                Rar5HeaderReader.Signature.CopyTo(data, 0);
            }

            using var stream = new MemoryStream(data, writable: false);
            _ = Rar5HeaderReader.TryReadCryptParameters(stream, 0, out Rar5CryptParameters parameters);
            if (parameters.Salt is not null)
            {
                Assert.InRange(parameters.Salt.Length, 0, Rar5HeaderReader.CryptSaltSize);
                Assert.True(parameters.Iv is null || parameters.Iv.Length <= Rar5HeaderReader.CryptSaltSize);
                Assert.True(parameters.PswCheck is null || parameters.PswCheck.Length <= Rar5HeaderReader.CryptPswCheckSize);
                Assert.InRange(parameters.KdfCount, 0, Rar5HeaderReader.MaxKdfCount);
            }

            bool headerOk = Rar5HeaderReader.TryReadHeader(stream, 0, out Rar5Header header);
            if (headerOk)
            {
                Assert.NotNull(header.Raw);
                Assert.NotNull(header.Body);
                Assert.NotNull(header.Extra);
                Assert.True(header.TotalSize > 0);
                Assert.True(header.DataSize >= 0);

                if (i % 3 == 0)
                {
                    _ = Rar5HeaderReader.TryParseCryptBody(header.Body, hasIv: false, out _);
                    _ = Rar5HeaderReader.TryParseCryptBody(header.Body, hasIv: true, out _);
                    _ = Rar5HeaderReader.TryFindCryptRecord(header.Extra, out _);
                }
            }

            int cursor = 0;
            _ = Rar5HeaderReader.TryReadVint(data, ref cursor, out _);
            Assert.InRange(cursor, 0, data.Length);
        }

        // 显式边界：超长 vint / 截断 vint / size 越界的 extra 记录。
        int overflowCursor = 0;
        Assert.False(Rar5HeaderReader.TryReadVint([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], ref overflowCursor, out _));
        int truncatedCursor = 0;
        Assert.False(Rar5HeaderReader.TryReadVint([0x80, 0x80], ref truncatedCursor, out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([], out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([0x00], out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([0x7F], out _));
        Assert.False(Rar5HeaderReader.TryParseCryptBody([], hasIv: false, out _));
        Assert.False(Rar5HeaderReader.TryParseCryptBody([0x00, 0x00, 0xFF], hasIv: false, out _));
    }

    private static void AssertProofLayoutIsSane(SevenZipProofLayout? proof)
    {
        if (proof is null)
        {
            return;
        }

        Assert.NotNull(proof.Header);
        Assert.InRange(proof.Header.Length, 1, 1024 * 1024);
        Assert.True(proof.SampleOffset >= -1);
        Assert.True(proof.SampleSize >= 0);
    }

    private static void AssertZipEntriesAreSane(List<ZipEntry> entries, int maxEntries)
    {
        Assert.NotNull(entries);
        Assert.True(entries.Count <= maxEntries);
        foreach (ZipEntry entry in entries)
        {
            Assert.NotNull(entry.Name);
            Assert.True(entry.DataOffset >= 0, $"DataOffset 越界：{entry.DataOffset}");
            Assert.True(entry.HeaderOffset >= 0, $"HeaderOffset 越界：{entry.HeaderOffset}");
            Assert.True(entry.PackedSize >= 0, $"PackedSize 越界：{entry.PackedSize}");
            Assert.True(entry.UnpackedSize >= 0, $"UnpackedSize 越界：{entry.UnpackedSize}");
            Assert.True(entry.HeaderLength >= 30, $"HeaderLength 异常：{entry.HeaderLength}");
        }
    }

    private static byte[] CreateMinimalZip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = archive.CreateEntry("a.txt", CompressionLevel.NoCompression);
            using Stream entryStream = entry.Open();
            entryStream.Write("hello header fuzz"u8);
        }

        return stream.ToArray();
    }

    private static byte[] BuildEocd(ushort entryCount, uint directorySize, uint directoryOffset)
    {
        byte[] bytes = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), entryCount);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), directoryOffset);
        return bytes;
    }

    private static byte[] Mutate(byte[] source, ref DeterministicRng rng)
    {
        if (source.Length == 0)
        {
            return [];
        }

        byte[] copy = source.ToArray();
        int mode = rng.NextInt(5);
        if (mode == 0)
        {
            return copy.AsSpan(0, rng.NextInt(copy.Length + 1)).ToArray();
        }

        int flips = 1 + rng.NextInt(8);
        for (int i = 0; i < flips; i++)
        {
            copy[rng.NextInt(copy.Length)] = rng.NextByte();
        }

        if (mode == 1 && copy.Length > 16)
        {
            return copy.AsSpan(0, rng.NextInt(copy.Length)).ToArray();
        }

        return copy;
    }

    private static byte[] RandomBytes(int minLength, int maxLength, ref DeterministicRng rng)
    {
        int length = minLength + rng.NextInt(maxLength - minLength + 1);
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = rng.NextByte();
        }

        return bytes;
    }

    /// <summary>固定种子 SplitMix64：跨运行时/平台结果稳定，避免 xUnit 随机失败不可复现。</summary>
    private struct DeterministicRng(ulong seed)
    {
        private ulong _state = seed;

        public byte NextByte() => (byte)(NextUInt64() >> 56);

        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 1)
            {
                return 0;
            }

            return (int)(NextUInt64() % (ulong)maxExclusive);
        }

        private ulong NextUInt64()
        {
            _state += 0x9E3779B97F4A7C15UL;
            ulong z = _state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}