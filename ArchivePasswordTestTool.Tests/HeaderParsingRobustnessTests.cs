using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using ArchivePasswordTestTool.Proof;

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
                        AssertProofLayoutIsSane(proof, mutated.Length);

                        SevenZipHashLayout? hash = SevenZipHeaderReader.TryReadHashLayout(stream, 0);
                        AssertHashLayoutIsSane(hash, mutated.Length);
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
                            AssertStoreLayoutIsSane(store, mutated.Length);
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
                AssertProofLayoutIsSane(SevenZipHeaderReader.TryReadProofMaterial(stream, 0), random.Length);
                AssertHashLayoutIsSane(SevenZipHeaderReader.TryReadHashLayout(stream, 0), random.Length);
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
            AssertZipEntriesAreSane(ZipCentralDirectory.ReadEntries(stream, 0, maxEntries: 64), 64, data.Length);
            AssertZipEntriesAreSane(ZipEntryReader.ReadEntries(stream, 0, maxEntries: 64), 64, data.Length);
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
            AssertZipEntriesAreSane(ZipCentralDirectory.ReadEntries(stream, 0, maxEntries: 64), 64, bytes.Length);
            AssertZipEntriesAreSane(ZipEntryReader.ReadEntries(stream, 0, maxEntries: 64), 64, bytes.Length);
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

            AssertRar4LayoutIsSane(layout, data.Length);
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
            AssertRar5CryptParametersAreSane(parameters);

            bool headerOk = Rar5HeaderReader.TryReadHeader(stream, 0, out Rar5Header header);
            if (headerOk)
            {
                AssertRar5HeaderIsSane(header, data.Length, headerStart: 0);

                if (i % 3 == 0)
                {
                    _ = Rar5HeaderReader.TryParseCryptBody(header.Body, hasIv: false, out Rar5CryptParameters noIv);
                    AssertRar5CryptParametersAreSane(noIv);
                    _ = Rar5HeaderReader.TryParseCryptBody(header.Body, hasIv: true, out Rar5CryptParameters withIv);
                    AssertRar5CryptParametersAreSane(withIv);
                    _ = Rar5HeaderReader.TryFindCryptRecord(header.Extra, out Rar5CryptParameters fromExtra);
                    AssertRar5CryptParametersAreSane(fromExtra);
                }
            }

            int cursor = 0;
            _ = Rar5HeaderReader.TryReadVint(data, ref cursor, out _);
            Assert.InRange(cursor, 0, data.Length);
        }

        // 显式边界：超长 vint / 截断 vint / size 越界的 extra 记录。
        int overflowCursor = 0;
        Assert.False(Rar5HeaderReader.TryReadVint([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], ref overflowCursor, out _));

        // 第 10 字节（shift=63）只有 bit0 能落到 ulong 的最高位；0x02 会静默溢出成 0，必须拒绝
        int terminatingOverflowCursor = 0;
        Assert.False(Rar5HeaderReader.TryReadVint([0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02], ref terminatingOverflowCursor, out _));
        int truncatedCursor = 0;
        Assert.False(Rar5HeaderReader.TryReadVint([0x80, 0x80], ref truncatedCursor, out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([], out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([0x00], out _));
        Assert.False(Rar5HeaderReader.TryFindCryptRecord([0x7F], out _));
        Assert.False(Rar5HeaderReader.TryParseCryptBody([], hasIv: false, out _));
        Assert.False(Rar5HeaderReader.TryParseCryptBody([0x00, 0x00, 0xFF], hasIv: false, out _));
    }

    private static void AssertProofLayoutIsSane(SevenZipProofLayout? proof, long archiveLength)
    {
        if (proof is null)
        {
            return;
        }

        Assert.NotNull(proof.Header);
        Assert.InRange(proof.Header.Length, 1, ProofLimits.HeaderMaxBytes);
        Assert.True(proof.SampleSize >= 0, $"SampleSize 越界：{proof.SampleSize}");
        if (proof.SampleOffset == -1)
        {
            Assert.Equal(0, proof.SampleSize);
        }
        else
        {
            Assert.True(proof.SampleOffset >= 0, $"SampleOffset 越界：{proof.SampleOffset}");
            Assert.True(proof.SampleOffset <= archiveLength, $"SampleOffset 越界：{proof.SampleOffset} > {archiveLength}");
            Assert.True(
                (ulong)proof.SampleSize <= (ulong)(archiveLength - proof.SampleOffset),
                $"Sample 范围越界：{proof.SampleOffset} + {proof.SampleSize} > {archiveLength}");
        }
    }

    private static void AssertHashLayoutIsSane(SevenZipHashLayout? hash, long archiveLength)
    {
        if (hash is null)
        {
            return;
        }

        Assert.NotNull(hash.Folders);
        Assert.True(hash.Folders.Count <= 64, $"folder 数越界：{hash.Folders.Count}");
        foreach (SevenZipHashFolder folder in hash.Folders)
        {
            Assert.NotNull(folder.Coders);
            Assert.NotNull(folder.CoderUnpackSizes);
            Assert.InRange(folder.Coders.Length, 1, 4);
            Assert.Equal(folder.Coders.Length, folder.CoderUnpackSizes.Length);
            Assert.True(folder.PackedOffset >= 0, $"PackedOffset 越界：{folder.PackedOffset}");
            Assert.True(folder.PackedSize >= 0, $"PackedSize 越界：{folder.PackedSize}");
            Assert.True(folder.PackedOffset <= archiveLength, $"PackedOffset 越界：{folder.PackedOffset} > {archiveLength}");
            Assert.True(
                (ulong)folder.PackedSize <= (ulong)(archiveLength - folder.PackedOffset),
                $"folder 打包范围越界：{folder.PackedOffset} + {folder.PackedSize} > {archiveLength}");
        }
    }

    private static void AssertStoreLayoutIsSane(SevenZipStoreLayout store, long archiveLength)
    {
        Assert.NotNull(store);
        Assert.True(store.PackedOffset >= 0, $"PackedOffset 越界：{store.PackedOffset}");
        Assert.True(store.PackedSize >= 0, $"PackedSize 越界：{store.PackedSize}");
        Assert.True(store.PackedOffset <= archiveLength, $"PackedOffset 越界：{store.PackedOffset} > {archiveLength}");
        Assert.True(
            (ulong)store.PackedSize <= (ulong)(archiveLength - store.PackedOffset),
            $"store 范围越界：{store.PackedOffset} + {store.PackedSize} > {archiveLength}");
    }

    private static void AssertZipEntriesAreSane(List<ZipEntry> entries, int maxEntries, long archiveLength)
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
            Assert.True(
                entry.HeaderOffset <= archiveLength && entry.HeaderLength <= archiveLength - entry.HeaderOffset,
                $"本地头范围越界：{entry.HeaderOffset} + {entry.HeaderLength} > {archiveLength}");
            Assert.True(
                entry.DataOffset == entry.HeaderOffset + entry.HeaderLength,
                $"DataOffset={entry.DataOffset} 与 HeaderOffset+HeaderLength={entry.HeaderOffset + entry.HeaderLength} 不一致");
            Assert.True(
                entry.DataOffset <= archiveLength && entry.PackedSize <= archiveLength - entry.DataOffset,
                $"条目数据范围越界：{entry.DataOffset} + {entry.PackedSize} > {archiveLength}");
        }
    }

    private static void AssertRar4LayoutIsSane(Rar4ArchiveLayout layout, long archiveLength)
    {
        Assert.NotNull(layout.Files);
        Assert.NotNull(layout.HeaderSalt);
        Assert.True(layout.HeaderCipherAvailable >= 0, $"HeaderCipherAvailable 越界：{layout.HeaderCipherAvailable}");
        Assert.True(layout.HeaderCipherOffset >= -1, $"HeaderCipherOffset 越界：{layout.HeaderCipherOffset}");
        if (layout.IsHeaderEncrypted)
        {
            Assert.Equal(8, layout.HeaderSalt.Length);
            Assert.True(layout.HeaderCipherOffset >= 0);
            Assert.True(layout.HeaderCipherOffset <= archiveLength);
            Assert.True(
                layout.HeaderCipherAvailable <= archiveLength - layout.HeaderCipherOffset,
                $"头密文范围越界：{layout.HeaderCipherOffset} + {layout.HeaderCipherAvailable} > {archiveLength}");
        }
        else
        {
            Assert.Empty(layout.HeaderSalt);
            Assert.Equal(-1, layout.HeaderCipherOffset);
            Assert.Equal(0, layout.HeaderCipherAvailable);
        }

        Assert.True(layout.Files.Count <= 4096);
        foreach (Rar4FileEntry file in layout.Files)
        {
            Assert.NotNull(file.Name);
            Assert.NotNull(file.Salt);
            Assert.True(file.Salt.Length is 0 or 8, $"RAR4 salt 长度异常：{file.Salt.Length}");
            Assert.True(file.DataOffset >= 0, $"DataOffset 越界：{file.DataOffset}");
            Assert.True(file.DataOffset <= archiveLength, $"DataOffset 越界：{file.DataOffset} > {archiveLength}");
        }
    }

    private static void AssertRar5HeaderIsSane(Rar5Header header, long archiveLength, long headerStart)
    {
        Assert.NotNull(header.Raw);
        Assert.NotNull(header.Body);
        Assert.NotNull(header.Extra);
        Assert.True(header.TotalSize > 0, $"TotalSize 异常：{header.TotalSize}");
        Assert.True(header.TotalSize <= 0x10000 + 16, $"TotalSize 超过上限：{header.TotalSize}");
        Assert.Equal(header.Raw.Length, header.TotalSize);
        Assert.True(header.Body.Length <= header.Raw.Length);
        Assert.True(header.Extra.Length <= header.Body.Length);
        Assert.True(headerStart >= 0 && headerStart <= archiveLength);
        Assert.True(
            header.TotalSize <= archiveLength - headerStart,
            $"RAR5 头范围越界：{headerStart} + {header.TotalSize} > {archiveLength}");
        Assert.True(header.DataSize >= 0, $"DataSize 越界：{header.DataSize}");
        long dataStart = headerStart + header.TotalSize;
        Assert.True(
            header.DataSize <= archiveLength - dataStart,
            $"RAR5 数据范围越界：{dataStart} + {header.DataSize} > {archiveLength}");
    }

    private static void AssertRar5CryptParametersAreSane(Rar5CryptParameters parameters)
    {
        Assert.InRange(parameters.KdfCount, 0, 24);
        if (parameters.Salt is null)
        {
            Assert.True(parameters.Iv is null);
            Assert.True(parameters.PswCheck is null || parameters.PswCheck.Length == 0);
            return;
        }

        Assert.Equal(16, parameters.Salt.Length);
        Assert.NotNull(parameters.Iv);
        Assert.Equal(16, parameters.Iv.Length);
        Assert.True(parameters.PswCheck is null || parameters.PswCheck.Length is 0 or 8);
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