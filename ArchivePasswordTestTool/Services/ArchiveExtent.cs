using System.Buffers.Binary;
using ArchivePasswordTestTool.Core;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 归档在文件里的起止范围：起点来自签名扫描，终点按格式自己声明的长度算。
    /// <para>
    /// 用途只有一个：<c>-SeparateArchive</c> 把「归档那一段」单独拷出来，方便回答
    /// 「文件 5MB、包内只有 2MB，多出来的是什么」。测密本身不需要它——7-Zip 自己会跳过前置与尾随数据。
    /// </para>
    /// <para>
    /// 终点算不出来时明确返回 <see langword="false"/> 而不是猜：写出一份长度不对的文件比不写更糟，
    /// 用户会把它当成「分离成功」。已知算不出来的是 RAR（块链能走，但 7-Zip 的 RAR 处理器
    /// 对尾随数据的宽容度无法从文件结构上确认）与未知格式。
    /// </para>
    /// </summary>
    internal static class ArchiveExtent
    {
        private const int SevenZipStartHeaderSize = 32;

        /// <summary>ZIP 结束记录（EOCD）固定长度，不含注释</summary>
        private const int EocdLength = 22;

        /// <summary>注释长度字段上限，决定 EOCD 起点最远的位置</summary>
        private const int MaxCommentLength = 65535;

        private static readonly byte[] SignatureZipEocd = [0x50, 0x4B, 0x05, 0x06];

        /// <summary>
        /// 取归档范围。
        /// <para>
        /// <paramref name="start"/> 为签名绝对偏移；<paramref name="end"/> 为归档最后一个字节的下一个位置。
        /// 返回 false 表示「算不出来」（格式不识别、终点未知）。
        /// </para>
        /// </summary>
        internal static bool TryGet(string path, out long start, out long end)
        {
            start = 0;
            end = 0;

            try
            {
                (Guid format, long offset) = ArchiveFormatDetector.DetectArchiveFormat(path);
                FormatCapability capability = FormatCapabilities.For(format);
                if (capability.Format == ArchiveFormat.Unknown || !capability.SupportsRangeExtent)
                {
                    return false;
                }

                start = offset;

                return capability.Format switch
                {
                    ArchiveFormat.SevenZip => TryGet7zEnd(path, start, out end),
                    ArchiveFormat.Zip => TryGetZipEnd(path, start, out end),
                    _ => false,
                };
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 7z：32 字节签名头里有 <c>nextHeaderOffset</c>（偏移 12）与 <c>nextHeaderSize</c>（偏移 20），
        /// 归档总长 = 32 + offset + size。
        /// </summary>
        private static bool TryGet7zEnd(string path, long start, out long end)
        {
            end = 0;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (start + SevenZipStartHeaderSize > stream.Length)
            {
                return false;
            }

            var header = new byte[SevenZipStartHeaderSize];
            stream.Seek(start, SeekOrigin.Begin);
            if (stream.ReadAtLeast(header, SevenZipStartHeaderSize, throwOnEndOfStream: false) != SevenZipStartHeaderSize)
            {
                return false;
            }

            ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(12));
            ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(20));

            if (nextHeaderOffset > long.MaxValue || nextHeaderSize > long.MaxValue)
            {
                return false;
            }

            long length = SevenZipStartHeaderSize + (long)nextHeaderOffset + (long)nextHeaderSize;
            if (length <= 0 || start + length > stream.Length)
            {
                return false;
            }

            end = start + length;
            return true;
        }

        /// <summary>
        /// ZIP：从文件尾部往前找 EOCD，归档终点 = EOCD 位置 + 22 + 注释长度。
        /// 找不到或位置对不上就放弃（尾随数据里也可能出现 <c>PK\x05\x06</c>，用注释长度是否自洽来过滤）。
        /// </summary>
        private static bool TryGetZipEnd(string path, long start, out long end)
        {
            end = 0;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int window = (int)Math.Min(stream.Length, EocdLength + MaxCommentLength);
            if (window < EocdLength)
            {
                return false;
            }

            var tail = new byte[window];
            stream.Seek(stream.Length - window, SeekOrigin.Begin);
            if (stream.ReadAtLeast(tail, window, throwOnEndOfStream: false) != window)
            {
                return false;
            }

            long tailStart = stream.Length - window;

            for (int position = window - EocdLength; position >= 0; position--)
            {
                if (!tail.AsSpan(position, SignatureZipEocd.Length).SequenceEqual(SignatureZipEocd))
                {
                    continue;
                }

                int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(position + 20));
                long candidate = tailStart + position + EocdLength + commentLength;
                if (candidate <= stream.Length && candidate > start)
                {
                    end = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>分离后的目标路径：<c>name.ext</c> → <c>name[clean].ext</c></summary>
        internal static string BuildTargetPath(string archivePath)
        {
            string directory = Path.GetDirectoryName(archivePath) ?? ".";
            string name = Path.GetFileNameWithoutExtension(archivePath);
            string extension = Path.GetExtension(archivePath);
            return Path.Combine(directory, $"{name}[clean]{extension}");
        }

        /// <summary>把 <c>[start, end)</c> 拷到目标文件（流式，不整包读入内存）</summary>
        internal static void Write(string sourcePath, long start, long end, string targetPath)
        {
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);

            source.Seek(start, SeekOrigin.Begin);
            long remaining = end - start;
            var buffer = new byte[81920];

            while (remaining > 0)
            {
                int want = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, want);
                if (read <= 0)
                {
                    throw new EndOfStreamException();
                }

                target.Write(buffer, 0, read);
                remaining -= read;
            }
        }
    }
}
