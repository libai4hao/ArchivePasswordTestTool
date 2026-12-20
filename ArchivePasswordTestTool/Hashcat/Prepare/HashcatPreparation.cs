namespace ArchivePasswordTestTool.Hashcat
{
    /// <summary>攻击类型：字典（<c>-a 0</c>）或掩码（<c>-a 3</c>）</summary>
    internal enum HashcatAttackKind
    {
        Dictionary,
        Mask,
    }

    /// <summary>交给 hashcat 的一组输入：hash 文件 + 攻击参数 + 模式 + 编码约定</summary>
    internal sealed class HashcatInputs
    {
        public required HashcatMode Mode { get; init; }

        /// <summary>含单行 hash 的文件路径</summary>
        public required string HashFilePath { get; init; }

        public HashcatAttackKind Attack { get; init; } = HashcatAttackKind.Dictionary;

        /// <summary>字典路径（<see cref="HashcatAttackKind.Dictionary"/> 时必填，必须是绝对路径）</summary>
        public string? DictionaryPath { get; init; }

        /// <summary>掩码字符串（<see cref="HashcatAttackKind.Mask"/> 时必填）</summary>
        public string? Mask { get; init; }

        /// <summary>自定义字符集，最多 4 项，下标 0..3 对应 hashcat 的 <c>-1..-4</c>；空串表示未使用</summary>
        public IReadOnlyList<string>? CustomCharsets { get; init; }

        /// <summary>候选数（字典条数或掩码键空间），用于进度显示</summary>
        public long PasswordCount { get; init; }

        /// <summary>传给 <c>--encoding-from</c> 的值（仅字典攻击）</summary>
        public string? EncodingFrom { get; init; }

        public bool IsMask => Attack == HashcatAttackKind.Mask;
    }

    /// <summary>
    /// 把归档 + 字典准备成 hashcat 可直接消费的输入：hash 文件、字典文件、模式编号。
    /// <para>
    /// 这是 hashcat 后端的「地基」：它不负责下载 hashcat、不负责调用它，只负责保证
    /// <b>交给 hashcat 的输入是对的</b>。这一层做错的表现极其隐蔽（hashcat 不报错，只是找不到密码），
    /// 所以它必须能被单独测试，也必须能在没有 hashcat 的机器上跑。
    /// </para>
    /// </summary>
    internal static class HashcatPreparation
    {
        /// <summary>含单行 hash 的文件名</summary>
        public const string HashFileName = "hash.txt";

        /// <summary>
        /// 只写 hash 文件（不准备字典）。供字典与掩码两条路径共用。
        /// 返回 <see langword="false"/> 时 <paramref name="hashPath"/> 为 <see langword="null"/>，不写任何文件。
        /// </summary>
        public static bool TryWriteHashFile(HashcatExport export, string outputDirectory, out string? hashPath)
        {
            hashPath = null;

            if (!export.IsSupported || export.HashLine is null)
            {
                return false;
            }

            Directory.CreateDirectory(outputDirectory);
            string path = Path.Combine(outputDirectory, HashFileName);
            File.WriteAllText(path, export.HashLine + "\n", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            hashPath = path;
            return true;
        }

        /// <summary>
        /// 尝试准备字典攻击输入。归档无法导出或字典为空时返回 <see cref="HashcatExportStatus.Unsupported"/> 且不写任何文件。
        /// </summary>
        public static HashcatExport TryPrepare(
            IReadOnlyList<string> volumePaths,
            ArchiveInfo info,
            string dictionaryPath,
            string outputDirectory,
            out HashcatInputs? inputs)
        {
            inputs = null;

            HashcatExport export = HashcatExporter.TryExport(volumePaths, info);
            return TryPrepareDictionary(export, dictionaryPath, outputDirectory, out inputs);
        }

        /// <summary>
        /// 由<b>已导出</b>的 hash 准备字典攻击输入（不重新导出归档）。
        /// </summary>
        public static HashcatExport TryPrepareDictionary(
            HashcatExport export,
            string dictionaryPath,
            string outputDirectory,
            out HashcatInputs? inputs)
        {
            inputs = null;

            if (!export.IsSupported || export.HashLine is null)
            {
                return export;
            }

            if (!TryWriteHashFile(export, outputDirectory, out string? hashPath) || hashPath is null)
            {
                return export;
            }

            HashcatDictionaryResult dictionary = HashcatDictionaryFile.Prepare(dictionaryPath, outputDirectory);
            if (dictionary.PasswordCount == 0)
            {
                // 空字典交给 hashcat 只会立刻退出并输出 "Exhausted"，但用户看到的是「跑完了没找到」。
                // 这种情形要单独说清楚是字典本身为空。
                return HashcatExport.Unsupported(HashcatUnsupportedReason.NoVerifiableStream, "字典里没有任何可用密码。");
            }

            inputs = new HashcatInputs
            {
                Mode = export.Mode,
                HashFilePath = hashPath,

                // 必须是绝对路径：hashcat 的工作目录被固定成它自己的安装目录
                // （它按相对路径找 modules/ 与 OpenCL/），用户给的相对路径在那里会解析失败。
                // 干净的 UTF-8 字典不会被重写，返回的就是用户原始路径——正是这一条会踩到。
                DictionaryPath = Path.GetFullPath(dictionary.Path),
                PasswordCount = dictionary.PasswordCount,
                EncodingFrom = dictionary.EncodingFrom,
            };

            return export;
        }

        /// <summary>
        /// 由已导出的 hash 准备掩码攻击输入（<c>-a 3</c>，不落字典）。
        /// </summary>
        public static HashcatExport TryPrepareMask(
            HashcatExport export,
            string mask,
            IReadOnlyList<string>? customCharsets,
            long keyspace,
            string outputDirectory,
            out HashcatInputs? inputs)
        {
            inputs = null;

            if (!export.IsSupported || export.HashLine is null)
            {
                return export;
            }

            if (string.IsNullOrEmpty(mask))
            {
                return HashcatExport.Unsupported(HashcatUnsupportedReason.NoVerifiableStream, "掩码为空。");
            }

            if (!TryWriteHashFile(export, outputDirectory, out string? hashPath) || hashPath is null)
            {
                return export;
            }

            var sets = new string[4];
            for (int i = 0; i < sets.Length; i++)
            {
                sets[i] = customCharsets is not null && i < customCharsets.Count ? customCharsets[i] ?? string.Empty : string.Empty;
            }

            inputs = new HashcatInputs
            {
                Mode = export.Mode,
                HashFilePath = hashPath,
                Attack = HashcatAttackKind.Mask,
                Mask = mask,
                CustomCharsets = sets,
                PasswordCount = keyspace > 0 ? keyspace : 0,
            };

            return export;
        }
    }
}