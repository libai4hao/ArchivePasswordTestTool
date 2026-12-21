namespace ArchivePasswordTestTool
{
    internal static partial class SevenZipHeaderReader
    {
        private static bool TryReadExactly(Stream stream, byte[] buffer) =>
            stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;

        /// <summary>签名位置必须非负且签名头完整落在文件内（先减后比，避免 offset + 32 溢出回绕）</summary>
        private static bool TryValidateSignatureOffset(Stream stream, long signatureOffset) =>
            signatureOffset >= 0
            && stream.Length >= SignatureSize
            && signatureOffset <= stream.Length - SignatureSize;

        /// <summary>
        /// 计算 nextHeader 的绝对位置与长度：任一步都不做可能溢出的加法/乘法，
        /// 防止畸形 NextHeaderOffset 回绕后绕过越界检查，甚至把流 Position 设到非法值抛异常。
        /// </summary>
        private static bool TryGetHeaderRange(
            Stream stream,
            long signatureOffset,
            ulong nextHeaderOffset,
            ulong nextHeaderSize,
            out long headerStart,
            out int headerLength)
        {
            headerStart = 0;
            headerLength = 0;

            if (!TryValidateSignatureOffset(stream, signatureOffset))
            {
                return false;
            }

            long dataStart = signatureOffset + SignatureSize;
            if (nextHeaderOffset > (ulong)(long.MaxValue - dataStart))
            {
                return false;
            }

            long start = dataStart + (long)nextHeaderOffset;
            if (start > stream.Length || nextHeaderSize > (ulong)(stream.Length - start) || nextHeaderSize > int.MaxValue)
            {
                return false;
            }

            headerStart = start;
            headerLength = (int)nextHeaderSize;
            return true;
        }

        /// <summary>范围 [offset, offset + size) 是否完整落在长度 length 内（不会因加法溢出误判）</summary>
        private static bool IsRangeWithin(long offset, ulong size, long length) =>
            offset >= 0 && offset <= length && size <= (ulong)(length - offset);

        /// <summary>7z 头部字节流上的顺序读取器</summary>
        private ref struct SpanReader
        {
            private readonly byte[] _data;
            private int _position;

            public SpanReader(byte[] data, int start = 0)
            {
                _data = data;
                _position = start;
            }

            public bool TryReadByte(out byte value)
            {
                if (_position >= _data.Length)
                {
                    value = 0;
                    return false;
                }

                value = _data[_position++];
                return true;
            }

            /// <summary>
            /// 7z 的变长整数：首字节从高位起每遇到 1 就多读一个字节，
            /// 遇到第一个 0 后用该位以下的剩余位作为最高一段。
            /// </summary>
            public bool TryReadNumber(out ulong value)
            {
                value = 0;

                if (!TryReadByte(out byte first))
                {
                    return false;
                }

                byte mask = 0x80;
                for (int i = 0; i < 8; i++)
                {
                    if ((first & mask) == 0)
                    {
                        value |= (ulong)(first & (mask - 1)) << (8 * i);
                        return true;
                    }

                    if (!TryReadByte(out byte next))
                    {
                        return false;
                    }

                    value |= (ulong)next << (8 * i);
                    mask >>= 1;
                }

                return true;
            }

            public bool TrySlice(int count, out ReadOnlySpan<byte> value)
            {
                if (count < 0 || count > _data.Length - _position)
                {
                    value = default;
                    return false;
                }

                value = _data.AsSpan(_position, count);
                _position += count;
                return true;
            }

            public bool TrySkip(int count) => TrySlice(count, out _);
        }
    }
}
