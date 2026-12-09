namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 包装现有 <see cref="PasswordDictionary"/> 的游标：保留全量入内存与 14M 行优化，
    /// 消费行为与改造前完全一致。字典生命周期由调用方（BatchRunner）持有，本游标 Dispose 不释放它。
    /// <para>
    /// 在线密码注入沿用字典的 Reset 语义；GPU 失败回退时由调用方 Reset 字典后**新建游标**，
    /// 而不是复用旧游标（见 Runner）。
    /// </para>
    /// </summary>
    internal sealed class MaterializedCursor : ICandidateCursor
    {
        private readonly PasswordDictionary _dictionary;
        private long _tested;

        public MaterializedCursor(PasswordDictionary dictionary)
        {
            _dictionary = dictionary;
        }

        public string Name => _dictionary.DisplayPath;

        public long? Total => _dictionary.Count;

        public long Tested => Interlocked.Read(ref _tested);

        public string? Pop()
        {
            string? password = _dictionary.Pop();
            if (password is not null)
            {
                Interlocked.Increment(ref _tested);
            }
            return password;
        }

        public int PopBatch(int maxCount, List<string> destination)
        {
            int count = _dictionary.PopBatch(maxCount, destination);
            if (count > 0)
            {
                Interlocked.Add(ref _tested, count);
            }
            return count;
        }

        public void Prepend(string password) => _dictionary.Reset(password);

        public void Dispose()
        {
            // 字典由调用方持有（批量期间跨包复用），此处不释放
        }
    }
}