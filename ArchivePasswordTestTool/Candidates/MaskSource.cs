namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// hashcat 风格掩码展开。占位符 ?l?u?d?s?a?h?H?b?1..?4 与 ??（字面问号），
    /// 其余字符按字面。移植自 archpass parse_mask / MaskSource，展开顺序与 itertools.product 一致
    /// （最后一个占位符变化最快）。
    /// </summary>
    internal sealed class MaskSource : ICandidateSource
    {
        public static readonly IReadOnlyDictionary<char, string> DefaultCharsets;

        static MaskSource()
        {
            var sets = new Dictionary<char, string>
            {
                ['l'] = "abcdefghijklmnopqrstuvwxyz",
                ['u'] = "ABCDEFGHIJKLMNOPQRSTUVWXYZ",
                ['d'] = "0123456789",
                ['h'] = "0123456789abcdef",
                ['H'] = "0123456789ABCDEF",
                ['s'] = " !\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~",
                ['b'] = new string(Enumerable.Range(1, 255).Select(i => (char)i).ToArray()),
            };
            sets['a'] = sets['l'] + sets['u'] + sets['d'] + sets['s'];
            DefaultCharsets = sets;
        }

        private readonly List<string> _tokens;

        public MaskSource(string mask, IReadOnlyDictionary<int, string>? customSets = null, string? name = null)
        {
            Mask = mask;
            CustomSets = customSets ?? new Dictionary<int, string>();
            _tokens = Parse(mask, customSets);
            Name = name ?? $"mask:{mask}";
        }

        public string Mask { get; }

        /// <summary>自定义字符集（键为 1..4，对应 ?1..?4）。交给 GPU 时原样转成 -1..-4</summary>
        public IReadOnlyDictionary<int, string> CustomSets { get; }

        public string Name { get; }

        public long? Total
        {
            get
            {
                long total = 1;
                foreach (string token in _tokens)
                {
                    if (token.Length == 0)
                    {
                        return 0;
                    }
                    // 溢出（超大键空间）视为未知总量，交给流式消费
                    if (total > long.MaxValue / token.Length)
                    {
                        return null;
                    }
                    total *= token.Length;
                }
                return total;
            }
        }

        public IEnumerable<string> Read() => Product(_tokens, 0, string.Empty);

        private static IEnumerable<string> Product(List<string> alphabets, int index, string prefix)
        {
            if (index == alphabets.Count)
            {
                yield return prefix;
                yield break;
            }

            foreach (char c in alphabets[index])
            {
                foreach (string rest in Product(alphabets, index + 1, prefix + c))
                {
                    yield return rest;
                }
            }
        }

        private static List<string> Parse(string mask, IReadOnlyDictionary<int, string>? custom)
        {
            var tokens = new List<string>();
            int i = 0;
            while (i < mask.Length)
            {
                char c = mask[i];
                if (c != '?')
                {
                    tokens.Add(c.ToString());
                    i++;
                    continue;
                }

                if (i + 1 >= mask.Length)
                {
                    throw new ArgumentException("mask ends with a dangling '?' (use '??' for a literal)");
                }

                char kind = mask[i + 1];
                i += 2;

                if (kind == '?')
                {
                    tokens.Add("?");
                }
                else if (DefaultCharsets.TryGetValue(kind, out string? set))
                {
                    tokens.Add(set);
                }
                else if (char.IsAsciiDigit(kind) && kind != '0'
                    && custom is not null && custom.TryGetValue(kind - '0', out string? customSet))
                {
                    tokens.Add(customSet);
                }
                else if (char.IsAsciiDigit(kind) && kind != '0')
                {
                    throw new ArgumentException($"mask uses ?{kind} but no custom charset {kind} was given");
                }
                else
                {
                    throw new ArgumentException($"unknown mask placeholder '?{kind}'");
                }
            }

            if (tokens.Count == 0)
            {
                throw new ArgumentException("mask is empty");
            }

            return tokens;
        }
    }
}