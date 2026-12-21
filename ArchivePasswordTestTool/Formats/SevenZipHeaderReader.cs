using System.Buffers.Binary;
using System.Text;

// 唯一一个跨到在线共享契约的引用：头部解析的长度上限就是协议规定的上限（§4）。
// 再定一份同样的上限会变成两个真相源，一旦协议调整就会出现「解析器还在放行超过契约的头」。
using ArchivePasswordTestTool.Proof;

namespace ArchivePasswordTestTool
{
    /// <summary>7z 的在线共享材料：完整的 <c>header</c> 字节，以及 <c>sample</c> 在文件中的区间</summary>
    internal sealed class SevenZipProofLayout
    {
        /// <summary>32 字节起始头 ‖ 明文头（或编码头 ‖ 它的打包流）</summary>
        public required byte[] Header { get; init; }

        /// <summary><c>sample</c> 起点；-1 表示不使用 <c>sample</c>（编码头形态）</summary>
        public required long SampleOffset { get; init; }

        /// <summary><c>sample</c> 源流长度</summary>
        public required long SampleSize { get; init; }

        /// <summary>是否需要取 <c>sample</c></summary>
        public bool HasSample => SampleOffset >= 0;
    }

    /// <summary>
    /// 7z 归档头里「存储模式快速判错」需要的字段。
    /// 只保留单文件夹 / 单打包流的情形，其余结构在解析阶段就被拒绝。
    /// 固实归档里可以有多个文件：<see cref="EntryName"/> 是首个条目，
    /// 它的数据就是打包流开头（首条目为空流/目录时整档不可用）。
    /// </summary>
    internal sealed class SevenZipStoreLayout
    {
        /// <summary>AES coder 的 properties（<c>[b0][b1][salt][iv]</c>），交给 <see cref="SevenZipAesKeyDerivation.TryParseProperties"/> 解析</summary>
        public required byte[] AesProperties { get; init; }

        /// <summary>打包流（即密文）的文件绝对偏移</summary>
        public required long PackedOffset { get; init; }

        /// <summary>打包流长度（含 CBC 补齐，因此可能大于原文件大小）</summary>
        public required long PackedSize { get; init; }

        /// <summary>归档内文件名（取扩展名定位格式签名）</summary>
        public required string EntryName { get; init; }

        /// <summary>AES 之后那个 coder 的方法 ID（<c>00</c> = Copy、<c>03 01 01</c> = LZMA1、<c>21</c> = LZMA2……）</summary>
        public required byte[] ContentMethod { get; init; }

        /// <summary>AES 之后那个 coder 的属性（Copy 为 null）；LZMA1 的 5 字节属性就在这里</summary>
        public required byte[]? ContentProperties { get; init; }

        /// <summary>内容 coder 输出的字节数（Copy 时即原文件大小）</summary>
        public required ulong ContentSize { get; init; }

        /// <summary>
        /// 内容编码是否为 Copy（不压缩）。
        /// <para>
        /// 必须显式判断：解析阶段为了支持压缩编码已经把约束放宽成「AES 在最前」,
        /// 不再隐含「后面必是 Copy」。依赖隐含约束会让判据随解析逻辑一起漂移。
        /// </para>
        /// </summary>
        public bool IsCopyContent => ContentMethod is [(byte)SevenZipHeaderReader.CopyMethodId];
    }

    /// <summary>
    /// 只读 7z 归档头中与「存储模式快速判错」有关的部分。
    /// <para>
    /// 为什么不复用已打开的 <c>IInArchive</c>：7-Zip 不对外暴露 AES coder 的盐与 IV，
    /// 而这两者正是自己派生密钥的唯一必需输入，因此必须自己解析头部。
    /// </para>
    /// <para>
    /// 明文头（第一个字节是 <c>kHeader</c>）直接解析；多文件归档默认把头部 LZMA 编码
    /// （<c>kEncodedHeader</c>），这种头没有加密，复用在线共享材料那条路径展开后再解析。
    /// 含 AES 的编码头（<c>-mhe</c>）没有密码解不开，返回 <see langword="null"/> 退回完整测密。
    /// </para>
    /// </summary>
    internal static partial class SevenZipHeaderReader
    {
        /// <summary>7z 签名头长度</summary>
        private const int SignatureSize = 32;

