namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>固定有序候选列表（CLI -p）。保序、去重、去空。</summary>
    internal sealed class LiteralSource : ICandidateSource
    {
        private readonly List<string> _words;

        public LiteralSource(IEnumerable<string> words, string name = "literals")
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            _words = [];
            foreach (string word in words)
            {
                if (!string.IsNullOrEmpty(word) && seen.Add(word))
                {
                    _words.Add(word);
                }
            }
            Name = name;
        }

        public string Name { get; }

        /// <summary>去重后的有序词表（续跑阶段指纹用：逐条纳入，顺序敏感）</summary>
        public IReadOnlyList<string> Words => _words;

        public long? Total => _words.Count;

        public IEnumerable<string> Read() => _words;
    }
}