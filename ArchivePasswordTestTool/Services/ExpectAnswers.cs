namespace ArchivePasswordTestTool
{
    /// <summary>
    /// <c>-ExpectFile</c> 的解析与查询：每行「压缩包名 密码」，名按文件名、不区分大小写比较。
    /// <para>
    /// 解析口径只留这一处：<see cref="Options"/> 用它判断「文件里到底有没有可用行」
    /// （全空行/全格式错在启动阶段就报错），<see cref="Runner"/> 用它取本包的期望密码。
    /// 两处各写一遍会在「什么算一行」「空密码算不算」上漂移，最终变成一边能校验、一边静默跳过。
    /// </para>
    /// </summary>
    internal sealed class ExpectAnswers
    {
        private readonly List<(string Name, string Password)> entries = [];

        private ExpectAnswers()
        {
        }

        /// <summary>可用条目数（空行、缺分隔符、空密码的行都不计入）</summary>
        public int Count => entries.Count;

        /// <summary>
        /// 读取并解析。读不到（不存在/权限）时返回 <see langword="false"/>，
        /// 由调用方决定是报错还是当作「没有期望值」。
        /// </summary>
        public static bool TryLoad(string path, out ExpectAnswers answers)
        {
            answers = new ExpectAnswers();

            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    // 分隔符只认首个空格/制表符：密码本身可能含空格
                    int separator = line.IndexOfAny([' ', '\t']);
                    if (separator <= 0)
                    {
                        continue;
                    }

                    string name = line[..separator].Trim();
                    string password = line[(separator + 1)..].Trim();
                    if (name.Length > 0 && password.Length > 0)
                    {
                        answers.entries.Add((name, password));
                    }
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>按压缩包文件名查期望密码；没有条目时返回 <see langword="null"/></summary>
        public string? Find(string archiveFileName)
        {
            foreach ((string name, string password) in entries)
            {
                if (string.Equals(name, archiveFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return password;
                }
            }

            return null;
        }
    }
}