        /// <summary>头部读取上限：正常 7z 头只有几 KB，超过即视为异常（防御畸形文件）</summary>
        private const int MaxHeaderSize = 4 * 1024 * 1024;

        /// <summary>单个 folder 支持的 coder 数上限（目标是 [AES, Copy] 两个）</summary>
        private const int MaxCoders = 4;

        /// <summary>单个归档支持的 folder / 打包流数上限</summary>
        private const int MaxFolders = 64;

        private static readonly byte[] Signature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

        /// <summary>7zAES 的方法 ID（<c>06 F1 07 01</c>）</summary>
        private static readonly byte[] AesMethodId = [0x06, 0xF1, 0x07, 0x01];

        /// <summary>7z 的「不压缩 / 存储」方法 ID（布局类也要用，不能是 private）</summary>
        internal const byte CopyMethodId = 0x00;

        // 段 ID（数字即 7z 格式规范里的取值）
        private const byte KEnd = 0x00;
        private const byte KHeader = 0x01;
        private const byte KArchiveProperties = 0x02;
        private const byte KAdditionalStreamsInfo = 0x03;
        private const byte KMainStreamsInfo = 0x04;
        private const byte KFilesInfo = 0x05;
        private const byte KPackInfo = 0x06;
        private const byte KUnPackInfo = 0x07;
        private const byte KSubStreamsInfo = 0x08;
        private const byte KSize = 0x09;
        private const byte KCRC = 0x0A;
        private const byte KFolder = 0x0B;
        private const byte KCodersUnPackSize = 0x0C;
        private const byte KNumUnPackStream = 0x0D;
        private const byte KEmptyStream = 0x0E;
        private const byte KName = 0x11;

        /// <summary>编码头：真正的内容在另一条打包流里（可能被 LZMA 压缩或 AES 加密）</summary>
        private const byte KEncodedHeader = 0x17;

        /// <summary>
        /// 读出快速判错所需的布局；结构不受支持或读取失败时返回 <see langword="null"/>。
        /// </summary>
        /// <param name="archivePath">归档路径</param>
        /// <param name="signatureOffset">7z 签名在文件中的偏移（SFX 时非 0）</param>
        public static SevenZipStoreLayout? TryRead(string archivePath, long signatureOffset)
        {
            try
            {
                using var stream = new FileStream(
                    archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);

                return TryRead(stream, signatureOffset);
            }
            catch (Exception)
            {
                // 读文件失败/越界：只是放弃优化，不影响正常测密
                return null;
            }
        }

        private static SevenZipStoreLayout? TryRead(FileStream stream, long signatureOffset)
        {
            if (!TryValidateSignatureOffset(stream, signatureOffset))
            {
                return null;
            }

            byte[] signature = new byte[SignatureSize];
            stream.Position = signatureOffset;
            if (!TryReadExactly(stream, signature))
            {
                return null;
            }

            if (!signature.AsSpan(0, Signature.Length).SequenceEqual(Signature))
            {
                return null;
            }

            ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(signature.AsSpan(12));
            ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(signature.AsSpan(20));

            if (nextHeaderSize == 0 || nextHeaderSize > MaxHeaderSize)
            {
                return null;
            }

            // NextHeaderOffset 相对「签名头之后」，即文件偏移 signatureOffset + 32
            if (!TryGetHeaderRange(stream, signatureOffset, nextHeaderOffset, nextHeaderSize, out long headerStart, out int headerLength))
            {
                return null;
            }

            byte[] header = new byte[headerLength];
            stream.Position = headerStart;
            if (!TryReadExactly(stream, header))
            {
                return null;
            }

            // 多文件归档的头部默认被 LZMA 编码（kEncodedHeader）。这种头没有加密，
            // 复用在线共享那套「展开编码头」的路径拿到明文头再解析；`-mhe` 的密文头
            // 在拿到密码之前解不开，那里会返回 null，退回完整测密
            if (header.Length > 0 && header[0] == KEncodedHeader)
            {
                SevenZipProofLayout? material = TryReadProofMaterial(stream, signatureOffset);
                if (material is null || material.Header.Length <= SignatureSize)
                {
                    return null;
                }

                byte[] plainHeader = material.Header[SignatureSize..];
                if (plainHeader.Length == 0 || plainHeader[0] != KHeader)
                {
                    return null;
                }

                return Parse(plainHeader, signatureOffset);
            }

            return Parse(header, signatureOffset);
        }

