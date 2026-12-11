using ArchivePasswordTestTool.Candidates;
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

        /// <summary>
        /// 是否把归档数据单独拷成 <c>&lt;名称&gt;[clean]&lt;扩展名&gt;</c>（-SeparateArchive）。
        /// 默认关闭：测密不需要它（7-Zip 自己跳过前置与尾随数据），而写出一份副本属于用户该自己决定的磁盘开销。
        /// </summary>
        public bool SeparateArchive { get; init; }

        /// <summary>找到密码后是否回传（默认开启，-NoReport 关闭）</summary>
        public bool ReportOnline { get; init; }

        /// <summary>禁用 GPU/hashcat 加速（-NoGpu 或 APTT_GPU=0）</summary>
        public bool NoGpu { get; init; }

        /// <summary>
        /// 快筛把字典判完之后是否仍做一次完整解密复核（-FallbackFullDecode）。
        /// <para>
        /// 默认关闭：签名判错的前提是「正确密码解出的首块带已知文件格式魔数」，
        /// 归档里扩展名与实际内容不符时会漏掉正确答案；而复核要付整个字典的解密代价。
        /// 无人值守且不能接受漏判时再打开。
        /// </para>
        /// </summary>
        public bool FallbackFullDecode { get; init; }

        /// <summary>破解后是否就地解压（默认开启，-NoExtract 或 APTT_EXTRACT=0 关闭）</summary>
        public bool ExtractEnabled { get; init; } = true;

        /// <summary>解压根目录（-X）；为空时用压缩包所在目录。实际解压到 根目录/压缩包名/</summary>
        public string? ExtractRoot { get; init; }

        /// <summary>目标非空时是否强行覆盖（-Overwrite）；逐文件覆盖，不清空目录</summary>
        public bool ExtractOverwrite { get; init; }

        /// <summary>非法成员是否整包失败（-StrictMembers）；默认跳过该成员</summary>
        public bool StrictMembers { get; init; }

        // ---- S3 候选生成参数（v3 §6.2）----

        /// <summary>-p（可重复）：字面候选，按给定顺序最先尝试</summary>
        public IReadOnlyList<string> LiteralPasswords { get; init; } = [];

        /// <summary>-Mask：hashcat 风格掩码（?l?u?d?s?a?h?H?b?1..?4??）</summary>
        public string? Mask { get; init; }

        /// <summary>-Charset1..4：自定义字符集，对应掩码 ?1..?4</summary>
        public string?[] CustomCharsets { get; init; } = new string?[4];

        /// <summary>-Range START END [WIDTH] [STEP]：数值区间（含端点）</summary>
        public RangeSpec? Range { get; init; }

        /// <summary>-Incremental MAXLEN：增量穷举最大长度（1..MAXLEN，硬上限 12）</summary>
        public int? IncrementalMaxLen { get; init; }

        /// <summary>
        /// -Charset：增量字符集（缺省数字在前、后接小写字母，即 0-9a-z；
        /// 与 deep 档 incremental-4 阶段使用的字符集保持同一顺序）
        /// </summary>
        public string? IncrementalCharset { get; init; }

        /// <summary>缺省增量字符集（顺序即产出顺序：数字在前）</summary>
        public const string DefaultIncrementalCharset = "0123456789abcdefghijklmnopqrstuvwxyz";

        /// <summary>-MinLen：增量最小长度（默认 1）</summary>
        public int IncrementalMinLen { get; init; } = 1;

        /// <summary>-Rules（可重复）：词表规则变换 lower/upper/capitalize/leet</summary>
        public IReadOnlyList<string> Rules { get; init; } = [];

        /// <summary>-Builtin（可重复）：内置库 common/common-zh/keyboard/all</summary>
        public IReadOnlyList<string> Builtins { get; init; } = [];

        /// <summary>
        /// 是否指定了任一生成式候选参数（无 -D 时据此放行并构建源）。
        /// -Rules 不在其中：它只作用于字典阶段（否则没有任何可变换的词），
        /// 单独给出时必须报参数错误，这些在 <see cref="Parse"/> 里单独校验。
        /// </summary>
        public bool HasGeneratedCandidates =>
            LiteralPasswords.Count > 0 || Mask is not null || Range is not null
            || IncrementalMaxLen is not null || Builtins.Count > 0;

        // ---- S4 阶梯 / 预算 / 校验 / 失败清单参数（v3 §4.6）----

        /// <summary>-Effort / APTT_EFFORT：阶梯档位；null = 按格式取默认</summary>
        public Effort? Effort { get; init; }

        /// <summary>-NoFallback：只跑显式候选，不升级阶梯</summary>
        public bool NoFallback { get; init; }

        /// <summary>-Budget：全局预算（秒），从首阶段计时</summary>
        public double? BudgetSeconds { get; init; }

        /// <summary>-Expect：期望密码，不一致记 PasswordMismatch 且 exit 1</summary>
        public string? Expect { get; init; }

        /// <summary>-ExpectFile：期望答案文件（一行「文件名 密码」）</summary>
        public string? ExpectFile { get; init; }

        /// <summary>-FailureLog：失败清单 JSONL 路径（缺省 &lt;目标目录&gt;/aptt-failures.jsonl）</summary>
        public string? FailureLogPath { get; init; }

        /// <summary>-NoFailureLog：关闭失败清单</summary>
        public bool NoFailureLog { get; init; }

        /// <summary>
        /// -Json：结构化账本（JSON）输出路径。与 <c>&lt;名称&gt;[results].txt</c> **并存**，
        /// 不替换：txt 给人看，账本给脚本/jq 看；两者都由同一个 TestOutcome 生成。
        /// </summary>
        public string? JsonPath { get; init; }

        /// <summary>
        /// -StrictExitCodes：细分退出码 0 全命中 / 1 部分命中 / 2 全未命中 / 3 运行或校验错误。
        /// 默认关闭——既有语义是「正常跑完即 0（含未找到）」，计划任务与脚本依赖它判断
        /// 「任务是否执行完毕」；静默改变这层含义会让别人的定时任务悄悄错判。
        /// </summary>
        public bool StrictExitCodes { get; init; }

        /// <summary>-Range 解析结果</summary>
        public sealed record RangeSpec(long Start, long End, int? Width, int Step);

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

            // -Json 必须带可写文件路径：目录或空值在参数阶段报错，避免跑完一轮才发现
            // 账本根本没落盘（那正是无人值守最需要它的场景）
            string? jsonPath = ParseJsonPath(args);

            // -ExpectFile 在校验路径前先取出：两条分支（交互/带参）共用，带参分支会校验存在性
            string? expectFile = Arguments.GetParameter<string>(args, "ExpectFile");

            // ② 取得密码字典与压缩包路径：无参数启动走交互引导（可一次拖入多个）
            IReadOnlyList<string> dictionaryPaths;
            IReadOnlyList<string> archiveInputs;
            if (args.Length == 0)
            {
                (dictionaryPaths, archiveInputs) = InteractivePrompts.AskBatchInputs();
            }
            else
            {
                // 指定了生成式候选参数时 -D 可缺省（掩码/区间/增量/内置库等无需字典文件）；
                // 否则维持旧语义：缺 -D 或路径不存在即 exit 1
                bool hasGenerated = DetectGenerated(args);
                var dictRaw = Arguments.GetParameters(args, "D")
                    .Select(Arguments.NormalizePath)
                    .Where(path => path.Length > 0)
                    .ToList();

                // -Rules 是词表规则变换，只能作用于 -D 的词表：单独给出既没有可变换的词，
                // 也不产生任何候选，因此在参数阶段就报错，而不是留到 Ladder.Build 抛「无候选源」。
                var rules = Arguments.GetParameters(args, "Rules");
                if (rules.Count > 0 && dictRaw.Count == 0)
                {
                    throw new ArgumentException(Resources.RulesRequireDictionary);
                }

                if ((dictRaw.Count == 0 && !hasGenerated) || dictRaw.Any(path => !File.Exists(path)))
                {
                    throw new FileNotFoundException(Resources.DictionaryFileNotFound);
                }

                dictionaryPaths = dictRaw;
                archiveInputs = ParsePathList(args, "F", allowDirectory: true, Resources.ArchiveFileNotFound);

                // -ExpectFile 指向不存在的文件时若静默跳过校验，「校验通过」就变成假象
                // （与 -D/-F 同样在参数阶段报错；运行期 Runner 仍保留一次存在性判断，
                //  覆盖「解析后文件被删」的竞态）。
                if (expectFile is not null)
                {
                    expectFile = Arguments.NormalizePath(expectFile);
                    if (expectFile.Length == 0 || !File.Exists(expectFile))
                    {
                        throw new FileNotFoundException(string.Format(Resources.ExpectFileNotFound, expectFile));
                    }

                    // 文件存在但一行可用的都没有（全空行、缺分隔符、空密码）：同样在启动阶段报错。
                    // 放过去的话每个包都会「没有期望值 → 不校验」，用户看到的却是正常跑完的结果。
                    if (!ExpectAnswers.TryLoad(expectFile, out ExpectAnswers answers))
                    {
                        throw new FileNotFoundException(string.Format(Resources.ExpectFileNotFound, expectFile));
                    }

                    if (answers.Count == 0)
                    {
                        throw new InvalidOperationException(string.Format(Resources.ExpectFileNoEntries, expectFile));
                    }
                }
            }

            return new Options
            {
                SevenZipDllPath = dllPath,
                DictionaryPaths = dictionaryPaths,
                ArchiveInputs = archiveInputs,
                OnlineServiceUrl = Arguments.GetParameter(args, "Api", OnlineService.DefaultServiceUrl).Replace("\"", "").Trim().TrimEnd('/'),
                QueryOnline = !HasFlag(args, "NoQuery"),
                ReportOnline = !HasFlag(args, "NoReport"),
                SeparateArchive = HasFlag(args, "SeparateArchive"),
                FallbackFullDecode = HasFlag(args, "FallbackFullDecode"),
                NoGpu = HasFlag(args, "NoGpu")
                    || Environment.GetEnvironmentVariable("APTT_GPU") == "0",
                ExtractEnabled = !HasFlag(args, "NoExtract")
                    && Environment.GetEnvironmentVariable("APTT_EXTRACT") != "0",
                ExtractRoot = Arguments.GetParameter<string>(args, "X"),
                ExtractOverwrite = HasFlag(args, "Overwrite"),
                StrictMembers = HasFlag(args, "StrictMembers"),
                LiteralPasswords = Arguments.GetParameters(args, "p"),
                Mask = Arguments.GetParameter<string>(args, "Mask"),
                CustomCharsets =
                [
                    Arguments.GetParameter<string>(args, "Charset1"),
                    Arguments.GetParameter<string>(args, "Charset2"),
                    Arguments.GetParameter<string>(args, "Charset3"),
                    Arguments.GetParameter<string>(args, "Charset4"),
                ],
                Range = ParseRange(args),
                IncrementalMaxLen = ParseOptionalInt(args, "Incremental"),
                IncrementalCharset = Arguments.GetParameter<string>(args, "Charset"),
                IncrementalMinLen = Arguments.GetParameter(args, "MinLen", 1),
                Rules = Arguments.GetParameters(args, "Rules"),
                Builtins = Arguments.GetParameters(args, "Builtin"),
                Effort = ParseEffortOption(args),
                NoFallback = HasFlag(args, "NoFallback"),
                BudgetSeconds = ParseOptionalDouble(args, "Budget"),
                Expect = Arguments.GetParameter<string>(args, "Expect"),
                ExpectFile = expectFile,
                FailureLogPath = Arguments.GetParameter<string>(args, "FailureLog"),
                NoFailureLog = HasFlag(args, "NoFailureLog"),
                JsonPath = jsonPath,
                StrictExitCodes = HasFlag(args, "StrictExitCodes"),
            };
        }

        /// <summary>
        /// -Json 路径校验：给了旗标就必须有可用的文件路径。
        /// 空值、指向已存在目录都在参数阶段报错——账本是无人值守场景的产物，
        /// 「跑完才发现没写出去」比启动即失败代价高得多。
        /// </summary>
        internal static string? ParseJsonPath(string[] args)
        {
            if (!HasFlag(args, "Json"))
            {
                return null;
            }

            // 旗标缺值时 GetParameter 返回空串：这里统一按「需要路径」报错，而不是静默忽略
            string path = Arguments.NormalizePath(Arguments.GetParameter(args, "Json", string.Empty));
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

        /// <summary>-Effort 优先，其次 APTT_EFFORT；都缺省返回 null（按格式取默认档）</summary>
        private static Effort? ParseEffortOption(string[] args)
        {
            string? raw = Arguments.GetParameter<string>(args, "Effort")
                ?? Environment.GetEnvironmentVariable("APTT_EFFORT");
            return string.IsNullOrWhiteSpace(raw) ? null : Ladder.ParseEffort(raw);
        }

        /// <summary>可空浮点参数：缺省 null，给出但非法则抛出（exit 1）</summary>
        private static double? ParseOptionalDouble(string[] args, string flag)
        {
            string? raw = Arguments.GetParameter<string>(args, flag);
            return raw is null ? null : double.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 是否出现任一生成式候选参数开关（用于放行缺省 -D）。
        /// -Rules 刻意不在其中：它必须配 -D 才算完整（校验见 Parse）。
        /// </summary>
        private static bool DetectGenerated(string[] args)
        {
            string[] flags = ["p", "Mask", "Range", "Incremental", "Builtin"];
            return args.Any(arg => flags.Any(flag => arg.Equals("-" + flag, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>可空整数参数：缺省返回 null，给出但非法则抛出（exit 1）</summary>
        private static int? ParseOptionalInt(string[] args, string flag)
        {
            string? raw = Arguments.GetParameter<string>(args, flag);
            return raw is null ? null : int.Parse(raw);
        }

        /// <summary>
        /// -Range START END [WIDTH] [STEP]：读取旗标后最多 4 个非旗标 token。
        /// 负数 START（如 -5）不被误判为旗标（仅 '-' 后接字母才视为旗标）。
        /// </summary>
        private static RangeSpec? ParseRange(string[] args)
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
            return new RangeSpec(start, end, width, step);
        }

        /// <summary>
        /// 解压目录名：取压缩包名去掉末尾扩展名；分卷先剥序号后缀（<c>.000</c>/<c>.001</c>/<c>.0001</c>/<c>.part1.rar</c>）
        /// 再去扩展名。剥序号走 <see cref="VolumeSet.StripVolumeSuffix"/>——与分卷识别共用一份规则。
        /// 例：Secret.7z → Secret；SecretSplit.7z.001 → SecretSplit；SecretSfx.exe → SecretSfx。
        /// </summary>
        public static string ArchiveStem(string archivePath)
        {
            string name = VolumeSet.StripVolumeSuffix(Path.GetFileName(archivePath));

            return Path.GetFileNameWithoutExtension(name);
        }

        /// <summary>
        /// 由显式生成参数构建候选源列表（顺序：字面 → 掩码 → 区间 → 增量 → 内置库）。
        /// 规则变换（-Rules）需作用于词表基底，由 S4 阶梯以字典快照接入，此处不含。
        /// 无任何生成参数时返回空列表。掩码/增量非法时由源构造函数抛出（exit 1）。
        /// </summary>
        public IReadOnlyList<ICandidateSource> BuildExplicitSources()
        {
            var sources = new List<ICandidateSource>();

            if (LiteralPasswords.Count > 0)
            {
                sources.Add(new LiteralSource(LiteralPasswords));
            }

            if (Mask is not null)
            {
                var custom = new Dictionary<int, string>();
                for (int i = 0; i < CustomCharsets.Length; i++)
                {
                    if (!string.IsNullOrEmpty(CustomCharsets[i]))
                    {
                        custom[i + 1] = CustomCharsets[i]!;
                    }
                }
                sources.Add(new MaskSource(Mask, custom.Count > 0 ? custom : null));
            }

            if (Range is { } range)
            {
                sources.Add(new NumericRangeSource(range.Start, range.End, range.Width, range.Step));
            }

            if (IncrementalMaxLen is int maxLen)
            {
                string charset = IncrementalCharset ?? DefaultIncrementalCharset;
                sources.Add(new IncrementalSource(charset, IncrementalMinLen, maxLen));
            }

            foreach (string builtin in Builtins)
            {
                string key = builtin.Trim().ToLowerInvariant();
                if (key == "all")
                {
                    foreach (string name in BuiltinLibraries.Names)
                    {
                        sources.Add(BuiltinLibraries.AsSource(name));
                    }
                }
                else if (BuiltinLibraries.Names.Contains(key))
                {
                    sources.Add(BuiltinLibraries.AsSource(key));
                }
                else
                {
                    throw new ArgumentException($"unknown builtin library '{builtin}'");
                }
            }

            return sources;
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
