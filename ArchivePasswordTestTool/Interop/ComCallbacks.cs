using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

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
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class FileOutStream : ISequentialOutStream, IDisposable
    {
        private readonly FileStream _stream;

        public FileOutStream(string path)
        {
            _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        public int Write(byte* data, uint size, uint* processedSize)
        {
            int request = size > int.MaxValue ? int.MaxValue : (int)size;
            int written = 0;

            if (request > 0 && data is not null)
            {
                _stream.Write(new ReadOnlySpan<byte>(data, request));
                written = request;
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
    /// 持有 <see cref="IInArchive"/> 引用以便在 GetStream 里按 index 查 kpidPath / kpidIsFolder，
    /// 经 <see cref="MemberPathGuard"/> 校验后建目录或 <see cref="FileOutStream"/>。
    /// 仅在主进程的真实解压（testMode=0）中使用。
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class ExtractToFileCallback : IArchiveExtractCallback, ICryptoGetTextPassword
    {
        private readonly IInArchive _archive;
        private readonly string _password;
        private readonly string _destRoot;
        private readonly bool _skipUnsafe;
        private readonly List<FileOutStream> _streams = [];

        private string? _currentTarget;
        private bool _currentIsFolder;
        private bool _currentSkipped;

        public int FileCount;
        public long TotalBytes;
        public readonly List<string> Skipped = [];
        public string? Error;

        public ExtractToFileCallback(IInArchive archive, string password, string destRoot, bool skipUnsafe)
        {
            _archive = archive;
            _password = password;
            _destRoot = destRoot;
            _skipUnsafe = skipUnsafe;
        }

        public int SetTotal(ulong total) => 0;

        public int SetCompleted(ulong* completeValue) => 0;

        public int GetStream(uint index, out ISequentialOutStream? outStream, AskMode askExtractMode)
        {
            outStream = null;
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

            string name = GetItemString(index, ItemPropId.Path);
            bool isFolder = GetItemBool(index, ItemPropId.IsFolder);

            if (!MemberPathGuard.TryResolve(name, _destRoot, out string target))
            {
                Skipped.Add(name);
                _currentSkipped = true;
                if (!_skipUnsafe)
                {
                    Error ??= $"unsafe member path: {name}";
                }
                return 0; // outStream=null → 7z 跳过该成员
            }

            if (isFolder)
            {
                Directory.CreateDirectory(target);
                _currentIsFolder = true;
                return 0; // 目录无需输出流
            }

            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            var fileStream = new FileOutStream(target);
            _streams.Add(fileStream);
            outStream = fileStream;
            _currentTarget = target;
            return 0;
        }

        public int PrepareOperation(AskMode askExtractMode) => 0;

        public int SetOperationResult(OperationResult operationResult)
        {
            if (_currentSkipped)
            {
                return 0;
            }

            if (operationResult != OperationResult.OK)
            {
                Error ??= $"extract failed (operation result {operationResult})";
                return 0;
            }

            if (!_currentIsFolder && _currentTarget is not null)
            {
                FileCount++;
                try
                {
                    TotalBytes += new FileInfo(_currentTarget).Length;
                }
                catch (IOException)
                {
                    // 文件刚写完即被占用等极端情况：体积统计略偏差不影响解压正确性
                }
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
            foreach (var stream in _streams)
            {
                stream.Dispose();
            }
            _streams.Clear();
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
    }
}