        /// <summary>
        /// 读出在线共享所需的 7z 材料（<c>docs/ONLINE-SHARE-PROOF.md</c> §3.2）。
        /// <para>
        /// 三种形态分开处理，因为「密码到底在哪里被用到」不同：
        /// <b>明文头</b>（单文件，或多文件配 <c>-mhc=off</c>）：AES 在数据 folder 里，
        /// 材料是「起始头 ‖ 明文头」加数据流的一部分；
        /// <b>只有 LZMA1 的编码头</b>（多文件默认形态）：头被压缩但未加密，先展开再按明文头走；
        /// <b>含 AES 的编码头</b>（<c>-mhe</c>）：头是密文且只能在有密码后解开，
        /// 所以材料就是「起始头 ‖ 编码头 ‖ 它的打包流」。
        /// </para>
        /// <para>
        /// 多 folder（非固实）时取<b>第一个链首是 AES 的 folder</b>：7z 一个归档只有一个密码，
        /// 所以任一加密 folder 都能验证它；取第一个能保证同一归档总是得到同一串材料。
        /// </para>
        /// </summary>
        public static SevenZipProofLayout? TryReadProofMaterial(Stream stream, long signatureOffset)
        {
            if (!TryValidateSignatureOffset(stream, signatureOffset))
            {
                return null;
            }

            byte[] signature = new byte[SignatureSize];
            stream.Position = signatureOffset;
            if (!TryReadExactly(stream, signature) || !signature.AsSpan(0, Signature.Length).SequenceEqual(Signature))
            {
                return null;
            }

            ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(signature.AsSpan(12));
            ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(signature.AsSpan(20));

            // 上限先扣掉 32 字节起始头：超了就不提交，而不是截断（截断会让两侧算出不同 id）
            if (nextHeaderSize == 0 || nextHeaderSize > (ulong)(ProofLimits.HeaderMaxBytes - SignatureSize))
            {
                return null;
            }

            if (!TryGetHeaderRange(stream, signatureOffset, nextHeaderOffset, nextHeaderSize, out long nextHeaderPosition, out int nextHeaderLength))
            {
                return null;
            }

            byte[] nextHeader = new byte[nextHeaderLength];
            stream.Position = nextHeaderPosition;
            if (!TryReadExactly(stream, nextHeader))
            {
                return null;
            }

            byte[] headerBase = new byte[SignatureSize + nextHeader.Length];
            signature.CopyTo(headerBase, 0);
            nextHeader.CopyTo(headerBase, SignatureSize);

            return nextHeader[0] == KEncodedHeader
                ? ParseEncodedProofHeader(stream, signatureOffset, headerBase, nextHeader)
                : ParsePlainProofHeader(stream, signatureOffset, headerBase);
        }

