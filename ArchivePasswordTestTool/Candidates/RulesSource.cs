using System.Text;

namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// 规则变换：对基础源每个词应用 lower/upper/capitalize/swapcase/leet/reverse，全局去重。
    /// 与 archpass apply_rule / RulesSource 逐条对齐：
    /// - leet 为单字符 translate（a→4 e→3 i→1 o→0 s→5 t→7，含大写），不做变体展开；
    /// - capitalize 为首字母大写 + 其余小写（Python str.capitalize）；
    /// - include_original=true 时先产出原词。
    /// Total = base.Total × (规则数 + 含原词)，与 archpass __len__ 一致（去重前的上界估计）。
    /// </summary>
    internal sealed class RulesSource : ICandidateSource
    {
        public static readonly string[] KnownRules = ["lower", "upper", "capitalize", "swapcase", "leet", "reverse"];

        private static readonly Dictionary<char, char> LeetMap = new()
        {
            ['a'] = '4', ['e'] = '3', ['i'] = '1', ['o'] = '0', ['s'] = '5', ['t'] = '7',
            ['A'] = '4', ['E'] = '3', ['I'] = '1', ['O'] = '0', ['S'] = '5', ['T'] = '7',
        };

        private readonly ICandidateSource _base;
        private readonly string[] _rules;
        private readonly bool _includeOriginal;

        /// <summary>基础源（续跑阶段指纹用）</summary>
        public ICandidateSource Base => _base;

        /// <summary>实际生效的规则序列（续跑阶段指纹用）</summary>
        public IReadOnlyList<string> Rules => _rules;

        /// <summary>是否产出原词（续跑阶段指纹用）</summary>
        public bool IncludeOriginal => _includeOriginal;

        public RulesSource(ICandidateSource baseSource, string[]? rules = null, bool includeOriginal = true)
        {
            _base = baseSource;
            _rules = rules is null || rules.Length == 0 ? ["upper"] : rules.ToArray();
            foreach (string rule in _rules)
            {
                if (!KnownRules.Contains(rule))
                {
                    throw new ArgumentException($"unknown rule '{rule}' (choose from {string.Join(", ", KnownRules)})");
                }
            }
            _includeOriginal = includeOriginal;
        }

        public string Name => $"rules({_base.Name}):{string.Join("+", _rules)}";

        public long? Total
        {
            get
            {
                long? baseTotal = _base.Total;
                if (baseTotal is null)
                {
                    return null;
                }
                int multiplier = _rules.Length + (_includeOriginal ? 1 : 0);
                return baseTotal.Value * multiplier;
            }
        }

        public IEnumerable<string> Read()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string word in _base.Read())
            {
                if (_includeOriginal && seen.Add(word))
                {
                    yield return word;
                }

                foreach (string rule in _rules)
                {
                    string variant = ApplyRule(word, rule);
                    if (seen.Add(variant))
                    {
                        yield return variant;
                    }
                }
            }
        }

        private static string ApplyRule(string word, string rule) => rule switch
        {
            "lower" => word.ToLowerInvariant(),
            "upper" => word.ToUpperInvariant(),
            "capitalize" => word.Length > 0
                ? char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant()
                : word,
            "swapcase" => new string(word.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)).ToArray()),
            "leet" => Leet(word),
            "reverse" => new string(word.Reverse().ToArray()),
            _ => throw new ArgumentException($"unknown rule '{rule}'"),
        };

        private static string Leet(string word)
        {
            var sb = new StringBuilder(word.Length);
            foreach (char c in word)
            {
                sb.Append(LeetMap.TryGetValue(c, out char replacement) ? replacement : c);
            }
            return sb.ToString();
        }
    }
}