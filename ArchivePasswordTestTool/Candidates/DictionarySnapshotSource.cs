namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 把已加载的 <see cref="PasswordDictionary"/> 适配为 <see cref="ICandidateSource"/>，
    /// 供 wordlist-rules 复用同一份内存词表做规则变换，避免二次加载大字典（v3 M1）。
    /// 只读视图，不持有字典生命周期；枚举的是构造期去重后的文件密码（不含在线密码）。
    /// </summary>
    internal sealed class DictionarySnapshotSource : ICandidateSource
    {
        private readonly PasswordDictionary _dictionary;

        public DictionarySnapshotSource(PasswordDictionary dictionary, string name = "wordlist-snapshot")
        {
            _dictionary = dictionary;
            Name = name;
        }

        public string Name { get; }

        public long? Total => _dictionary.WordCount;

        public IEnumerable<string> Read() => _dictionary.EnumerateWords();
    }
}