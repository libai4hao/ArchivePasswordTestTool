using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ArchivePasswordTestTool.Properties;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 压缩包源流标记：同时具备 IInStream(COM) 与 IDisposable 能力。
    /// 受 ComImport 接口派生限制无法用单个托管接口同时继承两者，
    /// 调用需要 IInStream 参数处需显式转型。
    /// </summary>
    internal interface IArchiveSourceStream : IDisposable
    {
    }

    /// <summary>
    /// 文件流包装器，实现 IInStream 接口
    /// <para>
    /// [GeneratedComClass] 是 Native AOT 的前提：运行时 CCW（[ComVisible]+[ClassInterface]）
    /// 依赖内置 COM 封送，AOT 下直接报 "COM Interop requires ComWrapper instance registered
    /// for marshalling"。源生成版本编译期产出 CCW stub，AOT 可用。
    /// </para>
    /// <para>
    /// 也不需要 GCHandle 手动固定：CCW 存活期间 ComWrappers 持有托管对象的强引用。
    /// </para>
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class FileInStream : IInStream, IArchiveSourceStream
    {
        // APTT_TRACE=1 时输出 COM 回调跟踪到 stderr（仅诊断用）
        internal static readonly bool TraceEnabled = Environment.GetEnvironmentVariable("APTT_TRACE") == "1";

        internal static void ComTrace(string message)
        {
            if (TraceEnabled)
            {
                Console.Error.WriteLine($"[TRACE:{Environment.CurrentManagedThreadId:00}] {message}");
            }
        }

        private readonly Stream _stream;

        public FileInStream(string filePath)
        {
            _stream = File.OpenRead(filePath);
        }

        public int Read(byte* data, uint size, uint* processedSize)
        {
            ComTrace($"FileInStream.Read size={size}");

            // native 缓冲区由调用方保证至少可写 size 字节
            int request = size > int.MaxValue ? int.MaxValue : (int)size;
            int read = 0;

            if (request > 0 && data is not null)
            {
                read = _stream.Read(new Span<byte>(data, request));
            }

            // 必须回写实际读取字节数，否则 7z 内部会读到未初始化的栈值导致内存越界
            if (processedSize is not null)
            {
                *processedSize = (uint)read;
            }

            return 0; // S_OK
        }

        public int Seek(long offset, uint seekOrigin, ulong* newPosition)
        {
            ComTrace($"FileInStream.Seek offset={offset} origin={seekOrigin}");

            SeekOrigin origin = (SeekOrigin)seekOrigin;
            long position = _stream.Seek(offset, origin);

            if (newPosition is not null)
            {
                *newPosition = (ulong)position;
            }

            return 0; // S_OK
        }

        public void Dispose()
        {
            _stream?.Dispose();
        }
    }

    /// <summary>
    /// 多分卷连续流包装器：把 name.ext.001/.002/... 拼成单个虚拟 IInStream。
    /// 7-Zip 对 .7z/.zip 分卷的链接逻辑位于 UI 层（7z.exe 的 OpenArchive.cpp，拼装后递归打开内部归档），
    /// 不在 7z.dll 内，因此直接调用 IInArchive.Open 时必须由调用方自行拼接分卷流。
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class MultiVolumeInStream : IInStream, IArchiveSourceStream
    {
        private readonly FileStream[] _streams;
        private readonly long[] _starts;    // 每个分卷在虚拟流中的起始偏移
        private readonly long _total;
        private long _position;
        private bool _disposed;

        public MultiVolumeInStream(IReadOnlyList<string> paths)
        {
            _streams = new FileStream[paths.Count];
            _starts = new long[paths.Count];

            long pos = 0;
            for (int i = 0; i < paths.Count; i++)
            {
                _starts[i] = pos;
                _streams[i] = File.OpenRead(paths[i]);
                pos += _streams[i].Length;
            }

            _total = pos;
        }

        private int FindVolume(long pos)
        {
            for (int i = _streams.Length - 1; i >= 0; i--)
            {
                if (pos >= _starts[i])
                {
                    return i;
                }
            }

            return -1;
        }

        public int Read(byte* data, uint size, uint* processedSize)
        {
            FileInStream.ComTrace($"MultiVolumeInStream.Read size={size} pos={_position}");

            int totalRead = 0;
            int request = size > int.MaxValue ? int.MaxValue : (int)size;

            while (totalRead < request && data is not null)
            {
                int vol = FindVolume(_position);

                if (vol < 0)
                {
                    break; // 已到流末尾
                }

                long within = _position - _starts[vol];
                long avail = _streams[vol].Length - within;

                if (avail <= 0)
                {
                    // 该卷已读完。最后一卷读到尽头就是整个虚拟流的 EOF：
                    // 此时必须立刻返回 totalRead（0 也合法），让 7z 看到"读完了"。
                    // 这里千万不能再 continue —— FindVolume 仍会返回同一卷、_position 也不再前进，
                    // 于是 totalRead < request 恒成立，只要请求大于剩余字节就会原地死循环。
                    if (vol >= _streams.Length - 1)
                    {
                        break;
                    }

                    _position = _starts[vol + 1];
                    continue;
                }

                int chunk = (int)Math.Min(avail, request - totalRead);
                _streams[vol].Seek(within, SeekOrigin.Begin);

                // 直接写进 native 缓冲区，省掉一次 ArrayPool 租借 + Marshal.Copy
                var span = new Span<byte>(data + totalRead, chunk);
                int read = _streams[vol].Read(span);

                if (read <= 0)
                {
                    break;
                }

                _position += read;
                totalRead += read;

                if (read < chunk)
                {
                    break; // 部分读取（可能到分卷文件末尾）
                }
            }

            // 必须回写实际读取字节数，否则 7z 内部会当作错误处理
            if (processedSize is not null)
            {
                *processedSize = (uint)totalRead;
            }

            return 0; // S_OK
        }

        public int Seek(long offset, uint seekOrigin, ulong* newPosition)
        {
            // STREAM_SEEK_SET=0 / STREAM_SEEK_CUR=1 / STREAM_SEEK_END=2，与 .NET SeekOrigin 数值一致
            long target = seekOrigin switch
            {
                0 => offset,
                1 => _position + offset,
                2 => _total + offset,
                _ => throw new InvalidOperationException($"未知的 seekOrigin: {seekOrigin}")
            };

            _position = Math.Clamp(target, 0, _total);

            if (newPosition is not null)
            {
                *newPosition = (ulong)_position;
            }

            return 0; // S_OK
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var stream in _streams)
            {
                stream.Dispose();
            }
        }
    }

    [GeneratedComClass]
    internal sealed unsafe partial class DummyOutStream : ISequentialOutStream, IDisposable
    {
        public int Write(byte* data, uint size, uint* processedSize)
        {
            FileInStream.ComTrace($"DummyOutStream.Write size={size}");

            if (processedSize is not null)
            {
                *processedSize = size;
            }

            return 0; // S_OK
        }

        public void Dispose()
        {
        }
    }
    /// <summary>
    /// 简单的提取回调，用于测试模式
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class TestExtractCallback : IArchiveExtractCallback, ICryptoGetTextPassword
    {
        private readonly string _password;
        private OperationResult _lastOperationResult;
        private bool _allOperationsOk;
        private bool _anyOperationReported;
        private readonly List<DummyOutStream> _outStreams;

        public TestExtractCallback(string password)
        {
            _password = password;
            _lastOperationResult = OperationResult.OK;
            _allOperationsOk = true;
            _anyOperationReported = false;
            _outStreams = [];
        }

        public OperationResult LastOperationResult => _lastOperationResult;

        /// <summary>
        /// 是否每个条目都报告 kOK。密码错误时 7-Zip 报的码并不只有 DataError/CRCError
        /// （WinZip AES / ZipCrypto 实测报 kOpenError=9），所以判定口径只能是"任何非 kOK 都算失败"；
        /// 同时要求至少收到一次回调，避免一个条目都没测就空跑通过。
        /// </summary>
        public bool AllOperationsOk => _anyOperationReported && _allOperationsOk;

        public int SetTotal(ulong total)
        {
            FileInStream.ComTrace($"TestExtractCallback.SetTotal total={total}");
            return 0; // S_OK
        }

        public int SetCompleted(ulong* completeValue)
        {
            FileInStream.ComTrace($"TestExtractCallback.SetCompleted value={(completeValue is null ? 0 : *completeValue)}");
            return 0; // S_OK
        }

        public int GetStream(uint index, out ISequentialOutStream? outStream, AskMode askExtractMode)
        {
            FileInStream.ComTrace($"TestExtractCallback.GetStream index={index} mode={askExtractMode}");

            // Skip 模式直接跳过
            if (askExtractMode == AskMode.Skip)
            {
                outStream = null;
                return 0;
            }

            // Extract 和 Test 都需要流
            var dummyStream = new DummyOutStream();
            _outStreams.Add(dummyStream);
            outStream = dummyStream;
            return 0;
        }

        public int PrepareOperation(AskMode askExtractMode)
        {
            FileInStream.ComTrace($"TestExtractCallback.PrepareOperation mode={askExtractMode}");
            return 0; // S_OK
        }

        public int SetOperationResult(OperationResult operationResult)
        {
            FileInStream.ComTrace($"TestExtractCallback.SetOperationResult result={operationResult}");
            _lastOperationResult = operationResult;
            _anyOperationReported = true;

            // 密码错误时 7-Zip 报的码可能是 DataError/CRCError，也可能是 kOpenError(9) 等，
            // 因此只认"全部为 kOK"，不做枚举白名单，否则会把错误密码误判为正确
            _allOperationsOk &= operationResult == OperationResult.OK;

            return 0; // S_OK
        }

        public int CryptoGetTextPassword(out string password)
        {
            password = _password;
            return 0;
        }

        public void Cleanup()
        {
            foreach (var stream in _outStreams)
            {
                stream.Dispose();
            }
            _outStreams.Clear();
        }
    }

    /// <summary>
    /// 支持密码与多分卷的打开回调。
    /// 分卷压缩包的 7z 流头部引用的尾头部在最后一个分卷中，
    /// 7-Zip 必须通过 IArchiveOpenVolumeCallback 把全部分卷链接成连续虚拟流才能解析。
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class PasswordOpenCallback : IArchiveOpenCallback, ICryptoGetTextPassword, IArchiveOpenVolumeCallback
    {
        private readonly string _password;
        private readonly string _archivePath;

        public PasswordOpenCallback(string? password, string archivePath)
        {
            _password = password ?? string.Empty;
            _archivePath = archivePath;
        }

        public int SetTotal(ulong* files, ulong* bytes)
        {
            FileInStream.ComTrace("PasswordOpenCallback.SetTotal");
            return 0; // S_OK
        }

        public int SetCompleted(ulong* files, ulong* bytes)
        {
            FileInStream.ComTrace("PasswordOpenCallback.SetCompleted");
            return 0; // S_OK
        }

        public int CryptoGetTextPassword(out string password)
        {
            FileInStream.ComTrace("PasswordOpenCallback.CryptoGetTextPassword");
            password = _password;
            return 0; // S_OK
        }

        // ---------- IArchiveOpenVolumeCallback ----------

        public int GetProperty(uint propID, ref PropVariant value)
        {
            // 7-Zip 请求 kpidName 获取当前分卷的文件名，
            // 用于推导后续分卷名（如 secret_split.7z.001 → secret_split.7z.002）
            if (propID == (uint)ItemPropId.Name)
            {
                // 所有权交给 7-Zip：它读完会用 PropVariantClear 释放 BSTR（VT_BSTR 走 VariantClear）。
                // 这里不能自己 SysFreeString，否则调用方随后清理就是二次释放
                value.vt = (ushort)VarEnum.VT_BSTR;
                value.pointerValue = Marshal.StringToBSTR(Path.GetFileName(_archivePath));
            }
            else
            {
                value.vt = 0; // VT_EMPTY
            }

            return 0; // S_OK
        }

        public int GetStream([MarshalAs(UnmanagedType.LPWStr)] string name, out IInStream? inStream)
        {
            FileInStream.ComTrace($"PasswordOpenCallback.GetStream {name}");
            inStream = null;

            // 7-Zip 传入的是分卷文件名（相对名），按第一个分卷所在目录解析
            string path = name;
            if (!Path.IsPathRooted(path))
            {
                string? dir = Path.GetDirectoryName(_archivePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    path = Path.Combine(dir, name);
                }
            }

            if (!File.Exists(path))
            {
                return 1; // S_FALSE：分卷缺失，按 7-Zip 约定返回 S_FALSE
            }

            inStream = new FileInStream(path);
            return 0; // S_OK
        }
    }

    /// <summary>
    /// 真实落盘的输出流：把 7z 解出的数据写进 FileStream。
    /// 与测密用的 <see cref="DummyOutStream"/> 分开——后者在热路径上只回写 processedSize，绝不写盘。
    /// 文件句柄由调用方（<see cref="ExtractToFileCallback"/>）经 <see cref="SafeExtraction.CreateNewFile"/> 打开，
    /// 这里只负责写入并在出错时带回原因（COM 回调里不能抛托管异常）。
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class FileOutStream : ISequentialOutStream, IDisposable
    {
        private readonly FileStream _stream;
        private long _written;

        public FileOutStream(FileStream stream)
        {
            _stream = stream;
        }

        /// <summary>累计写入字节数（用于资源上限与实际体积统计）</summary>
        public long WrittenBytes => _written;

        /// <summary>写入失败原因（磁盘写满、超限等）；非空即表示该文件不可信</summary>
        public string? Error { get; private set; }

        public int Write(byte* data, uint size, uint* processedSize)
        {
            int request = size > int.MaxValue ? int.MaxValue : (int)size;
            int written = 0;

            try
            {
                if (request > 0 && data is not null)
                {
                    _stream.Write(new ReadOnlySpan<byte>(data, request));
                    written = request;
                    _written += written;
                }
            }
            catch (Exception ex)
            {
                // 不能让异常穿过 COM 边界；回失败 HRESULT 并记下原因，7z 会中止本次解压
                Error ??= ex.Message;
                if (processedSize is not null)
                {
                    *processedSize = (uint)written;
                }

                return unchecked((int)0x80004005);
            }

            if (processedSize is not null)
            {
                *processedSize = (uint)written;
            }

            return 0; // S_OK
        }

        public void Dispose() => _stream.Dispose();
    }

    /// <summary>
    /// 解压到文件的回调（独立于测密回调 <see cref="TestExtractCallback"/>）。
    /// 持有 <see cref="IInArchive"/> 引用以便在 GetStream 里按 index 查 kpidPath / kpidIsFolder。
    /// 所有路径都落在 <see cref="_destRoot"/>（唯一 staging 目录）内，经
    /// <see cref="MemberPathGuard"/> 校验后再用 <see cref="SafeExtraction"/> 建目录 / 新建文件；
    /// 链接/重解析点成员直接按非法成员处理，资源上限（文件数/单文件/总字节/深度/路径长度）超限即失败。
    /// 每个成员在 <see cref="SetOperationResult"/> 结束时立刻释放句柄，不再攒到整包结束。
    /// 仅在主进程的真实解压（testMode=0）中使用。
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class ExtractToFileCallback : IArchiveExtractCallback, ICryptoGetTextPassword
    {
        private const uint FileAttributeReparsePoint = 0x400;

        private readonly IInArchive _archive;
        private readonly string _password;
        private readonly string _destRoot;
        private readonly bool _skipUnsafe;
        private readonly ExtractLimits _limits;

        private FileOutStream? _currentStream;
        private string? _currentTarget;
        private bool _currentIsFolder;
        private bool _currentSkipped;
        private long _declaredTotal;

        public int FileCount;
        public long TotalBytes;
        public readonly List<string> Skipped = [];
        public string? Error;

        public ExtractToFileCallback(
            IInArchive archive, string password, string destRoot, bool skipUnsafe, ExtractLimits? limits = null)
        {
            _archive = archive;
            _password = password;
            _destRoot = destRoot;
            _skipUnsafe = skipUnsafe;
            _limits = limits ?? new ExtractLimits();
        }

        public int SetTotal(ulong total) => 0;

        public int SetCompleted(ulong* completeValue) => 0;

        public int GetStream(uint index, out ISequentialOutStream? outStream, AskMode askExtractMode)
        {
            outStream = null;
            DisposeCurrentStream();
            _currentTarget = null;
            _currentIsFolder = false;
            _currentSkipped = false;

            if (askExtractMode == AskMode.Skip)
            {
                return 0;
            }

            // anti-item（solid 包里的删除标记）不落盘
            if (GetItemBool(index, ItemPropId.IsAnti))
            {
                _currentSkipped = true;
                return 0;
            }

            // 链接/重解析点成员（symlink/junction）：按非法成员处理，绝不创建链接、绝不跟随
            string name = GetItemString(index, ItemPropId.Path);
            if ((GetItemUInt32(index, ItemPropId.Attributes) & FileAttributeReparsePoint) != 0)
            {
                return RejectMember(name, $"link/reparse member: {name}");
            }

            bool isFolder = GetItemBool(index, ItemPropId.IsFolder);

            if (!MemberPathGuard.TryResolve(name, _destRoot, out string target))
            {
                return RejectMember(name, $"unsafe member path: {name}");
            }

            // 深度 / 路径长度上限：畸形嵌套或超长路径会让清理与合并失控
            string relative = Path.GetRelativePath(_destRoot, target);
            int depth = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;
            if (depth > _limits.MaxDepth || target.Length > _limits.MaxPathLength)
            {
                return RejectMember(name, $"member exceeds path limits: {name}");
            }

            if (isFolder)
            {
                try
                {
                    SafeExtraction.EnsureDirectoryTree(_destRoot, target);
                }
                catch (Exception ex)
                {
                    return Fail(ex.Message);
                }

                _currentIsFolder = true;
                return 0; // 目录无需输出流
            }

            if (FileCount + 1 > _limits.MaxFiles)
            {
                return Fail(Resources.ExtractLimitExceeded is { } limit
                    ? string.Format(limit, "files")
                    : "extract limit exceeded: files");
            }

            ulong itemSize = GetItemUInt64(index, ItemPropId.Size);
            if (itemSize > (ulong)_limits.MaxSingleFileBytes)
            {
                return Fail(string.Format(Resources.ExtractLimitExceeded, "single-file-bytes"));
            }

            // 声明大小累加（防溢出：先比余量再相加）
            long remaining = _limits.MaxTotalBytes - _declaredTotal;
            if (itemSize > (ulong)Math.Max(0, remaining))
            {
                return Fail(string.Format(Resources.ExtractLimitExceeded, "total-bytes"));
            }

            _declaredTotal += (long)itemSize;

            try
            {
                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    SafeExtraction.EnsureDirectoryTree(_destRoot, parent);
                }

                // CREATE_NEW + FILE_FLAG_OPEN_REPARSE_POINT + 句柄级复核：不覆盖、不跟随链接
                FileStream file = SafeExtraction.CreateNewFile(target, _destRoot);
                _currentStream = new FileOutStream(file);
                outStream = _currentStream;
                _currentTarget = target;
                return 0;
            }
            catch (Exception ex)
            {
                DisposeCurrentStream();
                return Fail(ex.Message);
            }
        }

        public int PrepareOperation(AskMode askExtractMode) => 0;

        public int SetOperationResult(OperationResult operationResult)
        {
            // 关键修复：每个成员结束立即释放句柄（旧实现攒到整包结束，多文件归档会同时占 N 个句柄）
            FileOutStream? stream = _currentStream;
            _currentStream = null;
            long written = stream?.WrittenBytes ?? 0;
            string? streamError = stream?.Error;
            try
            {
                stream?.Dispose();
            }
            catch (Exception ex)
            {
                streamError ??= ex.Message;
            }

            if (_currentSkipped)
            {
                return 0;
            }

            if (streamError is not null)
            {
                return Fail(streamError);
            }

            if (operationResult != OperationResult.OK)
            {
                return Fail($"extract failed (operation result {operationResult})");
            }

            if (!_currentIsFolder && _currentTarget is not null)
            {
                // 实际写出字节也要受总上限约束（归档声明大小可能撒谎）
                if (written > _limits.MaxTotalBytes - TotalBytes)
                {
                    return Fail(string.Format(Resources.ExtractLimitExceeded, "total-bytes"));
                }

                FileCount++;
                TotalBytes += written;
                _currentTarget = null;
            }

            return 0;
        }

        public int CryptoGetTextPassword(out string password)
        {
            password = _password;
            return 0;
        }

        public void Cleanup()
        {
            DisposeCurrentStream();
        }

        /// <summary>非法成员：按 -StrictMembers 决定跳过该成员还是整包失败</summary>
        private int RejectMember(string name, string reason)
        {
            Skipped.Add(name);
            _currentSkipped = true;
            if (!_skipUnsafe)
            {
                Error ??= reason;
            }

            return 0; // outStream=null → 7z 跳过该成员
        }

        private int Fail(string message)
        {
            Error ??= message;
            _currentSkipped = true;
            return unchecked((int)0x80004005);
        }

        private void DisposeCurrentStream()
        {
            _currentStream?.Dispose();
            _currentStream = null;
        }

        private string GetItemString(uint index, ItemPropId prop)
        {
            PropVariant value = new();
            try
            {
                _archive.GetProperty(index, prop, ref value);
                return value.VarType == VarEnum.VT_BSTR
                    ? Marshal.PtrToStringBSTR(value.pointerValue) ?? string.Empty
                    : string.Empty;
            }
            finally
            {
                value.Clear();
            }
        }

        private bool GetItemBool(uint index, ItemPropId prop)
        {
            PropVariant value = new();
            try
            {
                _archive.GetProperty(index, prop, ref value);
                return value.Bool;
            }
            finally
            {
                value.Clear();
            }
        }

        private uint GetItemUInt32(uint index, ItemPropId prop)
        {
            return (uint)GetItemUInt64(index, prop);
        }

        private ulong GetItemUInt64(uint index, ItemPropId prop)
        {
            PropVariant value = new();
            try
            {
                _archive.GetProperty(index, prop, ref value);
                return value.UInt64;
            }
            finally
            {
                value.Clear();
            }
        }
    }
}
