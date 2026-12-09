namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 字符集增量穷举：长度 min..max，每长度做字符集笛卡尔积（hashcat -i 形态）。
    /// 上限硬约束 max &lt;= 12（v3 M2），防阶乘爆炸；Total = sum(len^k)。
    /// 移植自 archpass IncrementalSource（上限由 16 收紧为 12）。
    /// </summary>
    internal sealed class IncrementalSource : ICandidateSource
    {
        public IncrementalSource(string charset, int minLength = 1, int maxLength = 6)
        {
            if (string.IsNullOrEmpty(charset))
            {
                throw new ArgumentException("charset must not be empty");
            }
            if (maxLength > 12)
            {
                throw new ArgumentException("incremental max length must be <= 12");
            }
            if (minLength < 1 || maxLength < minLength)
            {
                throw new ArgumentException("need 1 <= min <= max");
            }

            // archpass 不对字符集去重：letters = tuple(charset)，重复字符会参与笛卡尔积
            Charset = charset;
            MinLength = minLength;
            MaxLength = maxLength;
        }

        public string Charset { get; }
        public int MinLength { get; }
        public int MaxLength { get; }

        public string Name => $"incremental:{MinLength}-{MaxLength}";

        public long? Total
        {
            get
            {
                long total = 0;
                long len = Charset.Length;
                for (int k = MinLength; k <= MaxLength; k++)
                {
                    long pow = 1;
                    for (int j = 0; j < k; j++)
                    {
                        if (pow > long.MaxValue / len)
                        {
                            return null; // 溢出视为未知
                        }
                        pow *= len;
                    }
                    if (total > long.MaxValue - pow)
                    {
                        return null;
                    }
                    total += pow;
                }
                return total;
            }
        }

        public IEnumerable<string> Read()
        {
            for (int length = MinLength; length <= MaxLength; length++)
            {
                foreach (string candidate in Product(length, string.Empty))
                {
                    yield return candidate;
                }
            }
        }

        private IEnumerable<string> Product(int remaining, string prefix)
        {
            if (remaining == 0)
            {
                yield return prefix;
                yield break;
            }

            foreach (char c in Charset)
            {
                foreach (string rest in Product(remaining - 1, prefix + c))
                {
                    yield return rest;
                }
            }
        }
    }
}