        /// <summary>明文头：AES 在数据 folder 里，材料 = 起始头 ‖ 明文头；sample 取该 folder 的打包流</summary>
        private static SevenZipProofLayout? ParsePlainProofHeader(Stream stream, long signatureOffset, byte[] headerBase)
        {
            var reader = new SpanReader(headerBase, SignatureSize);

            // 第一个字节是 kHeader 段标记，不是"下一个段"——上面的循环从它之后才开始
            if (!reader.TryReadByte(out byte firstSection) || firstSection != KHeader)
            {
                return null;
            }

            StreamsInfo streams = new()
            {
                PackSizes = [],
                FirstFolderCoders = [],
                FirstFolderUnpackSizes = [],
                NumUnpackStreams = [],
                AllFolderCoders = [],
                AllFolderUnpackSizes = [],
                AllFolderAesFirst = [],
            };
            bool foundMainStreams = false;

            while (reader.TryReadByte(out byte section))
            {
                if (section == KEnd)
                {
                    break;
                }

                switch (section)
                {
                    case KMainStreamsInfo:
                        if (!TryReadStreamsInfo(ref reader, out streams))
                        {
                            return null;
                        }

                        foundMainStreams = true;
                        break;

                    case KAdditionalStreamsInfo:
                        if (!TryReadStreamsInfo(ref reader, out _))
                        {
                            return null;
                        }

                        break;

                    case KArchiveProperties:
                        if (!TrySkipProperties(ref reader))
                        {
                            return null;
                        }

                        break;

                    case KFilesInfo:
                        if (!TryReadFilesInfo(ref reader, out _, out _, out _))
                        {
                            return null;
                        }

                        break;

                    default:
                        return null;
                }
            }

            if (!foundMainStreams || streams.PackSizes.Count == 0)
            {
                return null;
            }

            if (!TryLocateEncryptedFolder(streams, out int folderIndex, out long packedOffset, out ulong packSize))
            {
                return null;
            }

            _ = folderIndex;

            if (packSize == 0 || !IsRangeWithin(packedOffset, packSize, stream.Length))
            {
                return null;
            }

            return new SevenZipProofLayout
            {
                Header = headerBase,
                SampleOffset = packedOffset,
                SampleSize = (long)packSize,
            };
        }

        /// <summary>
        /// 在 folder 列表里找第一个链首是 AES 的 folder，并算出它的打包流在文件里的位置。
        /// <para>
        /// 打包流按 folder 顺序连续存放：第 i 个 folder 的流起点 = <c>PackPos</c> + 前 i 个长度之和。
        /// 只接受「每个 folder 一个打包流」的简单链，复杂 coder 的绑定关系在解析阶段已被拒。
        /// </para>
        /// </summary>
        private static bool TryLocateEncryptedFolder(
            StreamsInfo streams,
            out int folderIndex,
            out long packedOffset,
            out ulong packSize)
        {
            folderIndex = -1;
            packedOffset = 0;
            packSize = 0;

            if (streams.AllFolderAesFirst.Count == 0 || streams.AllFolderAesFirst.Count != streams.PackSizes.Count)
            {
                return false;
            }

            ulong offset = streams.PackPos;
            for (int i = 0; i < streams.PackSizes.Count; i++)
            {
                if (streams.AllFolderAesFirst[i])
                {
                    if (offset > (ulong)long.MaxValue)
                    {
                        return false;
                    }

                    folderIndex = i;
                    packedOffset = (long)offset;
                    packSize = streams.PackSizes[i];
                    return true;
                }

                if (streams.PackSizes[i] > ulong.MaxValue - offset)
                {
                    return false;
                }

                offset += streams.PackSizes[i];
            }

            return false;
        }

        /// <summary>LZMA1 的方法 ID（<c>03 01 01</c>）：7z 用它压缩归档头</summary>
        private static readonly byte[] LzmaMethodId = [0x03, 0x01, 0x01];

