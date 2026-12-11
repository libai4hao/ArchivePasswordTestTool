using ArchivePasswordTestTool.Properties;
using System.IO.Enumeration;
using System.Text;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 目录扫描的目标筛选（-Exclude / -Ext）：只作用于「扫目录」得到的候选，
    /// 不影响用户用 -F / -FileList 明确点名的文件。
    /// <para>
    /// 理由与「显式文件不做扩展名白名单」同源：点名是要真实结果，包括格式错误；
    /// 排除规则一旦也吃掉点名的文件，用户只能看到「什么都没做」，找不出是哪条规则干的。
    /// </para>
    /// </summary>
    internal sealed class ArchiveSelection
    {
        /// <summary>默认扩展名白名单（未给 -Ext 时）</summary>
        public static readonly IReadOnlyList<string> DefaultExtensions = [".7z", ".zip", ".rar", ".exe", ".001"];

        private readonly IReadOnlyList<string> excludePatterns;
        private readonly HashSet<string> extensions;

        public ArchiveSelection(IReadOnlyList<string> excludePatterns, IReadOnlyList<string> extensions)
        {
            this.excludePatterns = excludePatterns;
            this.extensions = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>未给任何筛选时的默认实例</summary>
        public static ArchiveSelection Default { get; } = new([], DefaultExtensions);

        /// <summary>允许的扩展名（用于提示与测试）</summary>
        public IReadOnlyCollection<string> Extensions => extensions;

        /// <summary>
        /// 解析 -Ext 的值：<c>7z,zip</c> / <c>.7z;.zip</c> / 多次出现合并。
        /// 空值报错而不是静默退回默认白名单——「我明明限定了 7z 却扫了 zip」很难自查。
        /// </summary>
        public static List<string> ParseExtensions(IEnumerable<string> values)
        {
            var extensions = new List<string>();

            foreach (string value in values)
            {
                foreach (string token in value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
                {
                    string extension = token.Trim().ToLowerInvariant();
                    if (!extension.StartsWith('.'))
                    {
                        extension = "." + extension;
                    }

                    if (extension.Length < 2 || extension.Contains('*') || extension.Contains('?')
                        || extension.Contains(Path.DirectorySeparatorChar)
                        || extension.Contains(Path.AltDirectorySeparatorChar))
                    {
                        throw new ArgumentException(string.Format(Resources.ExtInvalid, token));
                    }

                    extensions.Add(extension);
                }
            }

            if (extensions.Count == 0)
            {
                throw new ArgumentException(Resources.ExtRequired);
            }

            return extensions;
        }

        /// <summary>解析 -Exclude：分号分隔多模式；不含通配符时按「文件名包含」处理</summary>
        public static List<string> ParseExcludes(IEnumerable<string> values)
        {
            var patterns = new List<string>();

            foreach (string value in values)
            {
                foreach (string token in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string pattern = Arguments.NormalizePath(token);
                    if (pattern.Length == 0)
                    {
                        continue;
                    }

                    if (!pattern.Contains('*') && !pattern.Contains('?'))
                    {
                        pattern = "*" + pattern + "*";
                    }

                    patterns.Add(pattern);
                }
            }

            return patterns;
        }

        /// <summary>文件名是否命中排除模式（大小写不敏感，支持 * 与 ?）</summary>
        public bool IsExcluded(string fileName)
        {
            foreach (string pattern in excludePatterns)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 扩展名是否在允许集合内。分卷文件按「去掉数字后缀后的基础扩展名」判断：
        /// <c>-Ext 7z</c> 必须放行 <c>a.7z.001</c>，否则用户限定了格式反而一个分卷都扫不到。
        /// </summary>
        public bool AllowsExtension(string path)
        {
            string fileName = Path.GetFileName(path);

            if (VolumeSet.TryParseNumericSuffix(fileName, out string stem, out _, out _))
            {
                string volumeExtension = Path.GetExtension(stem);
                return extensions.Contains(volumeExtension) || extensions.Contains(".001");
            }

            return extensions.Contains(Path.GetExtension(fileName));
        }
    }

    /// <summary>
    /// 压缩包清单文件（-FileList）：一行一个路径，空行与 <c>#</c> 注释忽略，
    /// 相对路径相对<b>清单文件所在目录</b>解析（清单与包一起移动时仍然成立）。
    /// <para>
    /// 条目不存在即报错：清单的用途就是「这批包必须都处理」，静默跳过等于
    /// 让用户以为全部跑过。目录条目允许，按文件夹规则展开。
    /// </para>
    /// </summary>
    internal static class ArchiveFileList
    {
        public static List<string> Read(string path)
        {
            string full = Path.GetFullPath(Arguments.NormalizePath(path));
            if (!File.Exists(full))
            {
                throw new FileNotFoundException(string.Format(Resources.FileListNotFound, full));
            }

            string baseDirectory = Path.GetDirectoryName(full)!;
            var entries = new List<string>();

            foreach (string rawLine in File.ReadLines(full, Encoding.UTF8))
            {
                string line = Arguments.NormalizePath(rawLine);
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                string resolved = Path.IsPathRooted(line)
                    ? line
                    : Path.GetFullPath(Path.Combine(baseDirectory, line));

                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    throw new FileNotFoundException(string.Format(Resources.FileListEntryMissing, resolved, full));
                }

                entries.Add(resolved);
            }

            if (entries.Count == 0)
            {
                throw new FileNotFoundException(string.Format(Resources.FileListEmpty, full));
            }

            return entries;
        }
    }
}
