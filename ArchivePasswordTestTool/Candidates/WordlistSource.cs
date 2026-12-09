namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 词表文件源（archpass WordlistSource 对齐）：逐行流式读取，仅剥行尾 \r\n、
    /// 跳过空行、文件内去重（dedupe 默认开）。Total 为惰性缓存的去重后非空行数。
    /// 文件不存在时构造即抛 <see cref="FileNotFoundException"/>（与 archpass 一致）。
    /// </summary>
    internal sealed class WordlistSource : ICandidateSource
    {
        private readonly string _path;
        private readonly bool _dedupe;
        private readonly int _minLength;
        private readonly int? _maxLength;
        private long? _total;

        public WordlistSource(string path, string? name = null, bool dedupe = true,
            int minLength = 0, int? maxLength = null)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"wordlist not found: {path}", path);
            }

            _path = path;
            _dedupe = dedupe;
            _minLength = minLength;
            _maxLength = maxLength;
            Name = name ?? $"wordlist:{Path.GetFileName(path)}";
        }

        public string Name { get; }

        public long? Total => _total ??= CountFiltered();

        public IEnumerable<string> Read()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in File.ReadLines(_path))
            {
                string word = line.TrimEnd('\r', '\n');
                if (word.Length == 0 || word.Length < _minLength)
                {
                    continue;
                }
                if (_maxLength is int max && word.Length > max)
                {
                    continue;
                }
                if (_dedupe && !seen.Add(word))
                {
                    continue;
                }
                yield return word;
            }
        }

        private long CountFiltered()
        {
            long count = 0;
            foreach (string _ in Read())
            {
                count++;
            }
            return count;
        }
    }
}