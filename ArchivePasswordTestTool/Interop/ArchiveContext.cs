using ArchivePasswordTestTool.Properties;
using System.Runtime.InteropServices;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 打开归档失败：绝大多数是密码不匹配——header 加密 / 全加密包在 Open 阶段
    /// 就校验密码，密码错误必然失败。单独异常类型让测试循环只吞掉这一类
    /// "预期内的密码失败"，不把 OOM、dll 加载失败等真实故障伪装成"未找到密码"。
    /// </summary>
    internal sealed class ArchivePasswordException(int hresult, Exception? innerException = null)
        : Exception($"Cannot open archive: wrong password or corrupted data (HRESULT 0x{hresult:X8}).", innerException);

    /// <summary>解压资源上限（防压缩炸弹/句柄与路径滥用）；默认值宽松，可用 CLI 选项覆盖</summary>
    internal sealed record ExtractLimits(
        int MaxFiles = 200_000,
        long MaxTotalBytes = 200L * 1024 * 1024 * 1024,
        long MaxSingleFileBytes = 50L * 1024 * 1024 * 1024,
        int MaxPathLength = 1024,
        int MaxDepth = 64)
    {
        public static ExtractLimits FromOptions(Options options) => new(
            options.ExtractMaxFiles ?? 200_000,
            (long)(options.ExtractMaxTotalMB ?? 204_800) * 1024 * 1024,
            (long)(options.ExtractMaxFileMB ?? 51_200) * 1024 * 1024);
    }

    /// <summary>解压选项：是否覆盖同名文件、是否跳过非法成员（false 时整包失败）、资源上限。</summary>
    internal sealed record ExtractOptions(
        bool Overwrite = false,
        bool SkipUnsafeMembers = true,
        ExtractLimits? Limits = null)
    {
        internal ExtractLimits EffectiveLimits => Limits ?? new ExtractLimits();
    }

    /// <summary>解压结果。Error 非空表示未解压或解压失败；破解成功与否由调用方另行判定。</summary>
    internal sealed record ExtractOutcome(
        string Destination,
        int FileCount,
        long TotalBytes,
        IReadOnlyList<string> Skipped,
        string? Error);

    /// <summary>
    /// 压缩包上下文，管理压缩包的生命周期
    /// </summary>
    public class ArchiveContext : IDisposable
    {
        public readonly Guid Type;
        public readonly ArchiveInfo Info;

        private bool _disposed;
        private readonly IInArchive archive;
        private readonly IArchiveSourceStream? fileStream;
        private readonly Lock actionLock = new();

        /// <summary>
        /// 打开压缩包的结果：S_OK(0) 表示成功。header 加密包依赖此值判断密码是否正确。
        /// </summary>
        private readonly int _openResult;

        /// <summary>
        /// 压缩数据签名偏移：普通包为 0；SFX（exe stub 封装）为扫描得到的偏移。
        /// 传入 Open 的 maxCheckStartPosition，避免处理器把 PE stub 当作归档数据。
        /// </summary>
        private readonly long _streamOffset;

        /// <summary>
        /// 收集分卷物理文件路径：传入 name.ext.001 时按此目录收集 .001..N 直至第一个缺口。
        /// 仅当传入的是首分卷且存在至少两个分卷时启用链接。
        /// <para>
        /// 命名判据与「首卷必须是 0/1」「.999 之后是 .1000」这些细节都在 <see cref="VolumeSet"/>，
        /// 这里只负责「够不够两卷」这个调用方契约。
        /// </para>
        /// internal 以便测试项目直接单元测试分卷收集规则。
        /// </summary>
        internal static bool TryGetVolumePaths(string firstPath, out List<string> paths)
        {
            paths = [];

            try
            {
                IReadOnlyList<string> sequence = VolumeSet.EnumerateSequence(firstPath);
                if (sequence.Count > 1)
                {
                    paths = [.. sequence];
                    return true;
                }
            }
            catch (Exception)
            {
                // 收集失败按「不是分卷」处理
            }

            // 契约：返回 false 时 out 列表必须为空，避免调用方误用部分匹配
            paths = [];
            return false;
        }

        private static IInArchive OpenArchive(SevenZipLibrary library, Guid formatGuid, Guid iidInArchive, string archivePath, string? password, long streamOffset, out IArchiveSourceStream stream, out int openResult)
        {
            int hr = library.CreateObject<IInArchive>(ref formatGuid, ref iidInArchive, out IInArchive? archive);

            if (hr < 0 || archive is null)
            {
                Marshal.ThrowExceptionForHR(hr);
                throw new InvalidOperationException(Resources.CreateArchiveInterfaceFailed);
            }

            // 分卷压缩包（secret.7z.001 等）：7-Zip 的分卷链接逻辑在 UI 层（7z.exe 的 OpenArchive.cpp），
            // 不在 7z.dll 内，因此需由调用方自行把全部分卷拼成连续虚拟流再交给 Open。
            stream = TryGetVolumePaths(archivePath, out var volumePaths)
                ? new MultiVolumeInStream(volumePaths)
                : new FileInStream(archivePath);

            // 传入真实签名位置：普通包为 0；SFX（exe stub 封装）为扫描得到的偏移
            ulong maxCheckStartPosition = unchecked((ulong)streamOffset);

            IArchiveOpenCallback openCallback = new PasswordOpenCallback(password, archivePath);

            hr = archive.Open((IInStream)stream, ref maxCheckStartPosition, openCallback);

            if (hr < 0)
            {
                // 源生成 COM 无 Marshal.ReleaseComObject 等价物：RCW 由 GC 回收。
                // 这里主动 Close 以尽快释放 7z 内部句柄（这才是真正占资源的部分）
                try
                {
                    archive.Close();
                }
                catch
                {
                    // 打开失败时 Close 可能也报错，忽略
                }

                stream.Dispose();
                throw new ArchivePasswordException(hr);
            }

            openResult = hr;
            return archive;
        }

        /// <summary>
        /// 打开压缩包。info 为共享的只读归档信息（多密码重开同一包时复用，
        /// 避免重复枚举条目）；为空时本实例负责检测格式并填充 Info。
        /// </summary>
        /// <param name="dllPath">7z.dll路径</param>
        /// <param name="archivePath">压缩包路径</param>
        /// <param name="password">打开压缩包时使用的密码（可选）</param>
        /// <param name="info">可选的共享归档信息（调用方已探测过时传入）</param>
        public ArchiveContext(string dllPath, string archivePath, string? password, ArchiveInfo? info = null)
        {
            if (!File.Exists(archivePath))
            {
                // 消息走资源本地化：这里原本硬编码英文，与项目其余错误提示不一致
                throw new FileNotFoundException(Resources.ArchiveFileNotFound);
            }

            // 共享 Info 只带格式；签名偏移仍需按文件解析（命中检测缓存，开销极小）
            var (format, signatureOffset) = ArchiveFormatDetector.DetectArchiveFormat(archivePath);
            _streamOffset = signatureOffset;

            if (info is null)
            {
                Type = format;
                if (Type == Guid.Empty)
                {
                    // 面向用户的错误消息必须走资源：定死中文会让 en/ja/fr/ru 用户看到中文
                    throw new InvalidOperationException(Resources.UnsupportedArchiveFormat);
                }

                Info = new ArchiveInfo { Type = Type, SignatureOffset = signatureOffset };
            }
            else
            {
                Info = info;
                Type = info.Type;
            }

            // 进程级共享库：同一路径只加载一次（详见 SevenZipLibrary）
            var library = SevenZipLibrary.GetShared(dllPath);

            archive = OpenArchive(library, Type, SevenZipGuids.IID_IInArchive, archivePath, password, _streamOffset, out var fs, out int openResult);
            fileStream = fs;
            _openResult = openResult;

            // 注意：info 非空时绝不重新 Populate —— 共享 Info 是多线程只读对象，
            // 写共享对象会覆写 IsHeaderEncryption 导致后续迭代错误地走 Extract 分支并崩溃
            if (info is null)
            {
                PopulateArchiveInfo(archive, Info, openResult);
            }
        }

        private static void PopulateArchiveInfo(IInArchive archive, ArchiveInfo info, int openResult)
        {
            archive.GetNumberOfItems(out uint fileCount);
            info.FileCount = fileCount;

            if (fileCount == 0)
            {
                // 条目数为 0 有两种完全不同的原因，必须区分（否则空归档会被当成加密包，
                // 任何密码都能"打开"，TestPassword 的 header 分支就会把字典里第一个密码报成正确密码）：
                //   openResult != 0（S_FALSE）= header 解不开（无密码/密码错）→ header 加密包
                //   openResult == 0（S_OK）    = header 正常读出，只是没有任何条目 → 空归档，未加密
                // 不能改用 GetArchiveProperty(kpidEncrypted) 判断：实测 7-Zip 26.05 对 header 加密包
                // 与空 zip 都返回 VT_EMPTY，属性本身区分不了这两种情况。
                bool headerEncryptedByOpen = openResult != 0;
                info.IsEncrypted = headerEncryptedByOpen;
                info.IsHeaderEncryption = headerEncryptedByOpen;
                info.SupportsQuickTest = false;
                return;
            }

            bool foundEncrypted = false;
            bool allEncrypted = true;
            ulong minSize = ulong.MaxValue;
            uint minIndex = 0;
            bool foundQuickTarget = false;
            long totalSize = 0;
            ulong totalEncryptedPacked = 0;
            bool allEncryptedStored = true;
            bool quickTargetStored = false;

            for (uint i = 0; i < fileCount; i++)
            {
                PropVariant enc = new();
                try
                {
                    archive.GetProperty(i, ItemPropId.Encrypted, ref enc);
                    bool encrypted = enc.VarType == VarEnum.VT_BOOL && enc.Bool;

                    if (encrypted)
                    {
                        foundEncrypted = true;
                        PropVariant size = new();
                        try
                        {
                            archive.GetProperty(i, ItemPropId.PackedSize, ref size);
                            ulong s = size.UInt64;
                            totalEncryptedPacked += s;
                            bool stored = IsStoredCoder(ReadMethodName(archive, i));
                            if (!stored)
                            {
                                allEncryptedStored = false;
                            }

                            if (s > 32 && s < minSize)
                            {
                                minSize = s;
                                minIndex = i;
                                foundQuickTarget = true;
                                quickTargetStored = stored;
                            }
                        }
                        finally
                        {
                            size.Clear();
                        }
                    }
                    else
                    {
                        allEncrypted = false;
                    }
                }
                finally
                {
                    enc.Clear();
                }

                // 累加解压后体积（kpidSize），供解压前磁盘预检。
                // header 加密包无密码打开时 fileCount==0，此循环不执行，TotalSize 留 0；
                // 解压时会用正确密码重开，届时才拿到真实体积。
                PropVariant itemSize = new();
                try
                {
                    archive.GetProperty(i, ItemPropId.Size, ref itemSize);
                    totalSize += (long)itemSize.UInt64;
                }
                finally
                {
                    itemSize.Clear();
                }
            }

            info.TotalSize = totalSize;
            info.IsEncrypted = foundEncrypted;

            // header 加密的真实信号是 Open 返回 S_FALSE（fileCount == 0 那一支已经处理）。
            // 这里仍读一次 archive 级属性作为兜底：个别 7-Zip 版本可能真的给出 VT_BOOL true，
            // 但实测 26.05 对 header 加密包返回的是 VT_EMPTY，所以它不能当唯一依据。
            bool headerEncrypted = false;
            PropVariant hdr = new();
            try
            {
                archive.GetArchiveProperty((uint)ItemPropId.Encrypted, ref hdr);
                headerEncrypted = hdr.VarType == VarEnum.VT_BOOL && hdr.Bool;
            }
            finally
            {
                hdr.Clear();
            }
            info.IsHeaderEncryption = headerEncrypted;

            // 仅当存在合格（压缩后 >32 字节）的加密文件时才建立快速测试目标：
            // 条件不成立时若还无条件赋值，minIndex 会停留在初值 0，
            // 一旦 0 号文件恰好未加密，密码测试将打到未加密文件上，
            // 任何错误密码都会被误判为正确（假阳性）——已实测复现并修复。
            // 索引数组一次算好挂在 Info 上，供每个密码测试复用（原先每个密码都新建数组）
            if (foundEncrypted && foundQuickTarget)
            {
                info.QuickTestFileIndices = [minIndex];
            }
            info.SupportsQuickTest = !allEncrypted && foundQuickTarget;

            // 判错代价诊断（仅用于慢速预警，不参与判定）
            info.FailurePathBytes = foundQuickTarget ? minSize : totalEncryptedPacked;
            info.FailureRequiresFullDecode = foundEncrypted && (foundQuickTarget ? quickTargetStored : allEncryptedStored);
        }

        /// <summary>读条目的编码链（如 <c>LZMA2:16 7zAES:19</c> / <c>Copy 7zAES:19</c>）；读不到返回 null</summary>
        private static string? ReadMethodName(IInArchive archive, uint index)
        {
            PropVariant value = new();
            try
            {
                if (archive.GetProperty(index, ItemPropId.Method, ref value) != 0)
                {
                    return null;
                }

                return value.VarType == VarEnum.VT_BSTR
                    ? Marshal.PtrToStringBSTR(value.pointerValue)
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                value.Clear();
            }
        }

        /// <summary>编码链是否「不压缩」：7z 的 Copy / zip 的 Store。读不到编码名时按 false（宁可不预警）</summary>
        private static bool IsStoredCoder(string? method) =>
            method is not null
            && (method.StartsWith("Copy", StringComparison.Ordinal)
                || method.StartsWith("Store", StringComparison.Ordinal));

        /// <summary>
        /// 测试密码是否正确
        /// </summary>
        /// <param name="password">要测试的密码</param>
        /// <param name="fileIndices">要测试的文件索引数组；为空则用 Info 上缓存的快速测试目标</param>
        /// <returns>true 表示密码正确，false 表示密码错误或发生错误</returns>
        public bool TestPassword(string password, uint[]? fileIndices = null)
        {
            lock (actionLock)
            {
                if (Info.IsHeaderEncryption)
                {
                    // header 加密压缩包：Open 阶段即验证密码。
                    // S_OK = header 解密成功（密码正确）；S_FALSE 或其它 = 密码错误/解析失败。
                    // 不能用 FileCount 判定——错误密码打开时拿不到 items，FileCount 可能是 0。
                    return _openResult == 0;
                }

                // 未显式指定时复用 Info 上预计算的索引（每次密码测试都新建数组纯属浪费）
                uint[]? indices = fileIndices is { Length: > 0 } ? fileIndices : Info.QuickTestFileIndices;

                uint numItems = indices is null ? 0xFFFFFFFF : (uint)indices.Length;

                var callback = new TestExtractCallback(password);
                try
                {
                    int hr = archive.Extract(indices, numItems, 1, callback); // 1 = test mode

                    if (hr != 0)
                    {
                        return false;
                    }

                    // 按"每个条目都成功"判定，而不是只看最后一次回调：
                    // 全量测试时前面条目失败、最后一条 OK，旧逻辑会误判为密码正确
                    return callback.AllOperationsOk;
                }
                finally
                {
                    callback.Cleanup();
                }
            }
        }
        /// <summary>
        /// 用找到的密码解压到 <paramref name="destination"/>。一律以密码新建上下文
        /// （header 加密包必须重开才能枚举条目，测密用的无密码实例不可复用）。
        /// <para>
        /// 安全落盘流程（v2）：目标路径逐层复核无重解析点 → 解到同级唯一 staging 目录
        /// （新建不覆盖、句柄级复核落盘路径、资源上限）→ 全部成功后再合并进目标目录；
        /// 任何一步失败都清理 staging，目标目录保持原样（覆盖模式下已合并的文件无法回滚）。
        /// 非空目标默认停手；写盘前做磁盘空间预检。解压失败不影响破解结果，由调用方据 Error 另行上报。
        /// </para>
        /// </summary>
        internal static ExtractOutcome Extract(
            string dllPath, string archivePath, string password, string destination, ExtractOptions options)
        {
            ExtractLimits limits = options.EffectiveLimits;
            string destFull = Path.GetFullPath(destination);
            string? stagingFull = null;

            try
            {
                using var context = new ArchiveContext(dllPath, archivePath, password);
                long totalSize = context.Info.TotalSize;

                // 目标路径（含祖先）不得含重解析点：GetFullPath 不解析 junction，前缀校验会被绕过
                if (SafeExtraction.FindReparsePointOnPath(destFull) is { } bad)
                {
                    return new ExtractOutcome(
                        destination, 0, 0, [], string.Format(Resources.ExtractReparsePoint, bad));
                }

                if (File.Exists(destFull))
                {
                    return new ExtractOutcome(destination, 0, 0, [], Resources.ExtractTargetNotEmpty);
                }

                bool nonEmpty = Directory.Exists(destFull)
                    && Directory.EnumerateFileSystemEntries(destFull).Any();
                if (nonEmpty && !options.Overwrite)
                {
                    return new ExtractOutcome(destination, 0, 0, [], Resources.ExtractTargetNotEmpty);
                }

                if (totalSize > limits.MaxTotalBytes)
                {
                    return new ExtractOutcome(
                        destination, 0, 0, [],
                        string.Format(Resources.ExtractLimitExceeded, "total-bytes"));
                }

                // 磁盘预检：解压后体积超出目标卷可用空间则不解压（破解结果仍为 Found）
                string? root = Path.GetPathRoot(destFull);
                if (root is not null)
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady && totalSize > drive.AvailableFreeSpace)
                    {
                        return new ExtractOutcome(destination, 0, 0, [], Resources.ExtractInsufficientSpace);
                    }
                }

                // staging 与目标同级（同卷，合并退化为改名），随机名避免与用户目录/并发实例相撞
                string parent = Path.GetDirectoryName(destFull) ?? root ?? destFull;
                SafeExtraction.EnsureDirectoryTree(root ?? parent, parent);
                string stagingName = "." + Path.GetFileName(destFull) + ".aptt-staging-" + Guid.NewGuid().ToString("N")[..12];
                stagingFull = Path.Combine(parent, stagingName);
                Directory.CreateDirectory(stagingFull);
                if (SafeExtraction.QueryReparsePoint(stagingFull) != ReparsePointState.NotReparsePoint)
                {
                    throw new ExtractionBlockedException($"staging directory is a reparse point or cannot be verified: {stagingFull}");
                }

                var callback = new ExtractToFileCallback(
                    context.archive, password, stagingFull, options.SkipUnsafeMembers, limits);
                try
                {
                    // 0 = 真实解压（非测密）；null + 0xFFFFFFFF = 全部成员
                    int hr = context.archive.Extract(null, 0xFFFFFFFF, 0, callback);
                    string? error = hr != 0
                        ? callback.Error ?? $"extract HRESULT 0x{hr:X8}"
                        : callback.Error;

                    if (error is null)
                    {
                        try
                        {
                            SafeExtraction.MergeStaging(stagingFull, destFull, options.Overwrite);
                        }
                        catch (Exception mergeError)
                        {
                            error = mergeError.Message;
                        }
                    }

                    return new ExtractOutcome(
                        destination, callback.FileCount, callback.TotalBytes, callback.Skipped, error);
                }
                finally
                {
                    callback.Cleanup();
                }
            }
            catch (Exception ex)
            {
                return new ExtractOutcome(destination, 0, 0, [], ex.Message);
            }
            finally
            {
                // 成功时 staging 里的文件已移走（只剩空目录树）；失败时整棵清掉
                SafeExtraction.TryDeleteDirectory(stagingFull);
            }
        }

        /// <summary>
        /// 清理资源
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            try
            {
                // 使用局部变量捕获_archive的值，避免编译器警告
                var archive = this.archive;
                if (archive != null)
                {
                    try
                    {
                        archive.Close();
                    }
                    catch
                    {
                        // 忽略关闭异常
                    }

                    // 源生成 COM 下没有 Marshal.ReleaseComObject 等价物：
                    // RCW 的引用计数由 ComWrappers 管理，最终由 GC 回收。
                    // Close() 已释放 7z 内部的原生资源，这里无需（也无法）手动减计数。
                }

                fileStream?.Dispose();
            }
            catch
            {
                // 忽略清理异常
            }
            finally
            {
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// 压缩包信息，包含压缩包的基本信息和检测结果
    /// </summary>
    public class ArchiveInfo
    {
        /// <summary>
        /// 压缩包格式对应的GUID
        /// </summary>
        public Guid Type { get; set; } = Guid.Empty;

        /// <summary>
        /// GUID对应的压缩包格式。未登记的 GUID 返回 "unknown"：
        /// <see cref="Type"/> 是公开可写属性，测试与未来扩展可能写入任意值，
        /// 直接索引字典会把一次「格式没认出来」升级成 KeyNotFoundException
        /// </summary>
        public string Format
        {
            get
            {
                return SevenZipFormats.GuidToName.TryGetValue(Type, out string? name) ? name : "unknown";
            }
        }

        /// <summary>
        /// 文件数量
        /// </summary>
        public uint FileCount { get; set; }

        /// <summary>
        /// 是否走快速测试路径：非全量加密 且 存在压缩后大于 32 字节的加密文件
        /// （密码校验仅针对最小加密文件，避开逐密码全量提取）
        /// </summary>
        public bool SupportsQuickTest { get; set; }

        /// <summary>
        /// 是否加密头部
        /// </summary>
        public bool IsHeaderEncryption { get; set; }

        /// <summary>
        /// 快速测试目标文件索引（最小的、压缩后大于 32 字节的加密文件）。
        /// 打开归档时算好一次，每个密码测试直接复用同一个数组，避免逐密码重复分配。
        /// 为空表示没有合格的快速测试目标（此时走全量测试）。
        /// </summary>
        public uint[]? QuickTestFileIndices { get; set; }

        /// <summary>
        /// 压缩包是否加密
        /// </summary>
        public bool IsEncrypted { get; set; }

        /// <summary>
        /// 归档签名（格式魔数）在（首个卷）文件中的起始偏移，由
        /// <see cref="ArchiveFormatDetector.DetectArchiveFormat"/> 扫描前置杂数据/SFX 后得到。
        /// 默认 0（与上游一致）；hashcat 导出层以 &lt; 0 判无效。共享 info 时仅在首次构造写入。
        /// </summary>
        public long SignatureOffset { get; set; }

        /// <summary>
        /// 解压后总体积（各成员 kpidSize 之和），供解压前磁盘预检。
        /// header 加密包无密码打开时为 0，需用正确密码重开后才有值。
        /// </summary>
        public long TotalSize { get; set; }

        /// <summary>
        /// 判错路径上单个错误密码需要解码的字节数（仅用于慢速预警，不参与判定）：
        /// 有快速测试目标时 = 目标压缩后大小；否则 = 全部加密数据的压缩后大小之和。
        /// </summary>
        public ulong FailurePathBytes { get; set; }

        /// <summary>
        /// 每个错误密码是否必须完整解码整份数据（仅用于慢速预警）：
        /// 7z 的 Copy / zip 的 Store 编码在密文里没有任何可校验结构，只能解到文件尾靠 CRC 判错；
        /// LZMA/LZMA2 等压缩流有内部结构，首块即失败。
        /// </summary>
        public bool FailureRequiresFullDecode { get; set; }

    }
}
