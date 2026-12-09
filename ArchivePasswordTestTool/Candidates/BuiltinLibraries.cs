using System.Reflection;

namespace ArchivePasswordTestTool.Candidates
{
    /// <summary>
    /// archpass 内置弱口令库（common / common-zh / keyboard），内嵌资源读取。
    /// 机制与 7z.dll 内嵌一致：单 exe 离线可用。读取口径对齐 archpass builtin_library：
    /// 整行 strip、跳过空行与 # 注释、去重。资源缺失时 common 回退到内联 40 条
    /// （archpass _embedded_common），其余库回退为空。
    /// </summary>
    internal static class BuiltinLibraries
    {
        public static readonly string[] Names = ["common", "common-zh", "keyboard"];

        private static readonly string[] InlineCommon =
        [
            "password", "123456", "12345678", "qwerty", "abc123", "letmein",
            "111111", "1234", "12345", "dragon", "monkey", "master", "sunshine",
            "princess", "welcome", "shadow", "superman", "michael", "football",
            "iloveyou", "admin", "root", "toor", "secret", "archive", "backup",
            "test", "test123", "passw0rd", "p@ssw0rd", "P@ssw0rd", "Password1",
            "Password123", "qwerty123", "1q2w3e4r", "zaq12wsx", "changeme",
            "default", "temp123", "hunter2",
        ];

        public static IReadOnlyList<string> Load(string name)
        {
            Assembly assembly = typeof(BuiltinLibraries).Assembly;
            string resourceName = $"ArchivePasswordTestTool.Candidates.Data.{name}.txt";
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                return name == "common" ? InlineCommon : [];
            }

            using var reader = new StreamReader(stream);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var words = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                string word = line.Trim();
                if (word.Length == 0 || word.StartsWith('#'))
                {
                    continue;
                }
                if (seen.Add(word))
                {
                    words.Add(word);
                }
            }
            return words;
        }

        public static LiteralSource AsSource(string name) => new(Load(name), $"builtin:{name}");
    }
}