namespace ArchivePasswordTestTool
{
    internal static partial class SevenZipHeaderReader
    {
        /// <summary>StreamsInfo 里与快速判错相关的部分（只保留第一个 folder 的细节）</summary>
        private struct StreamsInfo
        {
            public ulong PackPos;
            public List<ulong> PackSizes;
            public int FolderCount;
            public CoderInfo[] FirstFolderCoders;
            public ulong[] FirstFolderUnpackSizes;
            public bool FirstFolderIsAesThenCopy;

            /// <summary>第一个 folder 的链首是 AES（打包流先喂 AES）：能解密就知道密码对不对</summary>
            public bool FirstFolderIsAesFirst;

            public bool FirstFolderCrcDefined;
            public List<int> NumUnpackStreams;

            /// <summary>全部 folder 的 coder 链（在线共享要挑第一个加密 folder，可能在中间）</summary>
            public List<CoderInfo[]> AllFolderCoders;

            /// <summary>全部 folder 的 <c>CodersUnPackSize</c></summary>
            public List<ulong[]> AllFolderUnpackSizes;

            /// <summary>每个 folder 的链首是否为 AES</summary>
            public List<bool> AllFolderAesFirst;

            /// <summary>每个 folder 的 folder 级 CRC32；未定义时为 null（与 <see cref="AllFolderCoders"/> 同序）</summary>
            public List<uint?> AllFolderCrc;

            /// <summary>每个 folder 占用的打包流条数（一个 folder 可以吃掉多条打包流，导出时必须按累加计算偏移）</summary>
            public List<int> AllFolderPackStreamCount;

            /// <summary>每个 folder 第一个子流的解压后长度；子流数未知时与 folder 解压尺寸相同</summary>
            public List<ulong> AllFolderFirstSubstreamSize;

            /// <summary>每个 folder 第一个子流的 CRC32；未定义时为 null</summary>
            public List<uint?> AllFolderFirstSubstreamCrc;
        }

        /// <summary>一个 coder 的方法 ID 与属性（导出器需要按同一顺序解读 coder 链）</summary>
        internal readonly struct CoderInfo(byte[] method, byte[]? properties)
        {
            public byte[] Method { get; } = method;

            public byte[]? Properties { get; } = properties;
        }

        private static bool TryReadStreamsInfo(ref SpanReader reader, out StreamsInfo info)
        {
            info = new StreamsInfo
            {
                PackSizes = [],
                FirstFolderCoders = [],
                FirstFolderUnpackSizes = [],
                NumUnpackStreams = [],
                AllFolderCoders = [],
                AllFolderUnpackSizes = [],
                AllFolderAesFirst = [],
                AllFolderCrc = [],
                AllFolderPackStreamCount = [],
                AllFolderFirstSubstreamSize = [],
                AllFolderFirstSubstreamCrc = [],
            };

            while (reader.TryReadByte(out byte section))
            {
                switch (section)
                {
                    case KEnd:
                        // 可能整个 kSubStreamsInfo 段都不存在（单 folder 单子流时），
                        // 所以既要在这里兜底，也要在 kSubStreamsInfo 结束时兜底
                        FinalizeFirstSubstreamSizes(info);
                        return true;

                    case KPackInfo:
                        if (!TryReadPackInfo(ref reader, ref info))
                        {
                            return false;
                        }

                        break;

                    case KUnPackInfo:
                        if (!TryReadUnPackInfo(ref reader, ref info))
                        {
                            return false;
                        }

                        break;

                    case KSubStreamsInfo:
                        if (!TryReadSubStreamsInfo(ref reader, ref info))
                        {
                            return false;
                        }

                        break;

                    default:
                        return false;
                }
            }

            return false;
        }

