using System.Buffers.Binary;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 7z 归档完整性检查：用 32 字节明文起始头推算「这个包本该有多长」，
    /// 与实际字节数（分卷则为各卷之和）比较。
    /// <para>
    /// 为什么需要：文件被截断、分卷尾卷缺失时，7-Zip 仍能 Open 成功但条目数为 0，
    /// 程序会把「包不完整」当成「header 加密」，于是每个候选密码都被判错，
    /// 最后以确定口吻 + 退出码 0 输出「未找到正确的解压密码」。用户随后只会去换更大的字典。
    /// </para>
    /// <para>
    /// 只做 7z（含 <c>.001</c> 分卷）：7z 的起始头永远是明文，且直接给出
    /// <c>nextHeaderOffset/nextHeaderSize</c>，长度可精确推算，不需要解析任何加密结构。
    /// ZIP 走中央目录校验、RAR 需解析结束头（后者还要处理头部加密），不在本类。
    /// </para>
    /// <para>
    /// 不适用（返回 <see langword="null"/>）的情形：签名不在偏移 0（SFX 封装）、
    /// 文件短于 32 字节、文件不存在或读失败。判断「比预期短」才报，比预期长（夹带数据）不报。
    /// </para>
    /// </summary>
    internal static class ArchiveTruncation
    {
        private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

        private const int StartHeaderSize = 32;

        /// <summary>偏移：<c>nextHeaderOffset</c> 紧跟 6 字节签名 + 2 字节版本 + 4 字节起始头 CRC 之后</summary>
        private const int NextHeaderOffsetPosition = 12;

        /// <summary>检查结果：<see cref="ExpectedBytes"/> 为 0 表示不适用</summary>
        internal readonly record struct Result(bool Applies, long ExpectedBytes, long ActualBytes)
        {
            internal bool IsTruncated => Applies && ActualBytes < ExpectedBytes;
        }

        internal static Result Inspect(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return default;
                }

                byte[]? startHeader = ReadStartHeader(firstPath);
                if (startHeader is null)
                {
                    return default;
                }

                ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(startHeader.AsSpan(NextHeaderOffsetPosition));
                ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(startHeader.AsSpan(NextHeaderOffsetPosition + 8));

                // 恶意/损坏的头可能给出天文数字：超过 long 范围或超过 1 TiB 一律视为不可信，
                // 宁可退回旧行为（交给 7-Zip 自己报错），也不拿它去吓用户
                ulong expected = unchecked((ulong)StartHeaderSize + nextHeaderOffset + nextHeaderSize);
                if (nextHeaderOffset > long.MaxValue || nextHeaderSize > long.MaxValue || expected > 1UL << 40)
                {
                    return default;
                }

                long actual = SumVolumeLengths(firstPath);

                return new Result(true, (long)expected, actual);
            }
            catch (Exception)
            {
                // 完整性检查失败不应阻断测密
                return default;
            }
        }

        /// <summary>读 32 字节起始头；签名不在偏移 0 或读不满时返回 null</summary>
        private static byte[]? ReadStartHeader(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[StartHeaderSize];
            int read = stream.ReadAtLeast(buffer, StartHeaderSize, throwOnEndOfStream: false);

            if (read < StartHeaderSize)
            {
                return null;
            }

            return buffer.AsSpan(0, SevenZipSignature.Length).SequenceEqual(SevenZipSignature) ? buffer : null;
        }

        /// <summary>
        /// 实际字节数：第一分卷（<c>name.7z.001</c>）按同目录同宽度序号求和，其余情况就是文件本身。
        /// 求和是「已存在的各卷之和」——少了尾卷时它必然小于预期总长，这正是要抓的情形。
        /// </summary>
        private static long SumVolumeLengths(string firstPath)
        {
            if (!VolumeSet.TryNumericPart(Path.GetFileName(firstPath), out string stem, out int width, out int number)
                || number != 1)
            {
                return new FileInfo(firstPath).Length;
            }

            string directory = Path.GetDirectoryName(firstPath) ?? ".";
            long total = 0;

            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (!VolumeSet.TryNumericPart(Path.GetFileName(file), out string otherStem, out int otherWidth, out _))
                {
                    continue;
                }

                if (otherWidth == width && string.Equals(otherStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    total += new FileInfo(file).Length;
                }
            }

            return total;
        }
    }
}
