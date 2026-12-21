using System.Buffers.Binary;
using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// ZIP 归档完整性检查：找结尾的中央目录结束记录（EOCD），核对「声明的结尾」与实际字节数。
    /// <para>
    /// 为什么需要：ZIP 被截断（下载中断、拷贝不全）时，7-Zip 仍能 Open，但条目数为 0，
    /// 程序会把「包不完整」当成 header 加密，于是每个候选密码都被判错，最后以退出码 0
    /// 输出「未找到正确的解压密码」。实测截断 200 字节即可复现。
    /// </para>
    /// <para>
    /// 判据（任一成立即判残缺）：
    /// <list type="number">
    /// <item>最后 64 KiB + 22 字节窗口里没有 EOCD → 缺少结束记录；</item>
    /// <item>EOCD 声明的结尾（EOCD 位置 + 22 + 注释长度）超过实际字节数 → 尾部被截断；</item>
    /// <item>中央目录末端（<c>cdOffset + cdSize</c>）落到了 EOCD 之后 → 目录被截断。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 归档起点由 <see cref="ArchiveFormatDetector"/> 给出（普通包为 0，SFX/前置杂数据为
    /// 扫描到的位置），中央目录里声明的相对偏移一律加上这个起点再与实际字节数比。
    /// SFX/自解压（开头是 PE）、ZIP64 结构在窗口里对不上、读失败，一律按「不适用」或
    /// 「判不出」退回旧行为——完整性检查宁可漏报，也不能把好包判成坏包。
    /// 例外：ZIP64 locator 指向的结束记录超出文件末尾，那种偏移在任何写法下都不成立，
    /// 按「缺少结束记录」判残缺。
    /// </para>
    /// </summary>
    internal static class ZipTruncation
    {
        private static readonly byte[] EocdSignature = [0x50, 0x4B, 0x05, 0x06];
        private static readonly byte[] Zip64LocatorSignature = [0x50, 0x4B, 0x06, 0x07];
        private static readonly byte[] Zip64EocdSignature = [0x50, 0x4B, 0x06, 0x06];

        /// <summary>EOCD 固定部分长度（不含注释）</summary>
        private const int EocdLength = 22;

        /// <summary>注释长度字段上限 65535，故 EOCD 起点最远在文件末尾 22 + 65535 字节内</summary>
        private const int MaxCommentLength = 65535;

        private const int Zip64LocatorLength = 20;
        private const int Zip64EocdLength = 56;

        /// <summary>
        /// 检查结果。<see cref="Applies"/> 为 false 表示不适用（非 ZIP、SFX、解析失败）。
        /// <see cref="EndRecordMissing"/> 为 true 时没有可比较的「应有长度」。
        /// </summary>
        internal readonly record struct Result(
            bool Applies,
            bool IsTruncated,
            long ExpectedBytes,
            long ActualBytes,
            bool EndRecordMissing);

        internal static Result Inspect(string firstPath)
        {
            try
            {
                return TransientRetry.Run(() => InspectOnce(firstPath));
            }
            catch (Exception)
            {
                // 重试用尽仍读不到：按不适用退回旧行为，绝不把「读不到」说成「包是好的」
                return default;
            }
        }

        private static Result InspectOnce(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return default;
                }

                IReadOnlyList<string> volumes = VolumeSet.EnumeratePresent(firstPath);
                if (volumes.Count == 0)
                {
                    return default;
                }

                (Guid format, long startOffset) = ArchiveFormatDetector.DetectArchiveFormatChecked(volumes[0]);
                FormatCapability capability = FormatCapabilities.For(format);
                if (!capability.SupportsTruncationCheck || capability.Format != ArchiveFormat.Zip)
                {
                    return default;
                }

                long actual = volumes.Sum(path => new FileInfo(path).Length);
                byte[] tail = ReadTail(volumes, EocdLength + MaxCommentLength);
                long tailStart = actual - tail.Length;

                int eocd = FindEocd(tail);
                if (eocd < 0)
                {
                    return new Result(true, true, 0, actual, EndRecordMissing: true);
                }

                long eocdPosition = tailStart + eocd;
                int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 20));
                long declaredEnd = eocdPosition + EocdLength + commentLength;

                if (declaredEnd > actual)
                {
                    return new Result(true, true, declaredEnd, actual, EndRecordMissing: false);
                }

                if (!TryReadCentralDirectoryRange(
                        tail, tailStart, eocd, startOffset, actual,
                        out long centralDirectoryEnd, out bool zip64EndBeyondFile))
                {
                    if (zip64EndBeyondFile)
                    {
                        // locator 指向的 ZIP64 结束记录落在文件末尾之外：那不是「解析方式不对」，
                        // 是记录真的不在了（尾部被截）
                        return new Result(true, true, declaredEnd, actual, EndRecordMissing: true);
                    }

                    // 结构在窗口里对不上：不判残缺，但也不退回「不适用」——
                    // 已确认是 ZIP，退回不适用等于把完整性检查整个关掉
                    return new Result(true, false, declaredEnd, actual, EndRecordMissing: false);
                }

                if (centralDirectoryEnd > eocdPosition)
                {
                    return new Result(true, true, centralDirectoryEnd, actual, EndRecordMissing: false);
                }

                return new Result(true, false, declaredEnd, actual, EndRecordMissing: false);
            }
            catch (Exception exception) when (!TransientRetry.IsTransient(exception))
            {
                // 解析类异常按不适用处理；瞬时 IO 交给外层重试，不能在这里吞掉
                return default;
            }
        }

        /// <summary>
        /// 从结尾往前找 EOCD。优先取「记录完整落在窗口内」的那个（正常包，含尾部夹带数据的包）；
        /// 都不完整时退而取「记录头落在窗口内」的最后一个，交给调用方按声明长度判截断。
        /// </summary>
        private static int FindEocd(byte[] tail)
        {
            int partial = -1;

            for (int position = tail.Length - EocdLength; position >= 0; position--)
            {
                if (!tail.AsSpan(position, EocdSignature.Length).SequenceEqual(EocdSignature))
                {
                    continue;
                }

                if (partial < 0)
                {
                    partial = position;
                }

                int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(position + 20));
                if (position + EocdLength + commentLength <= tail.Length)
                {
                    return position;
                }
            }

            return partial;
        }

        /// <summary>
        /// 读中央目录区间末端（绝对文件偏移）。ZIP64 时从 EOCD64 取真实值；
        /// 解析不出（结构不在窗口内、签名对不上）返回 false。
        /// <para>
        /// 归档内声明的偏移按规范相对归档起点：非 ZIP64 的 <c>offset</c> 一定加
        /// <paramref name="startOffset"/>；EOCD64 里的偏移两种写法都见过（相对起点 / 文件绝对），
        /// 与 EOCD64 自身位置对得上的那一种才算数。
        /// </para>
        /// <para>
        /// <paramref name="endBeyondFile"/> 为 true 表示 locator 声明的 EOCD64 偏移超过了
        /// 归档实际长度——两种偏移写法下都解释不通，只能是记录被截掉。
        /// </para>
        /// </summary>
        private static bool TryReadCentralDirectoryRange(
            byte[] tail, long tailStart, int eocd, long startOffset, long actual,
            out long end, out bool endBeyondFile)
        {
            end = 0;
            endBeyondFile = false;

            ushort entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));

            bool zip64 = entries == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue;

            if (!zip64)
            {
                end = startOffset + (long)offset + size;
                return true;
            }

            int locator = eocd - Zip64LocatorLength;
            if (locator < 0 || !tail.AsSpan(locator, Zip64LocatorSignature.Length).SequenceEqual(Zip64LocatorSignature))
            {
                return false;
            }

            ulong eocd64Offset = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(locator + 8));

            // 两种偏移写法（相对归档起点 / 文件绝对）都不可能超过归档总长：
            // 超过了就是 locator 指向的记录已经被截掉，这一条足以判残缺
            if (eocd64Offset > (ulong)actual)
            {
                endBeyondFile = true;
                return false;
            }

            // EOCD64 紧邻 locator 之前、长度固定；位置还要与 locator 里声明的偏移对上，
            // 否则说明窗口截断方式不对，宁可不判
            int eocd64 = locator - Zip64EocdLength;
            if (eocd64 < 0 || !tail.AsSpan(eocd64, Zip64EocdSignature.Length).SequenceEqual(Zip64EocdSignature))
            {
                return false;
            }

            long absoluteEocd64 = tailStart + eocd64;
            long baseOffset;

            if (eocd64Offset == (ulong)absoluteEocd64)
            {
                baseOffset = 0;
            }
            else if (absoluteEocd64 >= startOffset
                && eocd64Offset == (ulong)(absoluteEocd64 - startOffset))
            {
                baseOffset = startOffset;
            }
            else
            {
                return false;
            }

            ulong size64 = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocd64 + 40));
            ulong offset64 = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocd64 + 48));

            if (offset64 > long.MaxValue || size64 > long.MaxValue)
            {
                return false;
            }

            end = baseOffset + (long)offset64 + (long)size64;
            return true;
        }

        /// <summary>
        /// 取拼接后归档的尾部字节。分卷时从最后一卷往前回溯，
        /// 免得 EOCD 恰好跨在卷边界上被判成「缺少结束记录」。
        /// </summary>
        private static byte[] ReadTail(IReadOnlyList<string> volumes, int wanted)
        {
            var chunks = new List<byte[]>();

            for (int index = volumes.Count - 1; index >= 0 && wanted > 0; index--)
            {
                using var stream = new FileStream(volumes[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int take = (int)Math.Min(wanted, stream.Length);
                var buffer = new byte[take];
                stream.Seek(stream.Length - take, SeekOrigin.Begin);
                stream.ReadExactly(buffer);
                chunks.Add(buffer);
                wanted -= take;
            }

            var result = new byte[chunks.Sum(chunk => chunk.Length)];
            int cursor = result.Length;

            // chunks[0] 是最后一卷，必须落在缓冲区末尾；从后往前填
            foreach (byte[] chunk in chunks)
            {
                cursor -= chunk.Length;
                chunk.CopyTo(result, cursor);
            }

            return result;
        }

    }
}
