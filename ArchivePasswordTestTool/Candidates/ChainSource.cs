namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>多源顺序串联（archpass ChainSource）。总量为各源之和（任一未知则整体未知）。</summary>
    internal sealed class ChainSource : ICandidateSource
    {
        private readonly List<ICandidateSource> _sources;

        public ChainSource(IEnumerable<ICandidateSource> sources, string? name = null)
        {
            _sources = sources.ToList();
            if (_sources.Count == 0)
            {
                throw new ArgumentException("chain needs at least one source");
            }
            Name = name ?? "chain(" + string.Join("+", _sources.Select(s => s.Name)) + ")";
        }

        public string Name { get; }

        public long? Total
        {
            get
            {
                long total = 0;
                foreach (ICandidateSource source in _sources)
                {
                    long? part = source.Total;
                    if (part is null)
                    {
                        return null;
                    }
                    total += part.Value;
                }
                return total;
            }
        }

        public IEnumerable<string> Read()
        {
            foreach (ICandidateSource source in _sources)
            {
                foreach (string candidate in source.Read())
                {
                    yield return candidate;
                }
            }
        }
    }
}