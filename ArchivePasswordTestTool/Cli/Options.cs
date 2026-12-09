using ArchivePasswordTestTool.Properties;
using Spectre.Console;

namespace ArchivePasswordTestTool
{
    /// <summary>
    /// 命令行参数解析结果
    /// </summary>
    internal sealed class Options
    {
        /// <summary>7z.dll 路径（空 = 未显式指定，由解析时回填为已安装路径或默认查找）</summary>
        public string SevenZipDllPath { get; init; } = string.Empty;

        /// <summary>密码字典路径（按出现顺序；多个字典会合并成一个有序队列）</summary>
        public IReadOnlyList<string> DictionaryPaths { get; init; } = [];

        /// <summary>压缩包或文件夹输入（按出现顺序；文件夹会在执行前递归展开）</summary>
        public IReadOnlyList<string> ArchiveInputs { get; init; } = [];

        /// <summary>在线服务地址（-Api 覆盖，默认 OnlineService.DefaultServiceUrl）</summary>
        public string OnlineServiceUrl { get; init; } = OnlineService.DefaultServiceUrl;

        /// <summary>测试前是否请求在线字典（默认开启，-NoQuery 关闭）</summary>
        public bool QueryOnline { get; init; }

        /// <summary>找到密码后是否回传（默认开启，-NoReport 关闭）</summary>
        public bool ReportOnline { get; init; }

        /// <summary>禁用 GPU/hashcat 加速（-NoGpu 或 APTT_GPU=0）</summary>
        public bool NoGpu { get; init; }

        /// <summary>破解后是否就地解压（默认开启，-NoExtract 或 APTT_EXTRACT=0 关闭）</summary>
        public bool ExtractEnabled { get; init; } = true;

        /// <summary>解压根目录（-X）；为空时用压缩包所在目录。实际解压到 根目录/压缩包名/</summary>
        public string? ExtractRoot { get; init; }

        /// <summary>目标非空时是否强行覆盖（-Overwrite）；逐文件覆盖，不清空目录</summary>
        public bool ExtractOverwrite { get; init; }

        /// <summary>非法成员是否整包失败（-StrictMembers）；默认跳过该成员</summary>
        public bool StrictMembers { get; init; }

        /// <summary>大小写不敏感的开关检测</summary>
        private static bool HasFlag(string[] args, string name)
        {
            return args.Any(arg => arg.Equals("-" + name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 解析工具参数：-lib（缺省回填已安装 7-Zip 或 CWD\7z.dll）、-D、-F。
        /// 解析顺序（启动流程微调）：① 先解析 7z.dll（交互模式也先验证 7z 环境，
        /// 缺失即时报错退出，避免白费引导输入）→ ② 再取得密码字典与压缩包路径
        /// （无参数时交互引导拖入，带参时 -D/-F 校验）。
        /// 带参启动缺失参数值抛 FileNotFoundException（E2E 锁定 exit 1）。
        /// </summary>
        public static Options Parse(string[] args)
        {
            // ① 解析 7z.dll：已安装 → CWD\7z.dll → -lib；全部缺失即时报错等待确认退出
            string dllPath = ResolveSevenZipDll(args);

            // ② 取得密码字典与压缩包路径：无参数启动走交互引导（可一次拖入多个）
            IReadOnlyList<string> dictionaryPaths;
            IReadOnlyList<string> archiveInputs;
            if (args.Length == 0)
            {
                (dictionaryPaths, archiveInputs) = InteractivePrompts.AskBatchInputs();
            }
            else
            {
                dictionaryPaths = ParsePathList(args, "D", allowDirectory: false, Resources.DictionaryFileNotFound);
                archiveInputs = ParsePathList(args, "F", allowDirectory: true, Resources.ArchiveFileNotFound);
            }

            return new Options
            {
                SevenZipDllPath = dllPath,
                DictionaryPaths = dictionaryPaths,
                ArchiveInputs = archiveInputs,
                OnlineServiceUrl = Arguments.GetParameter(args, "Api", OnlineService.DefaultServiceUrl).Replace("\"", "").Trim().TrimEnd('/'),
                QueryOnline = !HasFlag(args, "NoQuery"),
                ReportOnline = !HasFlag(args, "NoReport"),
                NoGpu = HasFlag(args, "NoGpu")
                    || Environment.GetEnvironmentVariable("APTT_GPU") == "0",
                ExtractEnabled = !HasFlag(args, "NoExtract")
                    && Environment.GetEnvironmentVariable("APTT_EXTRACT") != "0",
                ExtractRoot = Arguments.GetParameter<string>(args, "X"),
                ExtractOverwrite = HasFlag(args, "Overwrite"),
                StrictMembers = HasFlag(args, "StrictMembers"),
            };
        }

        /// <summary>
        /// 解压目录名：取压缩包名去掉末尾扩展名；分卷先剥序号后缀（.001 / .part1）再去扩展名。
        /// 例：Secret.7z → Secret；SecretSplit.7z.001 → SecretSplit；SecretSfx.exe → SecretSfx。
        /// </summary>
        public static string ArchiveStem(string archivePath)
        {
            string name = Path.GetFileName(archivePath);

            // 分卷序号后缀：.001 / .01（2-3 位纯数字）
            int dot = name.LastIndexOf('.');
            if (dot > 0)
            {
                string suffix = name[(dot + 1)..];
                if (suffix.Length is 2 or 3 && suffix.All(char.IsAsciiDigit))
                {
                    name = name[..dot];
                }
            }

            // RAR 分卷：.part1.rar → 剥 .part1
            int partIdx = name.LastIndexOf(".part", StringComparison.OrdinalIgnoreCase);
            if (partIdx > 0)
            {
                string between = name[(partIdx + ".part".Length)..];
                int nextDot = between.IndexOf('.');
                string digits = nextDot >= 0 ? between[..nextDot] : between;
                if (digits.Length > 0 && digits.All(char.IsAsciiDigit))
                {
                    name = name[..partIdx] + (nextDot >= 0 ? between[nextDot..] : string.Empty);
                }
            }

            return Path.GetFileNameWithoutExtension(name);
        }

        /// <summary>
        /// 读取可重复出现的路径参数（-D / -F）。任一值缺失或类型不符即按"参数错误"抛出，
        /// 与单值时代的 E2E 语义保持一致：exit 1，且错误信息不依赖具体路径。
        /// </summary>
        private static List<string> ParsePathList(string[] args, string flag, bool allowDirectory, string notFoundMessage)
        {
            var paths = Arguments.GetParameters(args, flag)
                .Select(Arguments.NormalizePath)
                .Where(path => path.Length > 0)
                .ToList();

            if (paths.Count == 0 || paths.Any(path => !PathExists(path, allowDirectory)))
            {
                throw new FileNotFoundException(notFoundMessage);
            }

            return paths;
        }

        /// <summary>字典必须是文件；压缩包既可以是文件，也可以是待展开的文件夹</summary>
        private static bool PathExists(string path, bool allowDirectory)
        {
            return File.Exists(path) || (allowDirectory && Directory.Exists(path));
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
        private static string ResolveSevenZipDll(string[] args)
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