        private static bool TryReadPackInfo(ref SpanReader reader, ref StreamsInfo info)
        {
            if (!reader.TryReadNumber(out ulong packPos) || !reader.TryReadNumber(out ulong count) || count > MaxFolders)
            {
                return false;
            }

            info.PackPos = packPos;
            for (ulong i = 0; i < count; i++)
            {
                info.PackSizes.Add(0);
            }

            while (reader.TryReadByte(out byte section))
            {
                switch (section)
                {
                    case KEnd:
                        return true;

                    case KSize:
                        for (int i = 0; i < info.PackSizes.Count; i++)
                        {
                            if (!reader.TryReadNumber(out ulong size))
                            {
                                return false;
                            }

                            info.PackSizes[i] = size;
                        }

                        break;

                    case KCRC:
                        if (!TrySkipDigests(ref reader, info.PackSizes.Count, out _))
                        {
                            return false;
                        }

                        break;

                    default:
                        return false;
                }
            }

            return false;
        }

        private static bool TryReadUnPackInfo(ref SpanReader reader, ref StreamsInfo info)
        {
            var folderCoders = new List<CoderInfo[]>();
            var folderChains = new List<bool>();
            var folderAesFirst = new List<bool>();
            var folderUnpackSizes = new List<ulong[]>();

            while (reader.TryReadByte(out byte section))
            {
                switch (section)
                {
                    case KEnd:
                        info.FolderCount = folderCoders.Count;
                        info.FirstFolderCoders = folderCoders.Count > 0 ? folderCoders[0] : [];
                        info.FirstFolderIsAesThenCopy = folderChains.Count > 0 && folderChains[0];
                        info.FirstFolderIsAesFirst = folderAesFirst.Count > 0 && folderAesFirst[0];
                        info.FirstFolderUnpackSizes = folderUnpackSizes.Count > 0 ? folderUnpackSizes[0] : [];
                        return true;

                    case KFolder:
                        {
                            if (!reader.TryReadNumber(out ulong folderCount) || folderCount > MaxFolders)
                            {
                                return false;
                            }

                            if (!reader.TryReadByte(out byte external) || external != 0)
                            {
                                // external == 1：folder 数据存在别处，不支持
                                return false;
                            }

                            for (ulong i = 0; i < folderCount; i++)
                            {
                                if (!TryReadFolder(ref reader, out CoderInfo[] folderCoderList, out bool isAesThenCopy, out bool isAesFirst, out int packedStreams))
                                {
                                    return false;
                                }

                                folderCoders.Add(folderCoderList);
                                folderChains.Add(isAesThenCopy);
                                folderAesFirst.Add(isAesFirst);
                                folderUnpackSizes.Add([]);
                                info.AllFolderCoders.Add(folderCoderList);
                                info.AllFolderUnpackSizes.Add([]);
                                info.AllFolderAesFirst.Add(isAesFirst);
                                info.AllFolderPackStreamCount.Add(packedStreams);
                                info.AllFolderCrc.Add(null);
                                info.AllFolderFirstSubstreamSize.Add(0);
                                info.AllFolderFirstSubstreamCrc.Add(null);
                            }

                            break;
                        }

                    case KCodersUnPackSize:
                        {
                            for (int f = 0; f < folderCoders.Count; f++)
                            {
                                int outStreams = folderCoders[f].Length;
                                var sizes = new ulong[outStreams];
                                for (int i = 0; i < outStreams; i++)
                                {
                                    if (!reader.TryReadNumber(out sizes[i]))
                                    {
                                        return false;
                                    }
                                }

                                folderUnpackSizes[f] = sizes;

                                if (f < info.AllFolderUnpackSizes.Count)
                                {
                                    info.AllFolderUnpackSizes[f] = sizes;
                                }
                            }

                            break;
                        }

                    case KCRC:
                        {
                            if (!TryReadDigests(ref reader, folderCoders.Count, out List<uint?> folderCrc))
                            {
                                return false;
                            }

                            if (folderCoders.Count > 0)
                            {
                                info.FirstFolderCrcDefined = folderCrc[0] is not null;
                            }

                            for (int f = 0; f < folderCrc.Count; f++)
                            {
                                if (f < info.AllFolderCrc.Count)
                                {
                                    info.AllFolderCrc[f] = folderCrc[f];
                                }
                            }

                            break;
                        }

                    default:
                        return false;
                }
            }

            return false;
        }

