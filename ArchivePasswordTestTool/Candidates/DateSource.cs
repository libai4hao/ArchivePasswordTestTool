namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 日期候选（archpass DateSource 逐条对齐）：1970–2035 每天按格式产出
    /// compact=YYYYMMDD、dashed=YYYY-MM-DD、slashed=YYYY/MM/DD，month=YYYYMM 仅在每月 1 日产出。
    /// 升序（早年在前）。默认四格式全开时总量 = 24106 天 × 3 + 792 月 = 73110。
    /// 闰日由 <see cref="DateOnly"/> 自然给出。
    /// </summary>
    internal sealed class DateSource : ICandidateSource
    {
        public static readonly string[] KnownFormats = ["compact", "dashed", "slashed", "month"];

        private readonly HashSet<string> _formats;
        private readonly int _days;
        private readonly int _months;

        public DateSource(int startYear = 1970, int endYear = 2035, string[]? formats = null, string? name = null)
        {
            if (endYear < startYear)
            {
                throw new ArgumentException("endYear must be >= startYear");
            }

            string[] selected = formats is null || formats.Length == 0 ? KnownFormats : formats;
            foreach (string format in selected)
            {
                if (!KnownFormats.Contains(format))
                {
                    throw new ArgumentException($"unknown date format '{format}'");
                }
            }
            if (selected.Length == 0)
            {
                throw new ArgumentException("at least one date format is required");
            }

            StartYear = startYear;
            EndYear = endYear;
            _formats = selected.ToHashSet(StringComparer.Ordinal);
            Name = name ?? $"dates:{startYear}-{endYear}";

            _days = new DateOnly(endYear, 12, 31).DayNumber - new DateOnly(startYear, 1, 1).DayNumber + 1;
            _months = (endYear - startYear + 1) * 12;
        }

        public int StartYear { get; }
        public int EndYear { get; }

        /// <summary>选中的日期格式（固定 KnownFormats 顺序；续跑阶段指纹用）</summary>
        public IReadOnlyList<string> Formats => Array.FindAll(KnownFormats, _formats.Contains);

        public string Name { get; }

        public long? Total
        {
            get
            {
                int perDay = _formats.Count(f => f != "month");
                long total = (long)_days * perDay;
                if (_formats.Contains("month"))
                {
                    total += _months;
                }
                return total;
            }
        }

        public IEnumerable<string> Read()
        {
            var day = new DateOnly(StartYear, 1, 1);
            var last = new DateOnly(EndYear, 12, 31);
            bool compact = _formats.Contains("compact");
            bool dashed = _formats.Contains("dashed");
            bool slashed = _formats.Contains("slashed");
            bool month = _formats.Contains("month");

            while (day <= last)
            {
                int y = day.Year, m = day.Month, d = day.Day;
                if (compact)
                {
                    yield return $"{y:D4}{m:D2}{d:D2}";
                }
                if (dashed)
                {
                    yield return $"{y:D4}-{m:D2}-{d:D2}";
                }
                if (slashed)
                {
                    yield return $"{y:D4}/{m:D2}/{d:D2}";
                }
                if (month && d == 1)
                {
                    yield return $"{y:D4}{m:D2}";
                }
                day = day.AddDays(1);
            }
        }
    }
}