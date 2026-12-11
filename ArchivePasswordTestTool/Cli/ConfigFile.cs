using ArchivePasswordTestTool.Properties;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// -Config 文件的内容（驼峰键、允许注释与尾逗号）。
    /// <para>
    /// 只收录「手敲容易错、又不常变」的开关：字典集合、排序、目录过滤、日志与账本路径、
    /// 校验档位与严格退出码。凡是需要逐次微调的东西（-p、-Mask、-Range）刻意不进配置——
    /// 把一次性的候选写进文件，很快就会出现「配置文件里躺着三个月前的密码」。
    /// </para>
    /// <para>
    /// 路径类字段的相对路径一律相对<b>配置文件所在目录</b>解析：配置与字典/清单通常
    /// 放在一起，跟着文件走比跟着 CWD 走可预期。
    /// </para>
    /// </summary>
    internal sealed class ConfigFileDocument
    {
        /// <summary>字典文件或目录（等价于 -D，可多条）</summary>
        public List<string>? Dict { get; set; }

        /// <summary>字典顺序 given|name|size|hitrate（等价于 -DictOrder）</summary>
        public string? DictOrder { get; set; }

        /// <summary>文件名排除模式（等价于 -Exclude）</summary>
        public List<string>? Exclude { get; set; }

        /// <summary>归档扩展名白名单（等价于 -Ext）</summary>
        public string? Ext { get; set; }

        /// <summary>压缩包清单文件（等价于 -FileList）</summary>
        public string? FileList { get; set; }

        /// <summary>运行日志路径（等价于 -Log）</summary>
        public string? Log { get; set; }

        /// <summary>账本路径（等价于 -Json）</summary>
        public string? Json { get; set; }

        /// <summary>阶梯档位（等价于 -Effort）</summary>
        public string? Effort { get; set; }

        /// <summary>严格退出码（等价于 -StrictExitCodes）</summary>
        public bool? StrictExitCodes { get; set; }

        /// <summary>失败清单路径（等价于 -FailureLog）</summary>
        public string? FailureLog { get; set; }

        /// <summary>字典命中率历史文件（仅配置可用；默认 %LOCALAPPDATA%\ArchivePasswordTestTool\dict-history.json）</summary>
        public string? DictHistory { get; set; }
    }

    /// <summary>已加载的配置 + 其所在目录（用于解析相对路径）</summary>
    internal sealed record LoadedConfig(ConfigFileDocument Document, string BaseDirectory)
    {
        /// <summary>把配置里的相对路径按配置文件目录展开；空值返回 null</summary>
        public string? Resolve(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string trimmed = Arguments.NormalizePath(path);
            return Path.IsPathRooted(trimmed) ? trimmed : Path.GetFullPath(Path.Combine(BaseDirectory, trimmed));
        }

        /// <summary>解析路径列表（保持顺序，跳过空项）</summary>
        public List<string> ResolveList(IReadOnlyList<string>? paths)
        {
            var resolved = new List<string>();
            if (paths is null)
            {
                return resolved;
            }

            foreach (string path in paths)
            {
                string? full = Resolve(path);
                if (full is not null)
                {
                    resolved.Add(full);
                }
            }

            return resolved;
        }
    }

    /// <summary>
    /// -Config 读取与校验。三类失败都在参数阶段报错（exit 1）：
    /// 文件不存在、JSON 不合法/类型不对、含未知键。
    /// <para>
    /// 未知键必须报错而不是忽略：配置文件是显式指定的，拼错一个键名（<c>dictOrdre</c>）
    /// 若被静默忽略，用户会以为排序生效了，实际跑的是默认顺序——这类错误只有报错才看得见。
    /// </para>
    /// </summary>
    internal static class ConfigFile
    {
        /// <summary>允许的键（与 <see cref="ConfigFileDocument"/> 属性一一对应）</summary>
        private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "dict",
            "dictOrder",
            "exclude",
            "ext",
            "fileList",
            "log",
            "json",
            "effort",
            "strictExitCodes",
            "failureLog",
            "dictHistory",
        };

        private static readonly JsonDocumentOptions DocumentOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public static LoadedConfig Load(string path)
        {
            string full = Path.GetFullPath(Arguments.NormalizePath(path));
            if (!File.Exists(full))
            {
                throw new FileNotFoundException(string.Format(Resources.ConfigNotFound, full));
            }

            string text = File.ReadAllText(full, Encoding.UTF8);

            try
            {
                using JsonDocument parsed = JsonDocument.Parse(text, DocumentOptions);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException(string.Format(Resources.ConfigInvalid, full));
                }

                var unknown = parsed.RootElement.EnumerateObject()
                    .Select(property => property.Name)
                    .Where(name => !AllowedKeys.Contains(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (unknown.Length > 0)
                {
                    throw new ArgumentException(string.Format(Resources.ConfigUnknownKeys, string.Join(", ", unknown)));
                }

                ConfigFileDocument document =
                    JsonSerializer.Deserialize(text, ConfigJsonContext.Default.ConfigFileDocument)
                    ?? throw new ArgumentException(string.Format(Resources.ConfigInvalid, full));

                return new LoadedConfig(document, Path.GetDirectoryName(full)!);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException(string.Format(Resources.ConfigInvalid, full) + $" ({ex.Message})");
            }
        }
    }

    /// <summary>配置源生成：与账本同一套 camelCase 口径，AOT 下不依赖反射</summary>
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true)]
    [JsonSerializable(typeof(ConfigFileDocument))]
    internal partial class ConfigJsonContext : JsonSerializerContext
    {
    }
}