        /// <summary>
        /// 解析单个 folder 的 coder 列表、绑定对与打包流索引，并判断它是否恰为 [AES, Copy] 的直连链。
        /// 复杂 coder（多入多出）与 alternative methods 一律拒绝。
        /// </summary>
        private static bool TryReadFolder(ref SpanReader reader, out CoderInfo[] coders, out bool isAesThenCopy, out bool isAesFirst, out int packedStreamCount)
        {
            coders = [];
            isAesThenCopy = false;
            isAesFirst = false;
            packedStreamCount = 0;

            if (!reader.TryReadNumber(out ulong numCoders) || numCoders == 0 || numCoders > MaxCoders)
            {
                return false;
            }

            coders = new CoderInfo[numCoders];
            int totalInStreams = 0;
            int totalOutStreams = 0;

            for (int i = 0; i < coders.Length; i++)
            {
                if (!reader.TryReadByte(out byte flags))
                {
                    return false;
                }

                int methodSize = flags & 0x0F;
                if (methodSize == 0 || (flags & 0x10) != 0 || (flags & 0x80) != 0)
                {
                    // methodSize == 0 → 复杂 coder 的位掩码形式；
                    // bit4 → 多入多出；bit7 → alternative methods
                    return false;
                }

                if (!reader.TrySlice(methodSize, out ReadOnlySpan<byte> method))
                {
                    return false;
                }

                byte[]? properties = null;
                if ((flags & 0x20) != 0)
                {
                    if (!reader.TryReadNumber(out ulong propertiesSize) || propertiesSize > 1024)
                    {
                        return false;
                    }

                    if (!reader.TrySlice((int)propertiesSize, out ReadOnlySpan<byte> rawProperties))
                    {
                        return false;
                    }

                    properties = rawProperties.ToArray();
                }

                coders[i] = new CoderInfo(method.ToArray(), properties);
                totalInStreams++;
                totalOutStreams++;
            }

            // 绑定对：把某个 coder 的输出接到另一个 coder 的输入
            int bindPairCount = totalOutStreams - 1;
            int firstBindIn = -1;
            int firstBindOut = -1;
            for (int i = 0; i < bindPairCount; i++)
            {
                if (!reader.TryReadNumber(out ulong inIndex) || !reader.TryReadNumber(out ulong outIndex))
                {
                    return false;
                }

                if (i == 0)
                {
                    firstBindIn = (int)inIndex;
                    firstBindOut = (int)outIndex;
                }
            }

            // 打包流数为 1 时索引由约束推导，不占字节；多个时显式列出（每项一个 vint，不是每项一个字节）
            int folderPackedStreamCount = totalInStreams - bindPairCount;
            if (folderPackedStreamCount <= 0)
            {
                return false;
            }

            if (folderPackedStreamCount > 1)
            {
                for (int i = 0; i < folderPackedStreamCount; i++)
                {
                    if (!reader.TryReadNumber(out _))
                    {
                        return false;
                    }
                }
            }

            packedStreamCount = folderPackedStreamCount;

            // 只认「两个简单 coder，且第 2 个的输入来自第 1 个的输出」：
            // 这样唯一的未绑定输入是 coder[0]，即打包流先喂 AES、AES 的输出再喂 Copy
            bool aesIsFirst = firstBindIn == 1 && firstBindOut == 0;

            isAesThenCopy = coders.Length == 2
                && aesIsFirst
                && coders[0].Method.AsSpan().SequenceEqual(AesMethodId)
                && coders[1].Method.Length == 1
                && coders[1].Method[0] == CopyMethodId
                && coders[0].Properties is not null;

            // 链首是 AES 即可（后面接 Copy / LZMA2 / BZip2 都行）：在线共享只需要能派生密钥
            isAesFirst = coders.Length == 2
                && aesIsFirst
                && coders[0].Method.AsSpan().SequenceEqual(AesMethodId)
                && coders[0].Properties is not null;

            return true;
        }

