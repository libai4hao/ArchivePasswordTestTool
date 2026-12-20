using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>命令行参数解析的纯工具函数（Options.Parse 的输入解析边界）。</summary>
    internal static class OptionParsers
    {
        /// <summary>大小写不敏感的开关检测</summary>
        internal static bool HasFlag(string[] args, string name)
        {
            return args.Any(arg => arg.Equals("-" + name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// -Config 路径：给了旗标就必须有值（缺值按「文件不存在」报错，
        /// 而不是静默忽略整份配置——那会让用户以为配置生效了）。
        /// </summary>
        internal static string? ResolveConfigPath(string[] args)
        {
            if (!HasFlag(args, "Config"))
            {
                return null;
            }

            string path = Arguments.NormalizePath(Arguments.GetParameter(args, "Config", string.Empty));
            if (path.Length == 0)
            {
                throw new ArgumentException(string.Format(Resources.ConfigNotFound, path));
            }

            return Path.GetFullPath(path);
        }

        /// <summary>
        /// 压缩包输入：-F 的显式路径 + -FileList 清单条目（清单可省 -F）。
        /// 输入不存在即在参数阶段报错——批量任务里静默少跑一批包是最难发现的故障。
        /// </summary>
        internal static List<string> ParseArchiveInputs(string[] args, LoadedConfig? config)
        {
            var inputs = Arguments.GetParameters(args, "F")
                .Select(Arguments.NormalizePath)
                .Where(path => path.Length > 0)
                .ToList();

            if (inputs.Any(path => !File.Exists(path) && !Directory.Exists(path)))
            {
                throw new FileNotFoundException(Resources.ArchiveFileNotFound);
            }

            string? fileList = Arguments.GetParameter<string>(args, "FileList")
                ?? config?.Resolve(config.Document.FileList);

            if (fileList is not null)
            {
                inputs.AddRange(ArchiveFileList.Read(fileList));
            }

            if (inputs.Count == 0)
            {
                throw new FileNotFoundException(Resources.ArchiveFileNotFound);
            }

            return inputs;
        }

        /// <summary>
        /// -Json 路径校验：给了旗标就必须有可用的文件路径。
        /// 空值、指向已存在目录都在参数阶段报错——账本是无人值守场景的产物，
        /// 「跑完才发现没写出去」比启动即失败代价高得多。
        /// <paramref name="configPath"/> 是 -Config 里 json 键的值（CLI 未给 -Json 时生效）。
        /// </summary>
        internal static string? ParseJsonPath(string[] args, string? configPath = null)
        {
            if (!HasFlag(args, "Json") && configPath is null)
            {
                return null;
            }

            // 旗标缺值时 GetParameter 返回空串：这里统一按「需要路径」报错，而不是静默忽略
            string raw = HasFlag(args, "Json")
                ? Arguments.GetParameter(args, "Json", string.Empty)
                : configPath!;
            string path = Arguments.NormalizePath(raw);
            if (path.Length == 0)
            {
                throw new ArgumentException(Resources.JsonPathRequired);
            }

            if (Directory.Exists(path))
            {
                throw new ArgumentException(string.Format(Resources.JsonPathIsDirectory, path));
            }

            return path;
        }

        /// <summary>-Effort 优先，其次 APTT_EFFORT，再次配置文件；都缺省返回 null（按格式取默认档）</summary>
        internal static Effort? ParseEffortOption(string[] args, string? configEffort)
        {
            string? raw = Arguments.GetParameter<string>(args, "Effort")
                ?? Environment.GetEnvironmentVariable("APTT_EFFORT")
                ?? configEffort;
            return string.IsNullOrWhiteSpace(raw) ? null : Ladder.ParseEffort(raw);
        }

        /// <summary>可空浮点参数：缺省 null，给出但非法则抛出（exit 1）</summary>
        internal static double? ParseOptionalDouble(string[] args, string flag)
        {
            string? raw = Arguments.GetParameter<string>(args, flag);
            return raw is null ? null : double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 是否出现任一生成式候选参数开关（用于放行缺省 -D）。
        /// -Rules 刻意不在其中：它必须配 -D 才算完整（校验见 Parse）。
        /// </summary>
        internal static bool DetectGenerated(string[] args)
        {
            string[] flags = ["p", "Mask", "Range", "Incremental", "Builtin"];
            return args.Any(arg => flags.Any(flag => arg.Equals("-" + flag, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>可空整数参数：缺省返回 null，给出但非法则抛出（exit 1）</summary>
        internal static int? ParseOptionalInt(string[] args, string flag)
        {
            string? raw = Arguments.GetParameter<string>(args, flag);
            return raw is null ? null : int.Parse(raw);
        }

        /// <summary>
        /// -Range START END [WIDTH] [STEP]：读取旗标后最多 4 个非旗标 token。
        /// 负数 START（如 -5）不被误判为旗标（仅 '-' 后接字母才视为旗标）。
        /// </summary>
        internal static Options.RangeSpec? ParseRange(string[] args)
        {
            int idx = Array.FindIndex(args, a => a.Equals("-Range", StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var tokens = new List<string>();
            for (int i = idx + 1; i < args.Length && tokens.Count < 4; i++)
            {
                if (args[i].Length > 1 && args[i][0] == '-' && char.IsLetter(args[i][1]))
                {
                    break;
                }
                tokens.Add(args[i]);
            }

            if (tokens.Count < 2)
            {
                throw new ArgumentException("-Range needs START END");
            }

            long start = long.Parse(tokens[0]);
            long end = long.Parse(tokens[1]);
            int? width = tokens.Count >= 3 ? int.Parse(tokens[2]) : null;
            int step = tokens.Count >= 4 ? int.Parse(tokens[3]) : 1;
            return new Options.RangeSpec(start, end, width, step);
        }

        /// <summary>
        /// 解析 7z.dll 路径，优先级：已安装 7-Zip → 显式 -lib / 程序目录 7z.dll → 内嵌版。
        /// <para>
        /// 已安装的 7-Zip 排最前：不写盘，且用户自己更新过就跟着用新版。
        /// 内嵌版是“没装 7-Zip”的兜底（构建期内嵌，运行时解压到 %LOCALAPPDATA% 缓存），
        /// 使「下载单个 exe 即可用」成立。
        /// </para>
        /// <para>
        /// 显式 -lib 指向的文件不存在时**直接报错**，不会静默改用内嵌版——
        /// 那样会掩盖用户的配置错误。
        /// </para>
        /// 全部落空：报错 + 官方下载引导 + 等待确认再退出（避免 GUI 双击启动时
        /// 错误信息随控制台立即关闭而不可见；重定向输入时不等待、不阻塞）。
        /// </summary>
        internal static string ResolveSevenZipDll(string[] args)
        {
            // 诊断开关：跳过"已安装 7-Zip"，强制走内嵌版。
            // 用途 ① 验证内置 dll 本身可用；② 机器上装的 7-Zip 损坏/版本过旧时临时绕开。
            bool forceEmbedded = Environment.GetEnvironmentVariable("APTT_FORCE_EMBEDDED_7Z") == "1";

            // ① 系统已安装的 7-Zip
            string? installed = forceEmbedded ? null : SevenZip.LocateInstalledLibrary();
            if (installed is not null)
            {
                // 先真正加载一次再采信：只装了 32 位 7-Zip 的机器上，
                // Program Files (x86) 那个 dll 在 x64 进程里必然加载失败，
                // 不能因此让整个程序启动不起来 —— 继续走后面的内嵌版
                if (SevenZip.CanLoad(installed))
                {
                    AnsiConsole.MarkupLine(string.Format(Resources.UsingInstalledSevenZip, Ui.Escape(installed)));
                    return installed;
                }

                AnsiConsole.MarkupLine(string.Format(Resources.InstalledSevenZipUnusable, Ui.Escape(installed)));
            }

            // ② 显式 -lib，或程序目录下的 7z.dll（便携场景）
            string defaultPath = Path.Combine(Environment.CurrentDirectory, "7z.dll");
            bool libSpecified = Arguments.StartupParametersCheck(args, "lib");
            string explicitPath = Arguments.GetParameter(args, "lib", defaultPath).Replace("\"", "");

            if (File.Exists(explicitPath))
            {
                AnsiConsole.MarkupLine(string.Format(Resources.UsingSpecifiedSevenZipDll, Ui.Escape(explicitPath)));
                return explicitPath;
            }

            if (libSpecified)
            {
                // 用户明确指定了路径却不存在：报错而不是偷偷改用内嵌版
                throw new FileNotFoundException(string.Format(Resources.SevenZipDllNotFound, explicitPath));
            }

            // ③ 构建期内嵌的 7z.dll（解压到 %LOCALAPPDATA%\\ArchivePasswordTestTool\\native）
            string? embedded = EmbeddedSevenZip.TryExtractDll();
            if (embedded is not null)
            {
                AnsiConsole.MarkupLine(string.Format(Resources.UsingEmbeddedSevenZip, Ui.Escape(embedded)));
                return embedded;
            }

            // ④ 全部落空：官方下载引导 + 等待确认退出
            InstallerGuide.ShowMissingDllAndOfferInstall(Resources.SevenZipDllPathRequired);
            Environment.Exit(1);

            // 进程已在上一行终止；此处只为满足编译期的返回值检查
            return string.Empty;
        }

    }
}
