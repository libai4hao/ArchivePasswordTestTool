using System.Globalization;
using System.Text.RegularExpressions;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 卷集合完整性状态（续跑身份与前置检查共用）。
    /// <para>
    /// 只有 <see cref="NotVolumeSet"/> 与 <see cref="Complete"/> 才允许据此计算归档身份；
    /// <see cref="Incomplete"/> 与 <see cref="Unknown"/> 必须按 fail-closed 处理。
    /// </para>
    /// </summary>
    internal enum VolumeCollectionState
    {
        /// <summary>不是可识别的分卷命名（单文件）</summary>
        NotVolumeSet,

        /// <summary>分卷命名、目录枚举成功，且卷号从首卷起连续（尾卷无法从文件名证明，与既有能力边界一致）</summary>
        Complete,

        /// <summary>分卷命名、目录枚举成功，但卷号序列存在内部缺口</summary>
        Incomplete,

        /// <summary>无法确认：路径不可用或目录枚举失败（权限/IO 错误）</summary>
        Unknown,
    }

    /// <summary>
    /// 分卷命名规则与完整性检查：只看文件名，不读内容。
    /// <para>
    /// 为什么必须检查：缺中间某一卷时，7-Zip 对每个候选密码都报「数据错误/密码错误」，
    /// 程序会一路跑完并给出「未找到正确的解压密码」（退出码 0）——把「包不完整」
    /// 说成「字典里没有这个密码」。用户随后会去换更大的字典，而真正的修法是找回那一卷。
    /// </para>
    /// <para>
    /// 命名规则（<b>全项目唯一一份</b>：<see cref="ArchiveContext"/> 拼流、
    /// <see cref="ArchiveTruncation"/> / <see cref="ZipTruncation"/> / <see cref="RarTruncation"/> 求和、
    /// 目录扫描跳过后续卷，都从这里取判据）：
    /// <list type="bullet">
    /// <item><c>name.ext.NN</c>：最后一个点之后整段是数字、长度 2–9；首卷编号必须是 <c>0</c> 或 <c>1</c>
    /// （对齐 7-Zip <c>CSeqName</c>：它按传入名往下递增，从中间卷开始会拼出错位的流，所以这里直接拒绝）；</item>
    /// <item><c>name.partN.rar</c>：首卷必须是 <c>part1</c>，位宽由首卷决定（<c>part01</c> 与 <c>part1</c> 不混）。</item>
    /// </list>
    /// 位宽自然变长：<c>.999</c> 的下一个卷是 <c>.1000</c>（与 <c>CSeqName::GetNextName</c> 的
    /// 「最高位进位时前面补 1」等价）。<c>.r00</c> 这种 RAR 旧式命名不在支持范围（7-Zip 也把它当独立文件）。
    /// </para>
    /// <para>
    /// 能力边界（刻意不猜）：只能发现「序列中间的断档」。尾部整卷缺失时，文件名里没有任何
    /// 能证明「应该还有第 N 卷」的信息，那要靠各格式自己的尾部结构判断
    /// （<see cref="ArchiveTruncation"/> / <see cref="ZipTruncation"/> / <see cref="RarTruncation"/>）。
    /// </para>
    /// </summary>
    internal static partial class VolumeSet
    {
        /// <summary>数字卷号的最大位数：再长就超出 int，按普通扩展名看待</summary>
        private const int MaxNumericDigits = 9;

        /// <summary>
        /// 缺失卷提示最多返回的条目数（含区间标签）；超出时最后一项为省略号。
        /// 上限只约束提示展示，不改变「缺了哪些卷」的判定：任何非空结果都意味着不完整。
        /// </summary>
        internal const int MaxMissingDisplayItems = 16;

        /// <summary>RAR 分卷名：<c>stem.partN.rar</c>（大小写不敏感）</summary>
        [GeneratedRegex(@"^(?<stem>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex RarPartName();

        /// <summary>命名描述：目录 + 主干 + 位宽 + 首卷编号 + 是否 RAR 式命名</summary>
        private readonly record struct Naming(string Directory, string Stem, int Width, int First, bool RarPart)
        {
            internal string PathOf(int number) => Path.Combine(Directory, NameOf(number));

            internal string NameOf(int number) => RarPart
                ? $"{Stem}.part{Pad(number, Width)}.rar"
                : $"{Stem}.{Pad(number, Width)}";

            private static string Pad(int number, int width) =>
                number.ToString($"D{width}", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 返回缺失分卷的展示条目（不含目录），按序号升序；完整或不是分卷时返回空列表。
        /// <para>
        /// 只对实际存在的卷号排序后扫描相邻区间，复杂度 O(n log n)，绝不按「首卷到最大卷号」
        /// 逐个编号遍历：卷号允许 9 位（上限 999999999），稀疏高位卷号下逐个枚举会耗尽时间与内存。
        /// 单个缺失仍输出精确文件名（保持既有提示）；连续缺失输出区间标签
        /// （<c>name.002 – name.999999998</c>），不物化区间内的每个文件名。
        /// 条目数上限 <see cref="MaxMissingDisplayItems"/>，超出时末项为 <c>…</c>。
        /// </para>
        /// </summary>
        internal static IReadOnlyList<string> FindMissing(string firstPath)
        {
            try
            {
                if (!TryDescribe(firstPath, out Naming naming))
                {
                    return [];
                }

                HashSet<int> present = CollectPresent(naming);
                if (present.Count == 0)
                {
                    return [];
                }

                return BuildMissingItems(naming, present);
            }
            catch (Exception)
            {
                // 检查失败不应该阻断测密：宁可退回「7-Zip 自己去报错」的旧行为
                // （续跑身份路径另走 TryCollectPaths 的 fail-closed 契约，不依赖本方法）
                return [];
            }
        }

        /// <summary>把现存卷号转成缺失区间并格式化为有界展示条目（纯函数，排序后单次扫描）</summary>
        private static List<string> BuildMissingItems(Naming naming, IReadOnlyCollection<int> present)
        {
            var sorted = new List<int>(present);
            sorted.Sort();

            var ranges = new List<(int Start, int End)>();
            int next = naming.First;

            foreach (int number in sorted)
            {
                if (number < next)
                {
                    // 首卷编号之前的同族文件（如 .001 序列目录里的 .000）不参与缺失判定
                    continue;
                }

                if (number > next)
                {
                    ranges.Add((next, number - 1));
                }

                next = number + 1;
            }

            if (ranges.Count == 0)
            {
                return [];
            }

            int shown = Math.Min(ranges.Count, MaxMissingDisplayItems);
            var items = new List<string>(Math.Min(shown + 1, MaxMissingDisplayItems));

            // 超出上限时留一项给省略号，避免列表「看起来恰好完整」
            if (ranges.Count > MaxMissingDisplayItems)
            {
                shown = MaxMissingDisplayItems - 1;
            }

            for (int i = 0; i < shown; i++)
            {
                (int start, int end) = ranges[i];
                items.Add(DescribeMissingRange(naming, start, end));
            }

            if (ranges.Count > MaxMissingDisplayItems)
            {
                items.Add("…");
            }

            return items;
        }

        private static string DescribeMissingRange(Naming naming, int start, int end) => start == end
            ? naming.NameOf(start)
            : $"{naming.NameOf(start)} – {naming.NameOf(end)}";

        /// <summary>
        /// 按命名规则列出「第一分卷所在序列里实际存在」的全部卷（升序，允许中间有洞）。
        /// <para>
        /// 供完整性与截断检查共用：长度求和、读尾部结束记录都要同一份卷列表。
        /// </para>
        /// </summary>
        internal static IReadOnlyList<string> EnumeratePresent(string firstPath)
        {
            try
            {
                if (!TryDescribe(firstPath, out Naming naming))
                {
                    return File.Exists(firstPath) ? [firstPath] : [];
                }

                HashSet<int> present = CollectPresent(naming);
                if (present.Count == 0)
                {
                    return [firstPath];
                }

                return present.Order().Select(naming.PathOf).ToList();
            }
            catch (Exception)
            {
                return File.Exists(firstPath) ? [firstPath] : [];
            }
        }

        /// <summary>
        /// 从首卷开始按序号向上收集，遇到第一个缺口就停（7-Zip <c>CSeqName</c> 的行为）。
        /// <para>
        /// 拼流必须用这个而不是 <see cref="EnumeratePresent"/>：跨过缺口拼出来的流是错位的，
        /// 只会让 7-Zip 把「文件不对」报成「密码不对」。
        /// </para>
        /// <para>传进来的不是首卷、或没有命名规则可依时返回空列表。</para>
        /// </summary>
        internal static IReadOnlyList<string> EnumerateSequence(string firstPath)
        {
            try
            {
                if (!TryDescribe(firstPath, out Naming naming))
                {
                    return [];
                }

                var paths = new List<string>();

                for (int number = naming.First; ; number++)
                {
                    string path = naming.PathOf(number);
                    if (!File.Exists(path))
                    {
                        break;
                    }

                    paths.Add(path);
                }

                return paths;
            }
            catch (Exception)
            {
                return [];
            }
        }

        /// <summary>
        /// 首卷所在归档的卷路径列表（供 hashcat 导出等「按整个归档读取」的调用方使用）。
        /// 语义对齐上游 <c>TryCollect</c> + <c>Resolve</c>：
        /// 数字分卷取从首卷起的连续前缀（遇缺停；非首卷/单卷退回）；RAR <c>.partN.rar</c> 收集同族全部已有分卷（按卷号升序）；
        /// 都不是时返回 <c>[firstPath]</c>（文件不存在则为空）。
        /// <para>
        /// 这是<b>宽松视图</b>：枚举异常时退化为「能拿到多少算多少」（导出失败由执行层回退 CPU）。
        /// 续跑归档身份必须使用 <see cref="TryCollectPaths(string, out IReadOnlyList{string}, out VolumeCollectionState)"/>
        /// 的完整性契约，不得复用本方法的异常回退结果。
        /// </para>
        /// </summary>
        internal static IReadOnlyList<string> CollectPaths(string firstPath)
        {
            try
            {
                if (TryDescribe(firstPath, out Naming naming) && naming.RarPart)
                {
                    IReadOnlyList<string> parts = EnumeratePresent(firstPath);
                    return parts.Count > 0 ? parts : [firstPath];
                }

                IReadOnlyList<string> sequence = EnumerateSequence(firstPath);
                if (sequence.Count > 0)
                {
                    return sequence;
                }

                IReadOnlyList<string> present = EnumeratePresent(firstPath);
                if (present.Count > 0)
                {
                    return present;
                }

                return File.Exists(firstPath) ? [firstPath] : [];
            }
            catch (Exception)
            {
                return File.Exists(firstPath) ? [firstPath] : [];
            }
        }

        /// <summary>
        /// 带完整性状态的卷路径收集（续跑归档身份与前置检查的 fail-closed 契约）。
        /// <para>
        /// 返回值：<c>true</c> 仅当状态为 <see cref="VolumeCollectionState.NotVolumeSet"/> 或
        /// <see cref="VolumeCollectionState.Complete"/>（<paramref name="paths"/> 可作为完整身份输入）；
        /// <c>false</c> 时状态为 <see cref="VolumeCollectionState.Incomplete"/>（存在内部缺口，
        /// <paramref name="paths"/> 仍给出排序后的现存卷，便于诊断）或
        /// <see cref="VolumeCollectionState.Unknown"/>（目录枚举失败/路径不可用，无法确认）。
        /// </para>
        /// </summary>
        internal static bool TryCollectPaths(
            string firstPath, out IReadOnlyList<string> paths, out VolumeCollectionState state) =>
            TryCollectPaths(firstPath, Directory.EnumerateFiles, out paths, out state);

        /// <summary>同上；<paramref name="enumerateFiles"/> 仅供测试注入目录枚举失败</summary>
        internal static bool TryCollectPaths(
            string firstPath,
            Func<string, IEnumerable<string>> enumerateFiles,
            out IReadOnlyList<string> paths,
            out VolumeCollectionState state)
        {
            paths = [];
            state = VolumeCollectionState.Unknown;

            try
            {
                if (!TryDescribe(firstPath, out Naming naming))
                {
                    // File.Exists 的 false 同时覆盖「不存在」与「无法判断」：两者都不给身份（返回 false + Unknown）
                    if (!File.Exists(firstPath))
                    {
                        return false;
                    }

                    paths = [firstPath];
                    state = VolumeCollectionState.NotVolumeSet;
                    return true;
                }

                HashSet<int> present;
                try
                {
                    present = CollectPresent(naming, enumerateFiles);
                }
                catch (Exception)
                {
                    // 枚举失败不能退化成「只有首卷」：无法确认集合完整，明确返回 Unknown
                    state = VolumeCollectionState.Unknown;
                    return false;
                }

                if (present.Count == 0)
                {
                    state = VolumeCollectionState.Unknown;
                    return false;
                }

                var sorted = new List<int>(present);
                sorted.Sort();

                var sequence = new List<string>(sorted.Count);
                int expected = naming.First;
                bool contiguous = true;

                foreach (int number in sorted)
                {
                    if (number < naming.First)
                    {
                        continue;
                    }

                    if (number != expected)
                    {
                        contiguous = false;
                    }

                    sequence.Add(naming.PathOf(number));
                    expected = number + 1;
                }

                if (sequence.Count == 0)
                {
                    state = VolumeCollectionState.Unknown;
                    return false;
                }

                paths = sequence;
                state = contiguous ? VolumeCollectionState.Complete : VolumeCollectionState.Incomplete;
                return contiguous;
            }
            catch (Exception)
            {
                paths = [];
                state = VolumeCollectionState.Unknown;
                return false;
            }
        }

        /// <summary>
        /// 解析 <c>name.NN</c> 数字分卷后缀（不含「首卷必须是 0/1」这层业务判断）。
        /// internal：目录扫描要按同一规则识别「后续分卷」，规则只能有一份。
        /// </summary>
        internal static bool TryParseNumericSuffix(string fileName, out string stem, out int width, out int number)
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
            if (digits.Length is < 2 or > MaxNumericDigits || !digits.All(char.IsAsciiDigit))
            {
                return false;
            }

            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                return false;
            }

            stem = fileName[..dot];
            width = digits.Length;
            return true;
        }

        private static bool TryDescribe(string firstPath, out Naming naming)
        {
            naming = default;

            if (string.IsNullOrEmpty(firstPath) || !File.Exists(firstPath))
            {
                return false;
            }

            string directory = Path.GetDirectoryName(firstPath) ?? ".";
            string name = Path.GetFileName(firstPath);

            if (TryParseRarPart(name, out string rarStem, out int rarWidth, out int rarNumber))
            {
                // 只有第一分卷才能作为入口：从中间分卷无法拼出完整流
                if (rarNumber != 1)
                {
                    return false;
                }

                naming = new Naming(directory, rarStem, rarWidth, 1, RarPart: true);
                return true;
            }

            if (TryParseNumericSuffix(name, out string stem, out int width, out int number) && number is 0 or 1)
            {
                naming = new Naming(directory, stem, width, number, RarPart: false);
                return true;
            }

            return false;
        }

        /// <summary>
        /// 扫目录，收集与命名描述同一组的全部卷号。
        /// <para>
        /// 判据是「文件名等于 <c>NameOf(卷号)</c>」而不是「位宽相同」：位宽到顶时数字会自然变长
        /// （<c>.001</c> 的序列里 <c>.1000</c> 是第 1000 卷），按位宽比会把它漏掉。
        /// </para>
        /// </summary>
        private static HashSet<int> CollectPresent(Naming naming) =>
            CollectPresent(naming, Directory.EnumerateFiles);

        /// <summary>同上；目录枚举委托仅供 <see cref="TryCollectPaths(string, Func{string, IEnumerable{string}}, out IReadOnlyList{string}, out VolumeCollectionState)"/> 的测试注入</summary>
        private static HashSet<int> CollectPresent(Naming naming, Func<string, IEnumerable<string>> enumerateFiles)
        {
            var present = new HashSet<int>();

            foreach (string path in enumerateFiles(naming.Directory))
            {
                string fileName = Path.GetFileName(path);

                if (naming.RarPart)
                {
                    if (TryParseRarPart(fileName, out string otherStem, out _, out int otherNumber)
                        && string.Equals(otherStem, naming.Stem, StringComparison.OrdinalIgnoreCase)
                        && IsSameName(fileName, naming.NameOf(otherNumber)))
                    {
                        present.Add(otherNumber);
                    }

                    continue;
                }

                if (TryParseNumericSuffix(fileName, out string stem, out _, out int number)
                    && string.Equals(stem, naming.Stem, StringComparison.OrdinalIgnoreCase)
                    && IsSameName(fileName, naming.NameOf(number)))
                {
                    present.Add(number);
                }
            }

            return present;
        }

        private static bool IsSameName(string left, string right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 去掉分卷序号后的名字：<c>SecretSplit.7z.001</c> → <c>SecretSplit.7z</c>、
        /// <c>SecretSplit.7z.0001</c> → <c>SecretSplit.7z</c>、<c>SecretSplit.part1.rar</c> → <c>SecretSplit</c>。
        /// <para>
        /// 给「解压目录命名」用：它必须和分卷识别同一套规则（2–9 位数字、<c>.partN.rar</c>），
        /// 各自写一份时会出现「.0001 能被识别成分卷、但目录名里序号没被剥掉」这种不一致。
        /// </para>
        /// </summary>
        internal static string StripVolumeSuffix(string fileName)
        {
            if (TryParseRarPart(fileName, out string rarStem, out _, out _))
            {
                return rarStem;
            }

            if (TryParseNumericSuffix(fileName, out string stem, out _, out _))
            {
                return stem;
            }

            return fileName;
        }

        /// <summary>解析 RAR 分卷名；<paramref name="number"/> 为卷号（是否首卷由调用方判断）</summary>
        private static bool TryParseRarPart(string fileName, out string stem, out int width, out int number)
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
            if (digits.Length > MaxNumericDigits
                || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            {
                return false;
            }

            stem = match.Groups["stem"].Value;
            width = digits.Length;
            return true;
        }
    }
}
