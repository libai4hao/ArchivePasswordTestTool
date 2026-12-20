using System.Buffers.Binary;
using System.Text;

namespace ArchivePasswordTestTool
{
    internal static partial class SevenZipHeaderReader
    {
        private static bool TryReadFilesInfo(
            ref SpanReader reader,
            out int fileCount,
            out List<string> names,
            out bool[] hasStream)
        {
            fileCount = -1;
            names = [];
            hasStream = [];

            if (!reader.TryReadNumber(out ulong count) || count > 1_000_000)
            {
                return false;
            }

            fileCount = (int)count;
            byte[]? emptyBitmap = null;

            while (reader.TryReadByte(out byte property))
            {
                if (property == KEnd)
                {
                    if (names.Count != fileCount)
                    {
                        return false;
                    }

                    // KEmptyStream 的位图 MSB 优先：最高位对应第 0 个条目；
                    // 目录与空文件都算「无流」，它们不占用固实流的字节
                    hasStream = new bool[fileCount];
                    for (int index = 0; index < fileCount; index++)
                    {
                        int byteIndex = index / 8;
                        bool empty = emptyBitmap is not null
                            && byteIndex < emptyBitmap.Length
                            && (emptyBitmap[byteIndex] & (0x80 >> (index % 8))) != 0;
                        hasStream[index] = !empty;
                    }

                    return true;
                }

                if (!reader.TryReadNumber(out ulong size) || size > MaxHeaderSize)
                {
                    return false;
                }

                if (!reader.TrySlice((int)size, out ReadOnlySpan<byte> payload))
                {
                    return false;
                }

                switch (property)
                {
                    case KEmptyStream:
                        emptyBitmap = payload.ToArray();
                        break;

                    case KName:
                        if (!TryReadAllNames(payload, names))
                        {
                            return false;
                        }

                        break;
                }
            }

            return false;
        }

        /// <summary>从 kName 属性里读出全部名字；UTF-16LE、每个以 0x0000 结尾</summary>
        private static bool TryReadAllNames(ReadOnlySpan<byte> payload, List<string> names)
        {
            if (payload.Length < 1 || payload[0] != 0)
            {
                // external == 1：名字存在别处，不支持
                return false;
            }

            ReadOnlySpan<byte> body = payload[1..];
            int cursor = 0;

            while (cursor + 1 < body.Length)
            {
                int start = cursor;
                int end = start;
                while (end + 1 < body.Length && !(body[end] == 0 && body[end + 1] == 0))
                {
                    end += 2;
                }

                if (end == start)
                {
                    // 尾部的空串（或补齐）不代表名字
                    break;
                }

                names.Add(Encoding.Unicode.GetString(body[start..end]));
                cursor = end + 2;
            }

            return names.Count > 0;
        }

        /// <summary>
        /// 跳过摘要表：先一个「是否全部定义」标记，未全定义时再跟一个位图，
        /// 然后每个已定义的条目 4 字节 CRC。<paramref name="firstDefined"/> 报告第 0 个条目是否已定义。
        /// </summary>
        private static bool TrySkipDigests(ref SpanReader reader, int count, out bool firstDefined)
        {
            firstDefined = false;

            if (count <= 0)
            {
                return true;
            }

            if (!reader.TryReadByte(out byte allAreDefined))
            {
                return false;
            }

            int defined = count;
            if (allAreDefined == 0)
            {
                int bitmapSize = (count + 7) / 8;
                if (!reader.TrySlice(bitmapSize, out ReadOnlySpan<byte> bitmap))
                {
                    return false;
                }

                defined = 0;
                for (int i = 0; i < count; i++)
                {
                    if ((bitmap[i >> 3] & (0x80 >> (i & 7))) != 0)
                    {
                        defined++;
                    }
                }

                firstDefined = (bitmap[0] & 0x80) != 0;
            }
            else
            {
                firstDefined = true;
            }

            return reader.TrySkip(defined * sizeof(uint));
        }

        /// <summary>
        /// 读出摘要表（与 <see cref="TrySkipDigests"/> 同一编码，但保留 CRC 值）。
        /// 未定义的条目在结果里是 <see langword="null"/>——「没存 CRC」与「CRC 恰好是 0」必须区分，
        /// 否则导出器会把缺校验值的 folder 当成可用。
        /// </summary>
        private static bool TryReadDigests(ref SpanReader reader, int count, out List<uint?> values)
        {
            values = new List<uint?>(Math.Max(0, count));

            if (count <= 0)
            {
                return true;
            }

            if (!reader.TryReadByte(out byte allAreDefined))
            {
                return false;
            }

            bool[] defined = new bool[count];
            if (allAreDefined == 0)
            {
                int bitmapSize = (count + 7) / 8;
                if (!reader.TrySlice(bitmapSize, out ReadOnlySpan<byte> bitmap))
                {
                    return false;
                }

                for (int i = 0; i < count; i++)
                {
                    defined[i] = (bitmap[i >> 3] & (0x80 >> (i & 7))) != 0;
                }
            }
            else
            {
                Array.Fill(defined, true);
            }

            for (int i = 0; i < count; i++)
            {
                if (!defined[i])
                {
                    values.Add(null);
                    continue;
                }

                if (!reader.TrySlice(sizeof(uint), out ReadOnlySpan<byte> raw))
                {
                    return false;
                }

                values.Add(BinaryPrimitives.ReadUInt32LittleEndian(raw));
            }

            return true;
        }

        private static bool TrySkipProperties(ref SpanReader reader)
        {
            while (reader.TryReadByte(out byte property))
            {
                if (property == KEnd)
                {
                    return true;
                }

                if (!reader.TryReadNumber(out ulong size) || size > MaxHeaderSize)
                {
                    return false;
                }

                if (!reader.TrySkip((int)size))
                {
                    return false;
                }
            }

            return false;
        }
    }
}
