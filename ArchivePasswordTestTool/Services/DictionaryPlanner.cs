using ArchivePasswordTestTool.Properties;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArchivePasswordTestTool
{
    /// <summary>字典顺序（-DictOrder）</summary>
    internal enum DictionaryOrder
    {
        /// <summary>命令行/目录内的自然顺序（默认）</summary>
        Given,

        /// <summary>按文件名升序</summary>
        Name,

        /// <summary>按体积升序（小字典先跑，便宜的命中先拿到）</summary>
        Size,

        /// <summary>按历史命中率降序（未知命中率排最后）</summary>
        HitRate,
    }

    /// <summary>
    /// 字典集合的展开与排序：<c>-D</c> 既可以是文件也可以是目录。
    /// <para>
    /// 目录规则：递归收集 <c>*.txt</c>（与 aptt 一致），按文件名 → 全路径排序后追加，
    /// 保持「先给先读」的语义——命令行上的先后优先级高于目录内部顺序。
    /// 只认 <c>.txt</c> 而不是「所有文件」：字典目录里常见的 <c>.md</c> 说明、
    /// <c>.bak</c> 备份被当字典读进去，代价是几百万条垃圾候选。
    /// </para>
    /// <para>
    /// 去重按全路径（大小写不敏感）：同一份字典既写 <c>-D</c> 又落在 <c>-D</c> 目录里时
    /// 只读一次。排序是稳定排序，同键元素保持给定顺序。
    /// </para>
    /// </summary>
    internal static class DictionaryPlanner
    {
        /// <summary>目录扫描认的扩展名</summary>
        private const string DictionaryPattern = "*.txt";

        /// <summary>默认命中率历史文件（LocalAppData 下按产品名分目录）</summary>
        public static string DefaultHistoryPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ArchivePasswordTestTool",
            "dict-history.json");

        public static DictionaryOrder ParseOrder(string? value)
        {
            return (value ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "" or "given" => DictionaryOrder.Given,
                "name" => DictionaryOrder.Name,
                "size" => DictionaryOrder.Size,
                "hitrate" or "hit-rate" => DictionaryOrder.HitRate,
                _ => throw new ArgumentException(string.Format(Resources.DictOrderInvalid, value)),
            };
        }

        /// <summary>
        /// 展开并排序 -D 输入。目录里一个 .txt 都没有时按「字典路径无效」报错，
        /// 而不是带着空字典继续跑（那会把「没有候选」误报成「密码不在字典里」）。
        /// </summary>
        public static List<string> Resolve(
            IReadOnlyList<string> rawPaths, DictionaryOrder order, DictHistory? history)
        {
            var files = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in rawPaths)
            {
                string path = Path.GetFullPath(Arguments.NormalizePath(raw));

                if (Directory.Exists(path))
                {
                    List<string> collected = CollectDirectory(path);
                    if (collected.Count == 0)
                    {
                        throw new FileNotFoundException(string.Format(Resources.DictDirectoryEmpty, path));
                    }

                    foreach (string file in collected)
                    {
                        if (seen.Add(file))
                        {
                            files.Add(file);
                        }
                    }

                    continue;
                }

                if (seen.Add(path))
                {
                    files.Add(path);
                }
            }

            return Sort(files, order, history);
        }

        /// <summary>递归收集目录下的 .txt；无权访问的子目录跳过而不是整批失败</summary>
        private static List<string> CollectDirectory(string directory)
        {
            var files = new List<string>();
            CollectInto(directory, files);

            files.Sort((left, right) =>
            {
                int byName = string.Compare(
                    Path.GetFileName(left), Path.GetFileName(right), StringComparison.OrdinalIgnoreCase);
                return byName != 0
                    ? byName
                    : string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
            });

            return files;
        }

        private static void CollectInto(string directory, List<string> files)
        {
            try
            {
                files.AddRange(Directory.EnumerateFiles(directory, DictionaryPattern));
            }
            catch (Exception)
            {
                return;
            }

            IEnumerable<string> subdirectories;
            try
            {
                subdirectories = Directory.EnumerateDirectories(directory);
            }
            catch (Exception)
            {
                return;
            }

            foreach (string subdirectory in subdirectories)
            {
                // 目录联接/符号链接不跟随：与归档扫描同一理由（可能成环）
                try
                {
                    if (File.GetAttributes(subdirectory).HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }
                }
                catch (Exception)
                {
                    continue;
                }

                CollectInto(subdirectory, files);
            }
        }

        private static List<string> Sort(List<string> files, DictionaryOrder order, DictHistory? history)
        {
            IOrderedEnumerable<string> sorted = order switch
            {
                DictionaryOrder.Name => files
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase),

                // 体积升序：拿不到长度按 0 处理（读不了的文件留给打开时报错）
                DictionaryOrder.Size => files
                    .OrderBy(SafeLength)
                    .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase),

                DictionaryOrder.HitRate => files
                    .OrderByDescending(path => history?.Rate(path) ?? 0)
                    .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase),

                _ => files.OrderBy(_ => 0),
            };

            return [.. sorted];
        }

        private static long SafeLength(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    /// <summary>单份字典的历史统计</summary>
    internal sealed class DictHistoryEntry
    {
        /// <summary>参与过的目标数</summary>
        public int Runs { get; set; }

        /// <summary>命中次数（该字典里含有最终找到的密码）</summary>
        public int Hits { get; set; }
    }

    /// <summary>命中率历史文件（-DictOrder hitrate 的数据源）</summary>
    internal sealed class DictHistoryDocument
    {
        public int Version { get; set; } = 1;

        /// <summary>键是规范化后的全路径（小写），值是该字典的统计</summary>
        public Dictionary<string, DictHistoryEntry> Entries { get; set; } = [];
    }

    /// <summary>
    /// 字典命中率历史：只在 <c>-DictOrder hitrate</c> 时读写，其余模式完全不落盘。
    /// <para>
    /// 为什么不总是记录：这个文件会长期保留「用户机器上有哪些字典、跑过哪些包」，
    /// 属于行为痕迹。默认不写，用户显式要求按命中率排序时才需要这份数据。
    /// </para>
    /// <para>
    /// 命中归属：一次任务里密码命中 wordlist 阶段时，逐份字典流式查找该密码，
    /// 第一个包含它的字典记一次 hit（读文件只发生在命中时，且找到即停）。
    /// 所有参与的字典都记一次 run，因此 hitrate = hits / runs。
    /// </para>
    /// </summary>
    internal sealed class DictHistory
    {
        private readonly string path;
        private readonly Dictionary<string, DictHistoryEntry> entries;
        private bool dirty;

        private DictHistory(string path, Dictionary<string, DictHistoryEntry> entries)
        {
            this.path = path;
            this.entries = entries;
        }

        /// <summary>历史文件路径</summary>
        public string Path => path;

        /// <summary>读取历史；文件缺失或损坏都当作空历史（排序退化为按名字），不阻塞主流程</summary>
        public static DictHistory Load(string path)
        {
            string full = System.IO.Path.GetFullPath(path);

            try
            {
                if (!File.Exists(full))
                {
                    return new DictHistory(full, new Dictionary<string, DictHistoryEntry>(StringComparer.Ordinal));
                }

                var document = JsonSerializer.Deserialize(
                    File.ReadAllText(full, Encoding.UTF8), DictHistoryJsonContext.Default.DictHistoryDocument);

                var entries = new Dictionary<string, DictHistoryEntry>(StringComparer.Ordinal);
                if (document is not null)
                {
                    foreach (var (key, value) in document.Entries)
                    {
                        entries[Normalize(key)] = value;
                    }
                }

                return new DictHistory(full, entries);
            }
            catch (Exception)
            {
                // 损坏的历史文件不该让整次任务失败：丢掉数据重新积累即可
                return new DictHistory(full, new Dictionary<string, DictHistoryEntry>(StringComparer.Ordinal));
            }
        }

        /// <summary>命中率（0..1）；没有记录返回 0</summary>
        public double Rate(string dictionaryPath)
        {
            if (!entries.TryGetValue(Normalize(dictionaryPath), out DictHistoryEntry? entry) || entry.Runs <= 0)
            {
                return 0;
            }

            return (double)entry.Hits / entry.Runs;
        }

        /// <summary>为每个参与的字典记一次 run</summary>
        public void RecordRuns(IReadOnlyList<string> dictionaryPaths)
        {
            foreach (string path in dictionaryPaths)
            {
                Entry(path).Runs++;
                dirty = true;
            }
        }

        /// <summary>为命中的字典记一次 hit（找不到归属时调用方应跳过）</summary>
        public void RecordHit(string dictionaryPath)
        {
            Entry(dictionaryPath).Hits++;
            dirty = true;
        }

        /// <summary>落盘（原子改名）。写失败静默：历史只是排序优化，不该打断测密</summary>
        public void Save()
        {
            if (!dirty)
            {
                return;
            }

            try
            {
                string? directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var document = new DictHistoryDocument
                {
                    Entries = entries.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                };

                string json = JsonSerializer.Serialize(document, DictHistoryJsonContext.Default.DictHistoryDocument);
                string temporary = $"{path}.{Environment.ProcessId}.tmp";
                File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporary, path, overwrite: true);
                dirty = false;
            }
            catch (Exception)
            {
                // 忽略：下次运行仍可继续积累（内存里的统计已生效于本轮排序）
            }
        }

        private DictHistoryEntry Entry(string dictionaryPath)
        {
            string key = Normalize(dictionaryPath);
            if (!entries.TryGetValue(key, out DictHistoryEntry? entry))
            {
                entry = new DictHistoryEntry();
                entries[key] = entry;
            }

            return entry;
        }

        private static string Normalize(string dictionaryPath)
        {
            try
            {
                return System.IO.Path.GetFullPath(dictionaryPath).ToLower(CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return dictionaryPath.ToLower(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>命中率历史的源生成（AOT 安全）</summary>
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true)]
    [JsonSerializable(typeof(DictHistoryDocument))]
    internal partial class DictHistoryJsonContext : JsonSerializerContext
    {
    }
}
