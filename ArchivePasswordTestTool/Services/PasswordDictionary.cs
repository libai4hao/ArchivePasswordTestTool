using System.Text;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 单个字典文件的探测结果。多字典模式下每份文件独立探测编码，
    /// 避免 GBK 与 UTF-8 混用时整份字典被按错误编码解读。
    /// </summary>
    public sealed record DictionarySource(string Path, Encoding Encoding, int AddedPasswordCount);

    /// <summary>
    /// 线程安全、单趟读取、构造期去重的密码字典（支持多个文件）。
    /// 设计要点：
    /// - 多个文件按传入顺序依次读取：前一个文件的密码先进入队列，全局去重；
    /// - 消费按游标推进：Reset 可把队列恢复到起点，供批量处理多个压缩包时复用；
    ///   因此密码集合在整个批量期间常驻内存（多包复用的必要代价）；
    /// - 文件序服务：重复行仅在首次出现处被服务一次；
    /// - 多线程安全：Pop 在同一把锁内推进游标。
    /// Count 供 Parallel.For(0, Count) 迭代计划使用：迭代数与实际可服务数精确相等。
    /// 消费方：Runner（进程内并行模式）与 MultiProcess（master 分发）。
    /// </summary>
    public sealed class PasswordDictionary : IDisposable
    {
        private readonly Lock SyncRoot = new();

        // 去重后的密码（文件序），整个生命周期保留，供 Reset 复用。
        // 用 List<string?> 而不是 List<string>：没有在线密码时 Pending 直接指向它，
        // 不必每处理一个压缩包就整表复制一份（14M 行字典 × N 个包 = N 次几十 MB 的复制）
        private readonly List<string?> Passwords;

        // 当前一轮的待测序列（在线密码可能插在最前），消费时按 Cursor 推进；
        // 无在线密码时与 Passwords 是同一个实例（只读）。
        // volatile：Pop 在锁外读快照，Reset 在锁内换实例，需要保证读到的是完整引用
        private volatile List<string?> Pending = [];

        // 已消费数。Pop 用 Interlocked 推进（热路径，32 线程争锁的开销比 KDF 更稳）；
        // Reset / Dispose / PopBatch 都在锁内改写或原子推进
        private int Cursor;

        /// <summary>当前一轮的唯一密码数（含在线密码），Reset 后更新</summary>
        public int Count { get; private set; }

        /// <summary>字典文件路径（按传入顺序）</summary>
        public IReadOnlyList<string> Paths { get; }

        /// <summary>展示用文本：单字典为原路径，多字典用 " + " 连接</summary>
        public string DisplayPath => string.Join(" + ", Paths);

        /// <summary>每份字典文件的编码探测结果与新增密码数</summary>
        public IReadOnlyList<DictionarySource> Sources { get; }

        /// <summary>首个字典的编码（保留给单字典调用方；多字典请查看 <see cref="Sources"/>）</summary>
        public Encoding Encoding => Sources[0].Encoding;

        /// <summary>构造期去重后的文件密码数（不含在线密码），供快照适配器计量</summary>
        public int WordCount => Passwords.Count;

        private string? contentFingerprint;
        private bool contentFingerprintComputed;

        /// <summary>
        /// 字典集合内容指纹（流式内容 SHA-256，见 <see cref="ResumePlan.ContentFingerprint"/>）。
        /// 惰性计算并缓存：只有写账本/续跑校验时才需要，普通运行不额外读一遍字典。
        /// </summary>
        public string? ContentFingerprint => GetContentFingerprint();

        /// <summary>带进度回调的字典内容指纹：首次计算时通过回调报告累计已哈希字节数</summary>
        public string? GetContentFingerprint(Action<long>? progress = null)
        {
            if (!contentFingerprintComputed)
            {
                contentFingerprint = ResumePlan.ContentFingerprint(Paths, progress);
                contentFingerprintComputed = true;
            }
            return contentFingerprint;
        }

        /// <summary>
        /// 只读枚举文件密码（构造后内容不变，Reset 只换 Pending 不动 Passwords）。
        /// 供规则变换（wordlist-rules）复用同一份内存词表，避免二次加载大字典（v3 M1）。
        /// </summary>
        public IEnumerable<string> EnumerateWords()
        {
            foreach (string? word in Passwords)
            {
                if (word is not null)
                {
                    yield return word;
                }
            }
        }

        /// <summary>单个字典（保留旧调用方式）</summary>
        public PasswordDictionary(string dictionaryPath)
            : this([dictionaryPath])
        {
        }

        /// <summary>单个字典 + 在线密码（保留旧调用方式）</summary>
        public PasswordDictionary(string dictionaryPath, string? onlinePassword)
            : this([dictionaryPath], onlinePassword)
        {
        }

        /// <summary>多个字典，按传入顺序合并去重</summary>
        public PasswordDictionary(IReadOnlyList<string> dictionaryPaths)
            : this(dictionaryPaths, onlinePassword: null)
        {
        }

        /// <summary>
        /// 构造字典。多个文件按传入顺序读取并全局去重；
        /// onlinePassword 为在线服务按压缩包哈希下发的共享密码（可为 null）：
        /// 置于当前一轮待测序列头部，保证被最先测试，且与文件内重复时只测一次。
        /// </summary>
        public PasswordDictionary(IReadOnlyList<string> dictionaryPaths, string? onlinePassword)
        {
            if (dictionaryPaths.Count == 0)
            {
                throw new ArgumentException("At least one dictionary path is required.", nameof(dictionaryPaths));
            }

            Paths = dictionaryPaths.ToArray();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var passwords = new List<string?>();
            var sources = new List<DictionarySource>(dictionaryPaths.Count);

            foreach (string path in Paths)
            {
                // 编码自适应按文件进行：GBK 密码本（简中 Windows 记事本另存的默认结果）
                // 整份读成乱码时，密码就在字典里也必然报"未找到"
                Encoding encoding = DictionaryEncoding.Detect(path);

                int before = passwords.Count;
                foreach (string line in File.ReadLines(path, encoding))
                {
                    if (seen.Add(line))
                    {
                        passwords.Add(line);
                    }
                }

                sources.Add(new DictionarySource(path, encoding, passwords.Count - before));
            }

            Passwords = passwords;
            Sources = sources;

            Reset(onlinePassword);
        }

        /// <summary>
        /// 重置到队列起点，供下一个压缩包复用同一批密码。
        /// onlinePassword 为 null 时不插入在线密码；非空时置于最前，
        /// 并从文件密码中移除同值项（保证一轮内每个密码只测一次）。
        /// </summary>
        public void Reset(string? onlinePassword = null)
        {
            lock (SyncRoot)
            {
                // 没有在线密码（绝大多数情况）：直接沿用同一份序列，只重置游标。
                // 旧实现每次都新建 List 并逐条复制，批量处理 N 个包就复制 N 次整表
                if (string.IsNullOrEmpty(onlinePassword))
                {
                    Pending = Passwords;
                    Interlocked.Exchange(ref Cursor, 0);
                    Count = Passwords.Count;
                    return;
                }

                var pending = new List<string?>(Passwords.Count + 1)
                {
                    onlinePassword,
                };

                foreach (string? password in Passwords)
                {
                    if (!string.Equals(password, onlinePassword, StringComparison.Ordinal))
                    {
                        pending.Add(password);
                    }
                }

                Pending = pending;
                Interlocked.Exchange(ref Cursor, 0);
                Count = pending.Count;
            }
        }

        /// <summary>
        /// 线程安全地批量取出密码（GPU 的 stdin 喂词路径）。
        /// 返回实际取出的数量；字典耗尽返回 0。
        /// </summary>
        public int PopBatch(int maxCount, List<string> destination)
        {
            lock (SyncRoot)
            {
                int count = Math.Max(0, Math.Min(maxCount, Pending.Count - Cursor));

                for (int i = 0; i < count; i++)
                {
                    destination.Add(Pending[Cursor + i]!);
                }

                // 与 Pop 共用同一游标：两处都走原子推进，混用时才不会丢计数
                Interlocked.Add(ref Cursor, count);

                return count;
            }
        }

        /// <summary>
        /// 找到某个密码来自哪份字典文件（只在命中后调用）。
        /// 逐份按各自编码流式查找、命中即停；读不到/找不到返回 false。
        /// 用途是字典命中率统计：合并后的队列丢失了「这条来自哪个文件」的信息，
        /// 只有回溯文件才能把功劳记到正确的字典上。
        /// </summary>
        public bool TryLocateSource(string password, out string? sourcePath)
        {
            foreach (DictionarySource source in Sources)
            {
                try
                {
                    foreach (string line in File.ReadLines(source.Path, source.Encoding))
                    {
                        if (string.Equals(line, password, StringComparison.Ordinal))
                        {
                            sourcePath = source.Path;
                            return true;
                        }
                    }
                }
                catch (Exception)
                {
                    // 单份字典读不了不影响其余字典的归属判断
                }
            }

            sourcePath = null;
            return false;
        }

        /// <summary>归属回溯的缓存条目上限：批量任务里同一个密码往往命中很多包</summary>
        private const int SourceCacheLimit = 4096;

        private readonly Dictionary<string, string?> sourceCache = new(StringComparer.Ordinal);

        /// <summary>
        /// 带缓存的归属回溯：同一密码第二次出现时不再重读字典。
        /// 批量场景（一批包共用同一个密码）下把「每包一次全量扫描」降为「每密码一次」。
        /// </summary>
        public bool TryLocateSourceCached(string password, out string? sourcePath)
        {
            if (sourceCache.TryGetValue(password, out sourcePath))
            {
                return sourcePath is not null;
            }

            bool found = TryLocateSource(password, out sourcePath);
            if (sourceCache.Count < SourceCacheLimit)
            {
                sourceCache[password] = sourcePath;
            }

            return found;
        }

        /// <summary>
        /// 线程安全地取出下一个密码；字典耗尽时返回 null（防御性兜底，正常迭代数等于 Count）
        /// </summary>
        public string? Pop()
        {
            // 一次原子取号，不取锁：进程内并行模式下每测一个密码都要 Pop 一次，
            // 32 线程挤同一把锁纯属白烧。序列引用只会在批处理边界（Reset/Dispose）变，
            // 期间 Pending.Count 不变，超界返回 null 即可
            List<string?> pending = Pending;
            int index = Interlocked.Increment(ref Cursor) - 1;

            return (uint)index < (uint)pending.Count ? pending[index] : null;
        }

        public void Dispose()
        {
            lock (SyncRoot)
            {
                // Pending 可能和 Passwords 是同一个实例：此时清 Pending 就等于清空密码表
                if (ReferenceEquals(Pending, Passwords))
                {
                    Passwords.Clear();
                }
                else
                {
                    Pending.Clear();
                }

                Interlocked.Exchange(ref Cursor, 0);
                Count = 0;
            }
        }
    }
}
