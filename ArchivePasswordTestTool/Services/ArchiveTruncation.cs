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
    /// 签名偏移由 <see cref="ArchiveFormatDetector"/> 给出（普通包为 0，SFX/前置杂数据为
    /// 扫描到的位置），推算的长度从该偏移起算；偏移无法确定或签名校验不过即视为不适用。
    /// </para>
    /// <para>
    /// 不适用（返回 <see langword="null"/>）的情形：不是 7z、文件短于 32 字节、
    /// 文件不存在或读失败。判断「比预期短」才报，比预期长（夹带数据）不报。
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

        /// <summary>
        /// 打开/读取被临时占用时重试的次数，理由同 <see cref="ZipTruncation"/>：
        /// 只读判读重试不改变结论，但不重试会让杀软/同步盘的短时句柄把「可能残缺」静默变成「不适用」。
        /// </summary>
        private const int ReadAttempts = 3;

        /// <summary>重试间隔，按尝试次数线性退避</summary>
        private const int RetryDelayMilliseconds = 40;

        internal static Result Inspect(string firstPath)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return InspectOnce(firstPath);
                }
                catch (Exception exception) when (attempt < ReadAttempts && IsTransient(exception))
                {
                    Thread.Sleep(RetryDelayMilliseconds * attempt);
                }
            }
        }

        /// <summary>只对「瞬时打不开/读不到」重试</summary>
        private static bool IsTransient(Exception exception) =>
            exception is IOException or UnauthorizedAccessException;

        private static Result InspectOnce(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return default;
                }

                byte[]? startHeader = ReadStartHeader(firstPath, out long startOffset);
                if (startHeader is null)
                {
                    return default;
                }

                ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(startHeader.AsSpan(NextHeaderOffsetPosition));
                ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(startHeader.AsSpan(NextHeaderOffsetPosition + 8));

                // 恶意/损坏的头可能给出天文数字：超过 1 TiB 一律视为不可信，
                // 宁可退回旧行为（交给 7-Zip 自己报错），也不拿它去吓用户。
                // 偏移与两个长度都先各限一次再加，避免 ulong 溢出绕过上限判断
                const ulong Limit = 1UL << 40;
                ulong expected = (ulong)startOffset + StartHeaderSize;
                if (nextHeaderOffset > Limit || nextHeaderSize > Limit
                    || expected + nextHeaderOffset > Limit
                    || expected + nextHeaderOffset + nextHeaderSize > Limit)
                {
                    return default;
                }

                expected += nextHeaderOffset + nextHeaderSize;

                long actual = SumVolumeLengths(firstPath);

                return new Result(true, (long)expected, actual);
            }
            catch (Exception)
            {
                // 完整性检查失败不应阻断测密
                return default;
            }
        }

        /// <summary>
        /// 读 32 字节起始头；签名偏移取格式检测结论（普通包 0、SFX/前置杂数据为扫描位置），
        /// 读不满或该偏移处签名不符时返回 null。
        /// </summary>
        private static byte[]? ReadStartHeader(string path, out long startOffset)
        {
            startOffset = 0;

            (Guid format, long offset) = ArchiveFormatDetector.DetectArchiveFormat(path);
            if (format != SevenZipGuids.CLSID_CFormat7z || offset < 0)
            {
                return null;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (offset + StartHeaderSize > stream.Length)
            {
                return null;
            }

            var buffer = new byte[StartHeaderSize];
            stream.Position = offset;
            int read = stream.ReadAtLeast(buffer, StartHeaderSize, throwOnEndOfStream: false);

            if (read < StartHeaderSize)
            {
                return null;
            }

            if (!buffer.AsSpan(0, SevenZipSignature.Length).SequenceEqual(SevenZipSignature))
            {
                return null;
            }

            startOffset = offset;
            return buffer;
        }

        /// <summary>
        /// 实际字节数：第一分卷（<c>name.7z.001</c>）按同目录同宽度序号求和，其余情况就是文件本身。
        /// 求和是「已存在的各卷之和」——少了尾卷时它必然小于预期总长，这正是要抓的情形。
        /// </summary>
        private static long SumVolumeLengths(string firstPath) =>
            VolumeSet.EnumeratePresent(firstPath).Sum(path => new FileInfo(path).Length);
    }
}