        /// <summary>
        /// 编码头：三种链分别处理，见 <see cref="TryReadProofMaterial"/> 的说明。
        /// </summary>
        private static SevenZipProofLayout? ParseEncodedProofHeader(
            Stream stream,
            long signatureOffset,
            byte[] headerBase,
            byte[] nextHeader)
        {
            var reader = new SpanReader(nextHeader, 1);

            if (!TryReadStreamsInfo(ref reader, out StreamsInfo streams)
                || streams.FolderCount != 1
                || streams.PackSizes.Count != 1
                || streams.AllFolderCoders.Count != 1
                || streams.AllFolderUnpackSizes.Count != 1)
            {
                return null;
            }

            CoderInfo[] coders = streams.AllFolderCoders[0];
            if (coders.Length == 0 || coders[0].Properties is null)
            {
                return null;
            }

            ulong packSize = streams.PackSizes[0];

            if (packSize == 0
                || packSize > (ulong)ProofLimits.HeaderMaxBytes
                || headerBase.Length + (long)packSize > ProofLimits.HeaderMaxBytes
                || !TryGetHeaderRange(stream, signatureOffset, streams.PackPos, packSize, out long packedOffset, out int packedLength))
            {
                return null;
            }

            byte[] packed = new byte[packedLength];
            stream.Position = packedOffset;
            if (!TryReadExactly(stream, packed))
            {
                return null;
            }

            // 情况一：链首是 AES（`-mhe`）。头是密文，没有密码解不开，
            // 所以材料就提交密文本身——否则材料会变成密码相关，违反 §2 第 4 条
            if (coders[0].Method.AsSpan().SequenceEqual(AesMethodId))
            {
                byte[] header = new byte[headerBase.Length + packed.Length];
                headerBase.CopyTo(header, 0);
                packed.CopyTo(header, headerBase.Length);

                return new SevenZipProofLayout { Header = header, SampleOffset = -1, SampleSize = 0 };
            }

            // 情况二：只有一个 LZMA1 coder（多文件 7z 的默认形态）。头被压缩但**未加密**，
            // 展开它不需要密码，所以可以拿到 AES 参数再按明文头走
            if (coders.Length != 1 || !coders[0].Method.AsSpan().SequenceEqual(LzmaMethodId))
            {
                return null;
            }

            ulong[] unpackSizes = streams.AllFolderUnpackSizes[0];
            if (unpackSizes.Length != 1 || unpackSizes[0] == 0)
            {
                return null;
            }

            int expectedSize = (int)Math.Min(unpackSizes[0], (ulong)(ProofLimits.HeaderMaxBytes - SignatureSize));
            if (unpackSizes[0] > (ulong)(ProofLimits.HeaderMaxBytes - SignatureSize))
            {
                return null;
            }

            byte[]? decoded = LzmaDecoder.TryDecode(
                coders[0].Properties, packed, expectedSize, ProofLimits.HeaderMaxBytes - SignatureSize);

            if (decoded is null || decoded.Length == 0 || decoded[0] != KHeader)
            {
                return null;
            }

            byte[] plainBase = new byte[SignatureSize + decoded.Length];
            headerBase.AsSpan(0, SignatureSize).CopyTo(plainBase);
            decoded.CopyTo(plainBase, SignatureSize);

            return ParsePlainProofHeader(stream, signatureOffset, plainBase);
        }

