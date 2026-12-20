using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 压缩包格式检测：按文件头签名识别格式与数据偏移。
    /// <para>
    /// 三种形态都要认：
    /// <list type="bullet">
    /// <item>普通包：签名在偏移 0；</item>
    /// <item>SFX 自解压：PE(MZ) stub 之后跟归档数据，需扫描定位；</item>
    /// <item>前置杂数据：归档前面拼了一段别的数据（下载器填充、广告尾、手工拼接），
    /// WinRAR/7-Zip 都能打开，本程序以前直接判「格式不识别」退出 1。</item>
    /// </list>
    /// 尾随杂数据不需要处理：7-Zip 本来就宽容，读归档只看自己声明的长度。
    /// </para>
    /// <para>
    /// 扫描有误判风险，尤其 ZIP 的签名只有 4 字节——随机数据里出现
    /// <c>PK\x03\x04</c> 的概率约 1/4G，64MB 窗口下不能忽略。所以 ZIP 候选必须在候选偏移处
    /// 通过本地文件头的结构校验（见 <see cref="IsPlausibleZipLocalHeader"/>）才被接受。
    /// </para>
    /// </summary>
    internal static class ArchiveFormatDetector
    {
        // MZ（PE）封装 SFX 的 stub 扫描窗口上限，覆盖常见 7z/WinRAR SFX 模块大小
        private const int SfxScanWindowBytes = 8 * 1024 * 1024;

        // 前置杂数据的扫描窗口：再大就不是「夹带」而是别的东西了，扫描成本也不该无限涨
        private const int JunkScanWindowBytes = 64 * 1024 * 1024;

        // 扫描分块：一次 1MB，块间留「最长签名 - 1」字节重叠，避免签名跨块漏掉
        private const int ScanChunkBytes = 1024 * 1024;
        private const int ScanOverlapBytes = 8;

        // 格式检测缓存：并行场景下多个 context 会重复检测同一文件。
        // 键带上（长度, 最后写入时间）：同名文件被替换（重新下载/重新生成样本）后
        // 旧格式结论必须失效，只按路径缓存会把过期结果一直用下去
        private static readonly ConcurrentDictionary<(string Path, long Length, long WriteTicks), (Guid Format, long Offset)> FormatDetectionCache = new();

        private static readonly byte[] Signature7z = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
        private static readonly byte[] SignatureZip = [0x50, 0x4B, 0x03, 0x04];
        private static readonly byte[] SignatureRar4 = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
        private static readonly byte[] SignatureRar5 = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

        /// <summary>
        /// 识别压缩包格式及签名偏移。
        /// 普通压缩包：签名位于文件头（Offset=0）。
        /// SFX 自解压包：exe stub（MZ 头）+ 追加的压缩数据，签名位于 stub 之后，
        /// 需在扫描窗口内定位签名偏移，供 IInArchive.Open 的 maxCheckStartPosition 使用。
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <returns>格式 GUID 与签名偏移；无法识别时 Format 为 Guid.Empty</returns>
        public static (Guid Format, long Offset) DetectArchiveFormat(string filePath)
        {
            try
            {
                return DetectArchiveFormatChecked(filePath);
            }
            catch (Exception)
            {
                // 读取失败（被占用/权限/瞬时 IO）不是「这不是压缩包」这个结论，
                // 不能写进缓存：否则一次瞬时失败会把该文件永久记成无法识别
                return (Guid.Empty, 0);
            }
        }

        /// <summary>
        /// 与 <see cref="DetectArchiveFormat"/> 相同，但瞬时 IO 重试用尽后把异常抛给调用方。
        /// 完整性判读（截断检测）用它，才能让外层 <see cref="TransientRetry"/> 再接一轮重试；
        /// 若在这里吞成 <see cref="Guid.Empty"/>，外层会把「暂时读不到」误当成「不是归档」。
        /// </summary>
        internal static (Guid Format, long Offset) DetectArchiveFormatChecked(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);

            // 先取一次元数据快照：读不到（文件不存在/权限）就用 0，缓存仍只在本次快照内生效
            long length = 0;
            long writeTicks = 0;

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Exists)
                {
                    length = info.Length;
                    writeTicks = info.LastWriteTimeUtc.Ticks;
                }
            }
            catch (Exception)
            {
                // 元数据取不到不阻断检测本身，交给下面的读取路径去失败
            }

            // 瞬时占用要重试：探测结论是完整性检查与模式选择的依据，
            // 一次 IOException 直接返回「无法识别」会把它降级成「不适用」
            return TransientRetry.Run(() =>
                FormatDetectionCache.GetOrAdd((fullPath, length, writeTicks), static key => Detect(key.Path)));
        }

        /// <summary>
        /// 真正的检测逻辑（打开文件、读签名、必要时扫描 SFX stub）。
        /// <para>
        /// 这里**不吞异常**：调用方据「抛没抛」区分「检测跑完了、结论是无法识别」与「压根没读成」，
        /// 只有前者可以进缓存。
        /// </para>
        /// </summary>
        private static (Guid Format, long Offset) Detect(string path)
        {
            using var fileStream = File.OpenRead(path);
            long fileLength = fileStream.Length;
            if (fileLength < 4)
            {
                return (Guid.Empty, 0);
            }

            byte[] head = new byte[(int)Math.Min(fileLength, 8)];
            fileStream.ReadExactly(head, 0, head.Length);

            if (head[0] != 0x4D || head[1] != 0x5A) // 非 PE(MZ)：普通压缩包或前置杂数据
            {
                (Guid Format, long Offset) fromHead = DetectFromHead(head);
                if (fromHead.Format != Guid.Empty)
                {
                    return fromHead;
                }

                // 头部不像归档：可能是前面拼了杂数据，在窗口内找真正的归档起点
                return ScanForSignature(fileStream, 0, JunkScanWindowBytes);
            }

            // PE(MZ) 封装：读入 stub 扫描窗口，按优先级定位真实压缩数据签名
            int window = (int)Math.Min(fileLength, SfxScanWindowBytes);
            byte[] buffer = new byte[window];
            fileStream.Seek(0, SeekOrigin.Begin);
            fileStream.ReadExactly(buffer, 0, window);
            ReadOnlySpan<byte> span = buffer;

            int idx = IndexOfPattern(span, Signature7z);
            if (idx >= 0)
            {
                return (SevenZipGuids.CLSID_CFormat7z, idx);
            }

            idx = IndexOfPattern(span, SignatureRar5);
            if (idx >= 0)
            {
                return (SevenZipGuids.CLSID_CFormatRar5, idx);
            }

            idx = IndexOfPattern(span, SignatureRar4);
            if (idx >= 0)
            {
                return (SevenZipGuids.CLSID_CFormatRar, idx);
            }

            idx = IndexOfPattern(span, SignatureZip);
            if (idx >= 0)
            {
                return (SevenZipGuids.CLSID_CFormatZip, idx);
            }

            return (Guid.Empty, 0);
        }

        /// <summary>
        /// 在 <paramref name="start"/> 起的 <paramref name="limitBytes"/> 字节内按分块找归档签名，
        /// 返回最早那个「可信」候选的绝对偏移。找不到返回 <see cref="Guid.Empty"/>。
        /// <para>
        /// 取「最早」而不是「按格式优先级」：前置杂数据里出现什么字节都不奇怪，
        /// 真正的归档起点是第一个结构说得通的签名。
        /// </para>
        /// </summary>
        private static (Guid Format, long Offset) ScanForSignature(FileStream stream, long start, long limitBytes)
        {
            long fileLength = stream.Length;
            long limit = Math.Min(fileLength, start + limitBytes);
            var buffer = new byte[ScanChunkBytes + ScanOverlapBytes];
            long position = start;

            while (position < limit)
            {
                int count = (int)Math.Min(buffer.Length, limit - position);
                stream.Seek(position, SeekOrigin.Begin);
                int read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
                if (read <= 0)
                {
                    break;
                }

                ReadOnlySpan<byte> span = buffer.AsSpan(0, read);
                int searchFrom = 0;

                while (true)
                {
                    (Guid format, int index, int length) = FindNextSignature(span, searchFrom);
                    if (index < 0)
                    {
                        break;
                    }

                    long absolute = position + index;
                    if (format == SevenZipGuids.CLSID_CFormatZip && !IsPlausibleZipLocalHeader(stream, absolute))
                    {
                        // 4 字节签名的随机碰撞：跳过这个候选，继续往后找
                        searchFrom = index + 1;
                        continue;
                    }

                    return (format, absolute);
                }

                if (read < count)
                {
                    break;
                }

                position += ScanChunkBytes;
            }

            return (Guid.Empty, 0);
        }

        /// <summary>
        /// 在缓冲区内找「最早出现」的归档签名，同位置取更长的那个。
        /// </summary>
        private static (Guid Format, int Index, int Length) FindNextSignature(ReadOnlySpan<byte> span, int start)
        {
            (Guid Format, int Index, int Length) best = (Guid.Empty, -1, 0);

            Consider(span, start, Signature7z, SevenZipGuids.CLSID_CFormat7z, ref best);
            Consider(span, start, SignatureRar5, SevenZipGuids.CLSID_CFormatRar5, ref best);
            Consider(span, start, SignatureRar4, SevenZipGuids.CLSID_CFormatRar, ref best);
            Consider(span, start, SignatureZip, SevenZipGuids.CLSID_CFormatZip, ref best);

            return best;

            static void Consider(ReadOnlySpan<byte> span, int start, byte[] signature, Guid format,
                ref (Guid Format, int Index, int Length) best)
            {
                int index = IndexOfPattern(span[start..], signature);
                if (index < 0)
                {
                    return;
                }

                index += start;

                if (best.Index < 0 || index < best.Index || (index == best.Index && signature.Length > best.Length))
                {
                    best = (format, index, signature.Length);
                }
            }
        }

        /// <summary>
        /// ZIP 候选结构校验：读 30 字节本地文件头，字段取值范围对得上才认。
        /// <para>
        /// 只校验「像不像」而不解析整条目录链：目的是把随机碰撞挡掉，
        /// 真的 ZIP 由 7-Zip 自己去解，这里多解析一层只会引入新的不一致。
        /// </para>
        /// </summary>
        private static bool IsPlausibleZipLocalHeader(FileStream stream, long offset)
        {
            const int LocalHeaderSize = 30;

            if (offset + LocalHeaderSize > stream.Length)
            {
                return false;
            }

            var header = new byte[LocalHeaderSize];
            stream.Seek(offset, SeekOrigin.Begin);
            if (stream.ReadAtLeast(header, LocalHeaderSize, throwOnEndOfStream: false) != LocalHeaderSize)
            {
                return false;
            }

            if (!header.AsSpan(0, SignatureZip.Length).SequenceEqual(SignatureZip))
            {
                return false;
            }

            ushort versionNeeded = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
            ushort nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26));

            // 版本号 10（1.0）~ 63（6.3）覆盖实际存在的 ZIP；压缩方法只认 7-Zip 支持的几种
            if (versionNeeded is < 10 or > 63)
            {
                return false;
            }

            if (method is not (0 or 8 or 9 or 12 or 14 or 93 or 95 or 98 or 99))
            {
                return false;
            }

            return nameLength is > 0 and <= 4096;
        }

        /// <summary>
        /// 按文件头字节检测格式（兼容旧调用方式）
        /// </summary>
        private static (Guid Format, long Offset) DetectFromHead(byte[] header)
        {
            int available = header.Length;

            // 检查7z格式签名：37 7A BC AF 27 1C
            if (available >= 6 &&
                header[0] == 0x37 && header[1] == 0x7A &&
                header[2] == 0xBC && header[3] == 0xAF &&
                header[4] == 0x27 && header[5] == 0x1C)
            {
                return (SevenZipGuids.CLSID_CFormat7z, 0);
            }

            // 检查Zip格式签名：50 4B 03 04 或 50 4B 05 06 或 50 4B 07 08
            if (available >= 4 &&
                header[0] == 0x50 && header[1] == 0x4B)
            {
                if (header[2] == 0x03 && header[3] == 0x04) // 标准Zip
                    return (SevenZipGuids.CLSID_CFormatZip, 0);
                if (header[2] == 0x05 && header[3] == 0x06) // 空Zip
                    return (SevenZipGuids.CLSID_CFormatZip, 0);
                if (header[2] == 0x07 && header[3] == 0x08) // 分卷Zip
                    return (SevenZipGuids.CLSID_CFormatZip, 0);
            }

            // 检查Rar4格式签名：52 61 72 21 1A 07 00
            if (available >= 7 &&
                header[0] == 0x52 && header[1] == 0x61 &&
                header[2] == 0x72 && header[3] == 0x21 &&
                header[4] == 0x1A && header[5] == 0x07 &&
                header[6] == 0x00)
            {
                return (SevenZipGuids.CLSID_CFormatRar, 0);
            }

            // 检查Rar5格式签名：52 61 72 21 1A 07 01 00
            if (available >= 8 &&
                header[0] == 0x52 && header[1] == 0x61 &&
                header[2] == 0x72 && header[3] == 0x21 &&
                header[4] == 0x1A && header[5] == 0x07 &&
                header[6] == 0x01 && header[7] == 0x00)
            {
                return (SevenZipGuids.CLSID_CFormatRar5, 0);
            }

            return (Guid.Empty, 0);
        }

        /// <summary>
        /// 在缓冲区内查找字节模式，返回首次出现的绝对偏移（未找到返回 -1）
        /// </summary>
        private static int IndexOfPattern(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        {
            if (haystack.Length < needle.Length)
            {
                return -1;
            }

            int searchFrom = 0;
            while (searchFrom <= haystack.Length - needle.Length)
            {
                int relative = haystack[searchFrom..].IndexOf(needle[0]);
                if (relative < 0)
                {
                    return -1;
                }

                int absolute = searchFrom + relative;
                if (haystack.Slice(absolute, needle.Length).SequenceEqual(needle))
                {
                    return absolute;
                }

                searchFrom = absolute + 1;
            }

            return -1;
        }
    }
}