        private static bool TryReadSubStreamsInfo(ref SpanReader reader, ref StreamsInfo info)
        {
            while (reader.TryReadByte(out byte section))
            {
                switch (section)
                {
                    case KEnd:
                        FinalizeFirstSubstreamSizes(info);
                        return true;

                    case KNumUnPackStream:
                        {
                            for (int i = 0; i < info.FolderCount; i++)
                            {
                                if (!reader.TryReadNumber(out ulong value) || value > int.MaxValue)
                                {
                                    return false;
                                }

                                info.NumUnpackStreams.Add((int)value);
                            }

                            break;
                        }

                    case KSize:
                        {
                            // 只有子流数 > 1 的 folder 才有条目，且每个只写 n-1 个（最后一个由 folder 大小推出）。
                            // 每个尺寸是一个 vint：不能按条目数跳字节（9F 40 这种两字节编码会立刻错位）
                            for (int i = 0; i < info.FolderCount; i++)
                            {
                                int streams = StreamsInFolder(info, i);
                                ulong folderTotal = 0;
                                if (i < info.AllFolderUnpackSizes.Count && info.AllFolderUnpackSizes[i].Length > 0)
                                {
                                    folderTotal = info.AllFolderUnpackSizes[i][^1];
                                }

                                // 子流数为 1 时，唯一子流就是整个 folder
                                ulong first = folderTotal;
                                if (streams > 1)
                                {
                                    if (!reader.TryReadNumber(out first))
                                    {
                                        return false;
                                    }

                                    for (int k = 1; k < streams - 1; k++)
                                    {
                                        if (!reader.TryReadNumber(out _))
                                        {
                                            return false;
                                        }
                                    }
                                }

                                if (i < info.AllFolderFirstSubstreamSize.Count)
                                {
                                    info.AllFolderFirstSubstreamSize[i] = first;
                                }
                            }

                            break;
                        }

                    case KCRC:
                        {
                            // 摘要数：子流数为 1 且 folder 级 CRC 已定义的 folder 不重复存
                            var slots = new List<(int Folder, int Index)>();
                            for (int i = 0; i < info.FolderCount; i++)
                            {
                                int streams = StreamsInFolder(info, i);
                                bool folderCrcDefined = i < info.AllFolderCrc.Count && info.AllFolderCrc[i] is not null;
                                if (streams == 1 && folderCrcDefined)
                                {
                                    continue;
                                }

                                for (int s = 0; s < streams; s++)
                                {
                                    slots.Add((i, s));
                                }
                            }

                            if (!TryReadDigests(ref reader, slots.Count, out List<uint?> crcs))
                            {
                                return false;
                            }

                            for (int k = 0; k < slots.Count; k++)
                            {
                                if (slots[k].Index != 0)
                                {
                                    continue;
                                }

                                if (slots[k].Folder < info.AllFolderFirstSubstreamCrc.Count)
                                {
                                    info.AllFolderFirstSubstreamCrc[slots[k].Folder] = crcs[k];
                                }
                            }

                            break;
                        }

                    default:
                        return false;
                }
            }

            return false;
        }

        private static int StreamsInFolder(StreamsInfo info, int folderIndex) =>
            folderIndex < info.NumUnpackStreams.Count ? info.NumUnpackStreams[folderIndex] : 1;

        /// <summary>
        /// 补齐第一个子流的长度。
        /// <para>
        /// <c>kSize</c> 段<b>只在子流数 &gt; 1 时出现</b>：子流数为 1 时「第一个子流」就是整个 folder，
        /// 尺寸由 <c>CodersUnPackSize</c> 给出，不会写进字节流。所以读不到 <c>kSize</c> 不代表没有尺寸，
        /// 而是要用 folder 的解压尺寸兜底——忘了这一步，单文件夹归档的 CRC 覆盖长度会恒为 0，
        /// 导出器就会把「完全正常」的归档判成缺校验值。
        /// </para>
        /// </summary>
        private static void FinalizeFirstSubstreamSizes(StreamsInfo info)
        {
            for (int i = 0; i < info.AllFolderFirstSubstreamSize.Count; i++)
            {
                if (info.AllFolderFirstSubstreamSize[i] != 0)
                {
                    continue;
                }

                if (i < info.AllFolderUnpackSizes.Count && info.AllFolderUnpackSizes[i].Length > 0)
                {
                    info.AllFolderFirstSubstreamSize[i] = info.AllFolderUnpackSizes[i][^1];
                }
            }
        }

    }
}
