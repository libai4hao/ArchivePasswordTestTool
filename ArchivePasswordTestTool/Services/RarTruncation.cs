using System.Buffers.Binary;
using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// RAR 归档完整性检查：沿块头链一路走到底，块（头或数据）跨过文件末尾即判残缺。
    /// <para>
    /// 为什么需要：RAR 被截断时 7-Zip 仍能打开并列出条目，但每次解压都报数据错误，
    /// 程序把「包不完整」当成密码错误，跑完字典后以退出码 0 说「未找到正确的解压密码」。
    /// 实测 <c>Rar5Single.rar</c> 与 <c>Rar5Split.part1.rar</c> 各切掉 100 字节即可复现。
    /// </para>
    /// <para>
    /// 与 7z / ZIP 那两个检查的差别：RAR 头里没有「整个归档应有长度」的字段，
    /// 只能顺序走块链——好在走块只需要「头体长度 + dataSize」，不需要解密、不需要解压。
    /// </para>
    /// <para>
    /// 归档起点由 <see cref="ArchiveFormatDetector"/> 给出（普通包为 0，SFX/前置杂数据为
    /// 扫描到的位置），块链从该偏移起算；多卷仍按各卷拼接后的逻辑流走。
    /// </para>
    /// <para>
    /// 一律「不适用」退回旧行为的情形：不是 RAR、头被加密
    /// （RAR5 遇到 <c>HEAD_CRYPT</c>、RAR4 主头置了加密标志，此时块头本身是密文）、
    /// 未知块类型、块头大小离谱、走块次数超上限（畸形文件）。完整性检查宁可漏报，不能误报。
    /// </para>
    /// </summary>
    internal static class RarTruncation
    {
        internal static readonly byte[] Rar5Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];
        internal static readonly byte[] Rar4Signature = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];

        /// <summary>RAR5 单个头部允许的最大长度（与上游 Rar5HeaderReader 同一口径）</summary>
        private const int MaxRar5HeaderSize = 0x10000;

        /// <summary>走块次数上限：正常归档几十个块，超过这个数只能是畸形文件</summary>
        private const int MaxBlocks = 1_000_000;

        private const byte Rar5HeadMain = 1;
        private const byte Rar5HeadFile = 2;
        private const byte Rar5HeadService = 3;
        private const byte Rar5HeadCrypt = 4;
        private const byte Rar5HeadEnd = 5;

        private const byte Rar4HeadMain = 0x73;
        private const byte Rar4HeadFile = 0x74;
        private const byte Rar4HeadEnd = 0x7B;

        /// <summary>RAR4 主头的「头已加密」标志</summary>
        private const ushort Rar4MainEncryptedHeaders = 0x0080;

        /// <summary>RAR4 的 <c>LHD_LARGE</c>：固定头后多 8 字节，给出 4 GB 以上的高 32 位大小</summary>
        private const ushort Rar4Large = 0x0100;

        /// <summary>RAR4 的 <c>LHD_SPLIT_BEFORE | LHD_SPLIT_AFTER</c>：数据跨卷，块链不再可顺序推</summary>
        private const ushort Rar4Split = 0x0003;

        /// <summary>RAR4 单个头部允许的最大长度（HEAD_SIZE 是 16 位，正常远小于此）</summary>
        private const int MaxRar4HeaderSize = 0x10000;

        /// <summary>RAR4 文件固定头长度：7 字节块头 + 到 <c>ATTR</c> 为止的 25 字节</summary>
        private const int Rar4FileHeaderBase = 32;

        /// <summary>
        /// 检查结果。<see cref="Applies"/> 为 false 表示不适用；
        /// <see cref="Offset"/> 是发现残缺的块起始偏移，供报错点名（没有「应有长度」可给）。
        /// </summary>
        internal readonly record struct Result(bool Applies, bool IsTruncated, long Offset);

        internal static Result Inspect(string firstPath)
        {
            return Inspect(firstPath, out _);
        }

        /// <summary>
        /// 同 <see cref="Inspect"/>，额外给出「为什么是这个结论」的简短诊断（不含路径，可安全打进 CI 日志）。
        /// 生产调用方不需要它；测试断言失败时用它一眼区分「格式探测没认出」还是「块链走丢了」。
        /// </summary>
        internal static Result Inspect(string firstPath, out string diagnosis)
        {
            Result result;
            try
            {
                (result, diagnosis) = TransientRetry.Run(() => InspectOnce(firstPath));
            }
            catch (Exception exception)
            {
                // 重试用尽仍读不到：按不适用退回旧行为
                diagnosis = "unreadable;exception=" + exception.GetType().Name;
                return default;
            }

            return result;
        }

        private static (Result Result, string Reason) InspectOnce(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return (default, "missing");
                }

                IReadOnlyList<string> volumes = VolumeSet.EnumeratePresent(firstPath);
                if (volumes.Count == 0)
                {
                    return (default, "no-volumes");
                }

                var reader = new VolumeReader(volumes);

                // 归档起点由格式探测给出：普通包为 0，SFX/前置杂数据为扫描到的位置
                (Guid format, long startOffset) = ArchiveFormatDetector.DetectArchiveFormatChecked(volumes[0]);
                FormatCapability capability = FormatCapabilities.For(format);

                if (capability.SupportsTruncationCheck && capability.Format == ArchiveFormat.Rar5)
                {
                    if (startOffset + Rar5Signature.Length > reader.Length)
                    {
                        return (default, $"rar5-short-start offset={startOffset} len={reader.Length}");
                    }

                    Result result = WalkRar5(reader, startOffset);
                    return (result, result.Applies ? $"rar5@{startOffset}" : $"rar5-walk-default len={reader.Length}");
                }

                if (capability.SupportsTruncationCheck && capability.Format == ArchiveFormat.Rar4)
                {
                    if (startOffset + Rar4Signature.Length > reader.Length)
                    {
                        return (default, $"rar4-short-start offset={startOffset} len={reader.Length}");
                    }

                    Result result = WalkRar4(reader, startOffset);
                    return (result, result.Applies ? $"rar4@{startOffset}" : $"rar4-walk-default len={reader.Length}");
                }

                return (default, $"format={format} offset={startOffset} len={reader.Length}");
            }
            catch (Exception exception) when (!TransientRetry.IsTransient(exception))
            {
                // 解析类异常按不适用处理；瞬时 IO 交给外层重试
                return (default, "exception=" + exception.GetType().Name);
            }
        }

        /// <summary>
        /// RAR5 块链：<c>CRC(4) + 头体长度 vint + 头体</c>，头体里依次是
        /// <c>type vint / flags vint / [extraSize vint] / [dataSize vint]</c>；
        /// 数据区紧随头之后，长度为 <c>dataSize</c>。
        /// </summary>
        private static Result WalkRar5(VolumeReader reader, long startOffset)
        {
            long position = startOffset + Rar5Signature.Length;
            var probe = new byte[16];

            for (int guard = 0; guard < MaxBlocks; guard++)
            {
                if (position == reader.Length)
                {
                    return new Result(true, false, 0);
                }

                // 分卷：每一卷都有自己的签名，遇到就跳过
                int got = reader.ReadUpTo(position, probe);
                if (got >= Rar5Signature.Length && probe.AsSpan(0, Rar5Signature.Length).SequenceEqual(Rar5Signature))
                {
                    position += Rar5Signature.Length;
                    continue;
                }

                if (got < 5)
                {
                    return new Result(true, true, position);
                }

                int cursor = 4;
                if (!TryReadVint(probe.AsSpan(0, got), ref cursor, out ulong bodySize)
                    || bodySize == 0
                    || bodySize > MaxRar5HeaderSize)
                {
                    return default;
                }

                long bodyStart = position + cursor;
                if (bodyStart + (long)bodySize > reader.Length)
                {
                    return new Result(true, true, position);
                }

                var body = new byte[(int)bodySize];
                if (!reader.TryRead(bodyStart, body))
                {
                    return new Result(true, true, position);
                }

                int bodyCursor = 0;
                if (!TryReadVint(body, ref bodyCursor, out ulong type)
                    || !TryReadVint(body, ref bodyCursor, out ulong flags))
                {
                    return default;
                }

                ulong extraSize = 0;
                if ((flags & 0x0001) != 0 && !TryReadVint(body, ref bodyCursor, out extraSize))
                {
                    return default;
                }

                ulong dataSize = 0;
                if ((flags & 0x0002) != 0 && !TryReadVint(body, ref bodyCursor, out dataSize))
                {
                    return default;
                }

                switch (type)
                {
                    case Rar5HeadCrypt:
                        // 头加密：后面的块头都是密文，走不了
                        return default;

                    case Rar5HeadMain:
                    case Rar5HeadFile:
                    case Rar5HeadService:
                    case Rar5HeadEnd:
                        break;

                    default:
                        return default;
                }

                if (extraSize > bodySize || dataSize > long.MaxValue)
                {
                    return default;
                }

                long next = bodyStart + (long)bodySize + (long)dataSize;
                if (next > reader.Length)
                {
                    return new Result(true, true, position);
                }

                if (next == position)
                {
                    // 零长度块会死循环
                    return default;
                }

                if (type == Rar5HeadEnd)
                {
                    // 多卷 RAR 每一卷都自带结束头：后面还有卷（下一字节是卷签名）就继续走，
                    // 否则才算真正走完
                    if (next == reader.Length || !StartsWithSignature(reader, next, Rar5Signature))
                    {
                        return new Result(true, false, 0);
                    }
                }

                position = next;
            }

            return default;
        }

        /// <summary>
        /// RAR4 块链：<c>CRC(2) + type(1) + flags(2) + headSize(2)</c>，<c>headSize</c> 含 7 字节固定头、
        /// 文件名、盐与服务块的数据区；<b>只有文件块另有 <c>PACK_SIZE</c> 字节的数据区</b>跟在其后。
        /// </summary>
        private static Result WalkRar4(VolumeReader reader, long startOffset)
        {
            long position = startOffset + Rar4Signature.Length;
            var probe = new byte[11];

            for (int guard = 0; guard < MaxBlocks; guard++)
            {
                if (position == reader.Length)
                {
                    return new Result(true, false, 0);
                }

                int got = reader.ReadUpTo(position, probe);
                if (got >= Rar4Signature.Length && probe.AsSpan(0, Rar4Signature.Length).SequenceEqual(Rar4Signature))
                {
                    position += Rar4Signature.Length;
                    continue;
                }

                if (got < 7)
                {
                    return new Result(true, true, position);
                }

                byte type = probe[2];
                ushort flags = (ushort)(probe[3] | (probe[4] << 8));
                int headSize = probe[5] | (probe[6] << 8);

                if (type == Rar4HeadMain && (flags & Rar4MainEncryptedHeaders) != 0)
                {
                    return default;
                }

                if (headSize < 7 || headSize > MaxRar4HeaderSize)
                {
                    return default;
                }

                if ((flags & Rar4Split) != 0)
                {
                    // 数据跨卷：本卷的 PACK_SIZE 只是片段，推不到下一卷的头，放弃
                    return default;
                }

                long dataSize = 0;

                if (type == Rar4HeadFile)
                {
                    if (headSize < Rar4FileHeaderBase)
                    {
                        return default;
                    }

                    if (position + headSize > reader.Length)
                    {
                        return new Result(true, true, position);
                    }

                    var header = new byte[headSize];
                    if (!reader.TryRead(position, header))
                    {
                        return new Result(true, true, position);
                    }

                    // LHD_LARGE 时固定头后紧跟 8 字节高 32 位（高 4 字节给 PACK_SIZE、低 4 字节给 UNP_SIZE）
                    ulong packSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(7));
                    if ((flags & Rar4Large) != 0)
                    {
                        if (headSize < Rar4FileHeaderBase + 8)
                        {
                            return default;
                        }

                        packSize |= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(Rar4FileHeaderBase)) << 32;
                    }

                    if (packSize > long.MaxValue)
                    {
                        return default;
                    }

                    dataSize = (long)packSize;
                }

                long total = headSize + dataSize;

                if (total <= 0)
                {
                    return default;
                }

                if (position + total > reader.Length)
                {
                    return new Result(true, true, position);
                }

                if (type == Rar4HeadEnd)
                {
                    // 同上：多卷 RAR4 每卷都带结束块，后面还有卷就继续
                    if (position + total == reader.Length || !StartsWithSignature(reader, position + total, Rar4Signature))
                    {
                        return new Result(true, false, 0);
                    }
                }

                position += total;
            }

            return default;
        }

        /// <summary>该偏移处是否正好是分卷签名（用于判断「后面还有一卷」）</summary>
        private static bool StartsWithSignature(VolumeReader reader, long offset, byte[] signature)
        {
            var buffer = new byte[signature.Length];
            return reader.TryRead(offset, buffer) && buffer.AsSpan().SequenceEqual(signature);
        }

        private static bool TryReadVint(ReadOnlySpan<byte> source, ref int cursor, out ulong value)        {
            value = 0;
            int shift = 0;

            while (cursor < source.Length && shift <= 63)
            {
                byte current = source[cursor++];
                value |= (ulong)(current & 0x7F) << shift;

                if ((current & 0x80) == 0)
                {
                    return true;
                }

                shift += 7;
            }

            value = 0;
            return false;
        }

        /// <summary>
        /// 把分卷拼成一个逻辑流来顺序读：只映射「偏移 → 卷 + 卷内偏移」，不实际拼接，
        /// 免得为了检查把几十 GB 的归档读进内存。
        /// </summary>
        private sealed class VolumeReader
        {
            private readonly IReadOnlyList<string> volumes;
            private readonly long[] starts;

            internal VolumeReader(IReadOnlyList<string> volumes)
            {
                this.volumes = volumes;
                starts = new long[volumes.Count];

                long offset = 0;
                for (int index = 0; index < volumes.Count; index++)
                {
                    starts[index] = offset;
                    offset += new FileInfo(volumes[index]).Length;
                }

                Length = offset;
            }

            internal long Length { get; }

            /// <summary>读满 buffer 返回 true；越过末尾返回 false（不抛异常，截断判定靠它）</summary>
            internal bool TryRead(long offset, Span<byte> buffer)
            {
                if (offset < 0 || offset + buffer.Length > Length)
                {
                    return false;
                }

                int filled = 0;

                while (filled < buffer.Length)
                {
                    long target = offset + filled;
                    int index = IndexOf(target);
                    if (index < 0)
                    {
                        return false;
                    }

                    using var stream = new FileStream(volumes[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    long localStart = target - starts[index];
                    int take = (int)Math.Min(buffer.Length - filled, stream.Length - localStart);
                    if (take <= 0)
                    {
                        return false;
                    }

                    stream.Seek(localStart, SeekOrigin.Begin);
                    stream.ReadExactly(buffer.Slice(filled, take));
                    filled += take;
                }

                return true;
            }

            /// <summary>读不超过 buffer 长度的字节，返回实际读到的数量</summary>
            internal int ReadUpTo(long offset, Span<byte> buffer)
            {
                if (offset < 0 || offset >= Length)
                {
                    return 0;
                }

                int count = (int)Math.Min(buffer.Length, Length - offset);
                return TryRead(offset, buffer[..count]) ? count : 0;
            }

            private int IndexOf(long offset)
            {
                for (int index = volumes.Count - 1; index >= 0; index--)
                {
                    if (offset >= starts[index])
                    {
                        return index;
                    }
                }

                return -1;
            }
        }
    }
}
