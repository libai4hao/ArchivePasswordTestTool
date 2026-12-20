using System.Buffers.Binary;

namespace ArchivePasswordTestTool
{
    internal static partial class SevenZipHeaderReader
    {
        /// <summary>
        /// 读出 hashcat 导出所需的 folder 级信息（含编码头形态）。
        /// <para>
        /// 与 <see cref="TryReadProofMaterial(Stream, long)"/> 的区别：这里要的是「能不能还原出一个可验证的 folder」，
        /// 所以必须区分编码头（<c>-mhe</c>）与明文头两种情况，并保留每个 folder 的打包流位置、CRC 与首个子流长度。
        /// 返回 <see langword="null"/> 表示结构读不通；返回非空但没有任何可用 folder 表示「结构正常但没有可验证的加密流」。
        /// </para>
        /// </summary>
        public static SevenZipHashLayout? TryReadHashLayout(string archivePath, long signatureOffset)
        {
            try
            {
                using var stream = new FileStream(
                    archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096);

                return TryReadHashLayout(stream, signatureOffset);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>同 <see cref="TryReadHashLayout(string, long)"/>，但复用调用方已打开的流（分卷时传 <see cref="LogicalFileStream"/>）</summary>
        public static SevenZipHashLayout? TryReadHashLayout(Stream stream, long signatureOffset)
        {
            if (signatureOffset < 0 || stream.Length < signatureOffset + SignatureSize)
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

            if (nextHeaderSize == 0 || nextHeaderSize > MaxHeaderSize)
            {
                return null;
            }

            long nextHeaderPosition = signatureOffset + SignatureSize + (long)nextHeaderOffset;
            if (nextHeaderPosition < 0 || nextHeaderPosition + (long)nextHeaderSize > stream.Length)
            {
                return null;
            }

            byte[] nextHeader = new byte[(int)nextHeaderSize];
            stream.Position = nextHeaderPosition;
            if (!TryReadExactly(stream, nextHeader))
            {
                return null;
            }

            StreamsInfo? streams = null;
            bool encodedHeader = nextHeader[0] == KEncodedHeader;

            if (encodedHeader)
            {
                // `-mhe`：真正的数据 folder 在加过密的头里，读不到；但这一个 folder（加密头本身）
                // 的 CRC 与 KDF 参数都在明文里，所以它自己就是一个可验证单元
                var encodedReader = new SpanReader(nextHeader, 1);
                if (!TryReadStreamsInfo(ref encodedReader, out StreamsInfo encodedStreams))
                {
                    return null;
                }

                streams = encodedStreams;
            }
            else if (nextHeader[0] == KHeader)
            {
                var reader = new SpanReader(nextHeader, 1);

                while (reader.TryReadByte(out byte section))
                {
                    if (section == KEnd)
                    {
                        break;
                    }

                    switch (section)
                    {
                        case KMainStreamsInfo:
                            if (!TryReadStreamsInfo(ref reader, out StreamsInfo mainStreams))
                            {
                                return null;
                            }

                            streams = mainStreams;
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
            }
            else
            {
                return null;
            }

            if (streams is null || streams.Value.PackSizes.Count == 0)
            {
                return null;
            }

            StreamsInfo info = streams.Value;
            var folders = new List<SevenZipHashFolder>(info.AllFolderCoders.Count);

            long packOffset = signatureOffset + SignatureSize + (long)info.PackPos;
            int packSizeIndex = 0;

            for (int i = 0; i < info.AllFolderCoders.Count; i++)
            {
                int packStreams = i < info.AllFolderPackStreamCount.Count ? info.AllFolderPackStreamCount[i] : 1;
                if (packStreams <= 0 || packSizeIndex + packStreams > info.PackSizes.Count)
                {
                    return null;
                }

                long packedSize = 0;
                for (int k = 0; k < packStreams; k++)
                {
                    packedSize += (long)info.PackSizes[packSizeIndex + k];
                }

                uint? crc = i < info.AllFolderFirstSubstreamCrc.Count ? info.AllFolderFirstSubstreamCrc[i] : null;
                if (crc is null && i < info.AllFolderCrc.Count)
                {
                    crc = info.AllFolderCrc[i];
                }

                ulong crcDataLength = i < info.AllFolderFirstSubstreamSize.Count
                    ? info.AllFolderFirstSubstreamSize[i]
                    : 0;

                folders.Add(new SevenZipHashFolder
                {
                    Coders = info.AllFolderCoders[i],
                    CoderUnpackSizes = info.AllFolderUnpackSizes[i],
                    PackedOffset = packOffset,
                    PackedSize = packedSize,
                    Crc32 = crc,
                    CrcDataLength = crcDataLength,
                });

                packOffset += packedSize;
                packSizeIndex += packStreams;
            }

            return new SevenZipHashLayout { Folders = folders };
        }
    }

    /// <summary>单个 folder 的导出信息</summary>
    internal sealed class SevenZipHashFolder
    {
        /// <summary>coder 链（顺序即数据流经过的顺序）</summary>
        public required SevenZipHeaderReader.CoderInfo[] Coders { get; init; }

        /// <summary>每个 coder 输出的解压后长度（与本 folder 的 coder 链同序）</summary>
        public required ulong[] CoderUnpackSizes { get; init; }

        /// <summary>打包流在文件中的绝对偏移</summary>
        public required long PackedOffset { get; init; }

        /// <summary>本 folder 占用的打包流总长度</summary>
        public required long PackedSize { get; init; }

        /// <summary>可用于校验的 CRC32；未定义时为 <see langword="null"/></summary>
        public required uint? Crc32 { get; init; }

        /// <summary>这个 CRC 覆盖的解压后字节数（首个子流长度）</summary>
        public required ulong CrcDataLength { get; init; }
    }

    /// <summary>7z 归档里可导出的 folder 集合</summary>
    internal sealed class SevenZipHashLayout
    {
        /// <summary>全部 folder（顺序与归档中的顺序一致，偏移已换算成文件绝对位置）</summary>
        public required List<SevenZipHashFolder> Folders { get; init; }
    }
}