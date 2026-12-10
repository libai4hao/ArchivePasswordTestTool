using System.Globalization;
using System.Text.RegularExpressions;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 分卷集合完整性检查：只看文件名，不读内容，判断第一分卷所在的分卷序列是否断档。
    /// <para>
    /// 为什么必须检查：缺中间某一卷时，7-Zip 对每个候选密码都报「数据错误/密码错误」，
    /// 程序会一路跑完并给出「未找到正确的解压密码」（退出码 0）——把「包不完整」
    /// 说成「字典里没有这个密码」。用户随后会去换更大的字典，而真正的修法是找回那一卷。
    /// </para>
    /// <para>
    /// 支持的两种命名（与 <see cref="ArchiveContext.TryGetVolumePaths"/>、RAR 分卷规则一致）：
    /// <list type="bullet">
    /// <item><c>name.7z.001</c> / <c>name.zip.001</c>：点号 + 2–3 位数字，从 001 开始；</item>
    /// <item><c>name.part1.rar</c> / <c>name.part01.rar</c>：RAR 分卷，位数由第一分卷决定。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 能力边界（刻意不猜）：只能发现「序列中间的断档」。尾部整卷缺失时，文件名里没有任何
    /// 能证明「应该还有第 N 卷」的信息，除非去解析 RAR5 主头的「还有下一卷」标志——
    /// 那是格式解析层的活，不在本类。
    /// </para>
    /// </summary>
    internal static partial class VolumeSet
    {
        /// <summary>RAR 分卷名：<c>stem.partN.rar</c>（大小写不敏感）</summary>
        [GeneratedRegex(@"^(?<stem>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex RarPartName();

        /// <summary>
        /// 返回缺失的分卷文件名（不含目录），按序号升序；完整或不是分卷时返回空列表。
        /// </summary>
        internal static IReadOnlyList<string> FindMissing(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return [];
                }

                string directory = Path.GetDirectoryName(firstPath) ?? ".";
                string name = Path.GetFileName(firstPath);

                if (TryRarPart(name, out string? rarStem, out int rarWidth, out int rarNumber))
                {
                    // 只有第一分卷才能作为入口：从中间卷开始本来就拼不出完整流
                    return rarNumber == 1 ? FindMissingRar(directory, rarStem, rarWidth) : [];
                }

                if (TryNumericPart(name, out string? numericStem, out int numericWidth, out int numericNumber))
                {
                    return numericNumber == 1 ? FindMissingNumeric(directory, numericStem, numericWidth) : [];
                }

                return [];
            }
            catch (Exception)
            {
                // 检查失败不应该阻断测密：宁可退回「7-Zip 自己去报错」的旧行为
                return [];
            }
        }

        /// <summary>
        /// 按命名规则列出「第一分卷所在序列里实际存在」的全部卷（升序）。
        /// 非分卷、或传进来的不是第一分卷时，返回只含该文件本身的单元素列表。
        /// <para>
        /// 供完整性与截断检查共用：长度求和、读尾部结束记录都要同一份卷列表，
        /// 两处各写一遍必然出现「一处认 2 位、一处认 3 位」这类偏差。
        /// </para>
        /// </summary>
        internal static IReadOnlyList<string> EnumeratePresent(string firstPath)
        {
            try
            {
                if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
                {
                    return [];
                }

                string directory = Path.GetDirectoryName(firstPath) ?? ".";
                string name = Path.GetFileName(firstPath);

                if (TryRarPart(name, out string rarStem, out int rarWidth, out int rarNumber) && rarNumber == 1)
                {
                    var parts = new List<(int Number, string Path)>();

                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        if (!TryRarPart(Path.GetFileName(file), out string otherStem, out int otherWidth, out int otherNumber))
                        {
                            continue;
                        }

                        if (otherWidth == rarWidth && string.Equals(otherStem, rarStem, StringComparison.OrdinalIgnoreCase))
                        {
                            parts.Add((otherNumber, file));
                        }
                    }

                    if (parts.Count > 0)
                    {
                        return parts.OrderBy(v => v.Number).Select(v => v.Path).ToList();
                    }
                }

                if (TryNumericPart(name, out string stem, out int width, out int number) && number == 1)
                {
                    var volumes = new List<(int Number, string Path)>();

                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        if (!TryNumericPart(Path.GetFileName(file), out string otherStem, out int otherWidth, out int otherNumber))
                        {
                            continue;
                        }

                        if (otherWidth == width && string.Equals(otherStem, stem, StringComparison.OrdinalIgnoreCase))
                        {
                            volumes.Add((otherNumber, file));
                        }
                    }

                    if (volumes.Count > 0)
                    {
                        return volumes.OrderBy(v => v.Number).Select(v => v.Path).ToList();
                    }
                }

                return [firstPath];
            }
            catch (Exception)
            {
                return [firstPath];
            }
        }

        private static IReadOnlyList<string> FindMissingRar(string directory, string stem, int width)
        {
            var present = new HashSet<int>();

            foreach (string file in EnumerateFileNames(directory))
            {
                if (!TryRarPart(file, out string? otherStem, out int otherWidth, out int number))
                {
                    continue;
                }

                if (otherWidth == width && string.Equals(otherStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    present.Add(number);
                }
            }

            return CollectMissing(present, number => $"{stem}.part{Pad(number, width)}.rar");
        }

        private static IReadOnlyList<string> FindMissingNumeric(string directory, string stem, int width)
        {
            var present = new HashSet<int>();

            foreach (string file in EnumerateFileNames(directory))
            {
                if (!TryNumericPart(file, out string? otherStem, out int otherWidth, out int number))
                {
                    continue;
                }

                if (otherWidth == width && string.Equals(otherStem, stem, StringComparison.OrdinalIgnoreCase))
                {
                    present.Add(number);
                }
            }

            return CollectMissing(present, number => $"{stem}.{Pad(number, width)}");
        }

        /// <summary>从序号 1 到当前最大序号逐个核对，收集缺失项</summary>
        private static IReadOnlyList<string> CollectMissing(HashSet<int> present, Func<int, string> nameOf)
        {
            if (present.Count == 0)
            {
                return [];
            }

            var missing = new List<string>();
            int max = present.Max();

            for (int number = 1; number <= max; number++)
            {
                if (!present.Contains(number))
                {
                    missing.Add(nameOf(number));
                }
            }

            return missing;
        }

        /// <summary>
        /// 解析 RAR 分卷名；<paramref name="number"/> 为卷号。
        /// 只认第一分卷作为入口：从中间分卷无法拼出完整流。
        /// </summary>
        private static bool TryRarPart(string fileName, out string stem, out int width, out int number)
        {
            stem = string.Empty;
            width = 0;
            number = 0;

            Match match = RarPartName().Match(fileName);
            if (!match.Success)
            {
                return false;
            }

            string digits = match.Groups["num"].Value;
            if (digits.Length > 9 || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                return false;
            }

            stem = match.Groups["stem"].Value;
            width = digits.Length;
            return true;
        }

        /// <summary>
        /// 解析 <c>stem.NNN</c> 数字分卷名；<paramref name="number"/> 为卷号。
        /// internal：<see cref="ArchiveTruncation"/> 也要按同一规则汇总各卷长度，规则只能有一份。
        /// </summary>
        internal static bool TryNumericPart(string fileName, out string stem, out int width, out int number)
        {
            stem = string.Empty;
            width = 0;
            number = 0;

            int dot = fileName.LastIndexOf('.');
            if (dot <= 0)
            {
                return false;
            }

            string digits = fileName[(dot + 1)..];
            if (digits.Length is < 2 or > 3 || !digits.All(char.IsAsciiDigit))
            {
                return false;
            }

            stem = fileName[..dot];
            width = digits.Length;
            number = int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
            return true;
        }

        private static string Pad(int number, int width) =>
            number.ToString($"D{width}", CultureInfo.InvariantCulture);

        private static IEnumerable<string> EnumerateFileNames(string directory)
        {
            try
            {
                return Directory.EnumerateFiles(directory).Select(Path.GetFileName)!;
            }
            catch (Exception)
            {
                return [];
            }
        }
    }
}
