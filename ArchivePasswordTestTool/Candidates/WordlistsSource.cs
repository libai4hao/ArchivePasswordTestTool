namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 目录内全部词表文件串联（archpass WordlistsSource / iter_wordlist_files 对齐）：
    /// 后缀白名单筛选、排除点文件、按文件名小写排序，跨文件全局去重。
    /// 目录不存在/无匹配文件时产出空（HasFiles=false）。Total 为去重后候选数（惰性缓存）。
    /// </summary>
    internal sealed class WordlistsSource : ICandidateSource
    {
        public static readonly string[] DefaultSuffixes = [".txt", ".dic", ".lst", ".wordlist", ".pass", ".pw", ".csv"];

        private readonly List<WordlistSource> _files;
        private long? _total;

        public WordlistsSource(string directory, string[]? suffixes = null)
        {
            Directory = directory;
            var allowed = (suffixes ?? DefaultSuffixes).Select(s => s.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            _files = [];

            if (System.IO.Directory.Exists(directory))
            {
                foreach (string path in System.IO.Directory.EnumerateFiles(directory)
                    .Where(p => !Path.GetFileName(p).StartsWith('.'))
                    .Where(p => allowed.Contains(Path.GetExtension(p).ToLowerInvariant()))
                    .OrderBy(p => Path.GetFileName(p).ToLowerInvariant(), StringComparer.Ordinal))
                {
                    _files.Add(new WordlistSource(path, $"wordlists:{Path.GetFileName(path)}"));
                }
            }
        }

        public string Directory { get; }

        public bool HasFiles => _files.Count > 0;

        public string Name => _files.Count == 1 ? _files[0].Name : $"wordlists:{_files.Count} files";

        public long? Total => _total ??= CountDeduped();

        public IEnumerable<string> Read()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (WordlistSource file in _files)
            {
                foreach (string candidate in file.Read())
                {
                    if (seen.Add(candidate))
                    {
                        yield return candidate;
                    }
                }
            }
        }

        private long CountDeduped()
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