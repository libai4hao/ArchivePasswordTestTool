namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>空源占位（archpass Skip）：不产出任何候选，总量 0。</summary>
    internal sealed class Skip : ICandidateSource
    {
        public Skip(string name = "skip")
        {
            Name = name;
        }

        public string Name { get; }

        public long? Total => 0;

        public IEnumerable<string> Read() => [];
    }
}