        private static SevenZipStoreLayout? Parse(byte[] header, long signatureOffset)
        {
            var reader = new SpanReader(header);

            if (!reader.TryReadByte(out byte section) || section != KHeader)
            {
                // kEncodedHeader（0x17）等：需要解压/解密头部才能继续，不支持
                return null;
            }

            StreamsInfo? mainStreams = null;
            int fileCount = -1;
            List<string> names = [];
            bool[] hasStream = [];

            bool reachedEnd = false;
            while (!reachedEnd && reader.TryReadByte(out section))
            {
                switch (section)
                {
                    case KEnd:
                        reachedEnd = true;
                        break;

                    case KMainStreamsInfo:
                        if (!TryReadStreamsInfo(ref reader, out StreamsInfo info))
                        {
                            return null;
                        }

                        mainStreams = info;
                        break;

                    case KAdditionalStreamsInfo:
                        // 与主数据无关，丢弃即可；仍要解析，否则定位不到后续段
                        if (!TryReadStreamsInfo(ref reader, out _))
                        {
                            return null;
                        }

                        break;

                    case KArchiveProperties:
                        if (!TrySkipProperties(ref reader))
                        {
                            return null;
                        }

                        break;

                    case KFilesInfo:
                        if (!TryReadFilesInfo(ref reader, out fileCount, out names, out hasStream))
                        {
                            return null;
                        }

                        break;

                    default:
                        return null;
                }
            }

            if (!reachedEnd || mainStreams is not { } streams)
            {
                return null;
            }

            // 打包流必须「一个 folder 一条」，这样偏移可以按顺序累加；
            // 复杂的多流绑定关系不猜
            if (streams.FolderCount <= 0
                || streams.FolderCount > MaxFolders
                || streams.PackSizes.Count != streams.FolderCount
                || streams.AllFolderCoders.Count != streams.FolderCount
                || streams.AllFolderUnpackSizes.Count != streams.FolderCount
                || streams.AllFolderPackStreamCount.Count != streams.FolderCount)
            {
                return null;
            }

            for (int folder = 0; folder < streams.FolderCount; folder++)
            {
                if (streams.AllFolderPackStreamCount[folder] != 1)
                {
                    return null;
                }
            }

            if (fileCount != names.Count || hasStream.Length != fileCount)
            {
                return null;
            }

            // 只有「有流」的条目占用子流，顺序与文件索引一致：folder 依次吃掉后续若干个子流。
            // 这样固实（多文件一个 folder）与非固实（一文件一个 folder）都能映射到文件名。
            var streamFileNames = new List<string>(fileCount);
            for (int index = 0; index < fileCount; index++)
            {
                if (hasStream[index])
                {
                    streamFileNames.Add(names[index]);
                }
            }

            const int blockSize = SevenZipAesKeyDerivation.BlockSize;
            long packedOffset = signatureOffset + SignatureSize + (long)streams.PackPos;
            int fileCursor = 0;

            for (int folder = 0; folder < streams.FolderCount; folder++)
            {
                ulong packSize = streams.PackSizes[folder];
                int substreams = folder < streams.NumUnpackStreams.Count ? streams.NumUnpackStreams[folder] : 1;
                CoderInfo[] coders = streams.AllFolderCoders[folder];
                ulong[] unpackSizes = streams.AllFolderUnpackSizes[folder];

                // 这个 folder 覆盖从 fileCursor 起的若干条目；首个子流就是第一个有流的条目
                string? entryName = fileCursor < streamFileNames.Count ? streamFileNames[fileCursor] : null;
                fileCursor += substreams;

                long folderOffset = packedOffset;
                packedOffset += (long)packSize;

                if (substreams < 1 || entryName is null || folderOffset < 0 || packSize == 0)
                {
                    continue;
                }

                // 只处理 [AES, Copy]：Copy（不压缩）的密文没有任何可自校验结构，
                // 才需要「解首块比对格式签名」；压缩编码的密文首块就违反结构，不需要也不该走这里
                if (coders.Length != 2
                    || !coders[0].Method.AsSpan().SequenceEqual(AesMethodId)
                    || coders[0].Properties is not { } aesProperties
                    || coders[1].Method.Length != 1
                    || coders[1].Method[0] != CopyMethodId
                    || unpackSizes.Length != 2)
                {
                    continue;
                }

                // 扩展名推断签名：未知容器类型时无从判断解密结果，换下一个 folder
                ContentSignature? signature = ContentSignature.ForFileName(entryName);
                if (signature is null)
                {
                    continue;
                }

                // AES-CBC 一定补零：打包长度必须正好是明文补齐到 16 的倍数
                ulong contentSize = unpackSizes[1];
                ulong expectedPackedSize = (contentSize + blockSize - 1) / blockSize * blockSize;
                if (packSize != expectedPackedSize || packSize % blockSize != 0)
                {
                    continue;
                }

                return new SevenZipStoreLayout
                {
                    AesProperties = aesProperties,
                    PackedOffset = folderOffset,
                    PackedSize = (long)packSize,
                    EntryName = entryName,
                    ContentMethod = coders[1].Method,
                    ContentProperties = coders[1].Properties,
                    ContentSize = contentSize,
                };
            }

            return null;
        }
    }
}
