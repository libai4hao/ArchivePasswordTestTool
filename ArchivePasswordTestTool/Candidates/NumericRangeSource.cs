namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 数值区间候选：start..end（含端点），width 左侧补零，step 步长，descending 倒序。
    /// PIN / 日期数字的底座。移植自 archpass NumericRangeSource。
    /// </summary>
    internal sealed class NumericRangeSource : ICandidateSource
    {
        public NumericRangeSource(long start, long end, int? width = null, int step = 1, bool descending = false)
        {
            if (step < 1)
            {
                throw new ArgumentException("step must be >= 1");
            }
            if (descending && end > start)
            {
                throw new ArgumentException("descending range needs start >= end");
            }
            if (!descending && start > end)
            {
                throw new ArgumentException("range needs start <= end (or descending=true)");
            }

            Start = start;
            End = end;
            Step = step;
            Descending = descending;
            Width = width ?? Math.Max(start, end).ToString().Length;
            if (Width < 1)
            {
                throw new ArgumentException("width must be >= 1");
            }
        }

        public long Start { get; }
        public long End { get; }
        public int Step { get; }
        public bool Descending { get; }
        public int Width { get; }

        public string Name => $"range:{Start}-{End}";

        public long? Total => Descending ? (Start - End) / Step + 1 : (End - Start) / Step + 1;

        public IEnumerable<string> Read()
        {
            if (Descending)
            {
                for (long value = Start; value >= End; value -= Step)
                {
                    yield return value.ToString().PadLeft(Width, '0');
                }
            }
            else
            {
                for (long value = Start; value <= End; value += Step)
                {
                    yield return value.ToString().PadLeft(Width, '0');
                }
            }
        }
    }
}