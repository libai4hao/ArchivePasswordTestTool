# 开发文档

面向维护者的技术说明。使用方式见 [README](../README.md)。总览（项目设计 / 代码地图 / 进度）见 [PROJECT-OVERVIEW.md](PROJECT-OVERVIEW.md)。

## 项目结构

```text
ArchivePasswordTestTool/
├─ Program.cs        程序入口：启动模式路由 + 版本号（从程序集元数据读取）
├─ Core/             纯策略与契约（不依赖 UI/进程/网络/文件系统）：StagePipeline（续跑过滤/预算/阶段状态迁移）、
│                    ExecutionRouter（GPU 资格/快筛跳过/CPU 回退/下载提议/状态归一路由）、
│                    FormatCapabilities（四种格式只读能力表：快筛/导出模式/截断/范围/proof/多进程/GPU 阈值/默认 effort）、
│                    TestFailure（FailureKind）、FailureClassifier；规则见 docs/ARCHITECTURE.md，ArchitectureTests 守卫
├─ Configuration/    外部配置唯一入口：AppEnvironment（APTT_* 与 CI 环境变量名、动态读取与 PositiveInt / NonNegativeInt / IsSetToOne 类型化）、
│                    ServiceEndpoints（在线服务默认地址 DefaultOnlineServiceUrl 与 IsOnlineServiceConfigured）、
│                    ResourceLimits（M12：线程/快筛/worker 并发上限、GPU 阈值覆盖与 30 秒预算判定的统一策略）
├─ Acceleration/     已退役的旧加速实现（仅保留 ZipAesHashReader 给阶梯默认档判定、VolumeReader 给截断检测；旧 GPU 流程已由 Hashcat/ 取代）
├─ Hashcat/          hashcat 后端：Export 8 模式导出（HashcatExporter + 7z/RAR4/RAR5/ZIP 导出器）、
│                    Install 下载/解压/定位（HashcatInstaller / HashcatInstallLocator / ArchiveExtractor）、
│                    Prepare 输入准备（HashcatPreparation / HashcatDictionaryFile）、
│                    Run 执行与编排（HashcatRunner / HashcatBackend / HashcatDownloadConsent / HashcatStatusParser 状态 JSON 解析）、
│                    根级 HashcatMode / HashcatExport / HashcatSession / HashcatRunModels（结果与进度模型）/ HashcatAdvisor / HashcatDeviceProbe
│                    （见 docs/HASHCAT-BACKEND.md）
├─ Cli/              参数解析与进程模式分流（Options / Arguments / Instance / ExitCodes / ConfigFile /
│                    OptionParsers 参数读取 / OptionPolicies 优先级真值表）
├─ Candidates/     候选生成：ICandidateSource / ICandidateCursor 契约与各种源
│                    （Literal/Mask/NumericRange/Incremental/Rules/Date/Chain/Wordlist/Wordlists/BuiltinLibraries）、
│                    MaskSpec（掩码整条交给 hashcat -a 3 的规格）、
│                    素材化游标 MaterializedCursor、流式游标 StreamingCursor、Skip 偏移、内嵌词表资产 Data/（common/common-zh/keyboard）
├─ FastFilter/      快速判错：IPasswordProbe 契约、FastFilter（按签名预筛字典）、
│                    PasswordProbeFactory（按格式选探针）、ZipCryptoCipher / ZipCryptoProbe、
│                    SevenZipStoreProbe / Rar4StoreProbe（7z Copy 与 RAR4 的存储模式探针）
├─ Formats/          归档结构解析：ContentSignature（文件格式签名表）、
│                    ZipCentralDirectory / ZipEntryReader（ZIP 中央目录与条目）、
│                    SevenZipHeaderReader（partial：主文件为 7z 头入口/材料布局/Copy 判据，`.Streams.cs` 为流信息与 folder/coder 链，
│                    `.Files.cs` 为文件信息/名字/摘要，`.Reader.cs` 为顺序读取原语，`.Hashcat.cs` 为 hash 导出布局与 TryReadHashLayout）、
│                    Crc32（导出层用）、
│                    LzmaDecoder（只用来展开 7z 的编码头）、LogicalFileStream（分卷拼成逻辑流）、
│                    Rar4HeaderReader（RAR4 块链与首个加密文件条目）、
│                    Rar5HeaderReader（RAR5 变长整数头链与加密记录）
├─ Interop/          7-Zip 原生互操作：COM 契约与回调、库加载、格式检测（含前置杂数据扫描）、Windows API 汇集、
│                    CPU 拓扑（CpuTopology）、内嵌 7z.dll 的提取（EmbeddedSevenZip）、
│                    解压成员路径护栏（MemberPathGuard）、安全落盘原语（SafeExtraction：重解析点检查 /
│                    staging 合并 / CREATE_NEW + 句柄级复核）、WorkerJobObject（worker 进程树 Job Object）、
│                    SevenZipAesKeyDerivation / Rar4KeyDerivation（快筛用的 7zAES 与 RAR4 密钥派生，走 CNG）
├─ Proof/            在线共享防伪（PoW）：Argon2d / Blake2b / MemoryHardPow / MerkleCommitment、
│                    PowSeed / ProofCanonical / ProofFormat / ProofMaterial（算法层）、
│                    ProofMaterialReader（从归档里取材料；供 Sync/OnlineService 使用）
├─ Services/         业务核心：BatchRunner（批量编排与下一轮）、Runner（单包测密编排与状态持有）、
│                    CandidateExecutionService（单阶段候选执行编排：按 ExecutionRouter 路由选择后端并归一 StageOutcome）、
│                    Services/Execution/（执行后端：FastFilterStageRunner / GpuStageRunner / CpuStageRunner、
│                    CandidateVerifier 7z 权威确认、GpuExportResolver 导出缓存、GpuDownloadConsentFlow 下载授权交互、
│                    IStageProgress / SpectreStageProgress 进度呈现）、ProgressFactory（进度条外观）、
│                    HashingProgress（M15-3：归档身份/字典内容摘要哈希的交互终端进度，重定向不输出）、
│                    Ladder（回退阶梯构建）、FailureLog（失败清单 JSONL）、
│                    ArchiveEnumerator（文件/文件夹展开）、Planner（执行规划）、
│                    MultiProcess（多进程主进程调度/重投/超时）、MultiProcessWorker（工作进程入口）、
│                    MultiProcessProtocol（-Worker 行协议与回复 JSON）、
│                    VolumeSet（分卷命名唯一判据）、ArchiveTruncation / ZipTruncation / RarTruncation（7z / ZIP / RAR 截断检测）、
│                    ArchiveChecks（开测前完整性检查 + 探测快照，测密与 -Scan 共用）、
│                    ArchiveExtent（归档范围与 `[clean]` 拷贝）、ExpectAnswers（-ExpectFile 解析）、
│                    SevenZip（环境定位）、Sync（在线共享交互）、
│                    PasswordDictionary（多字典合并）、DictionaryEncoding（字典编码探测）、
│                    DictionaryPlanner（-D 目录展开 / -DictOrder 排序）、DictHistory（命中率历史）、
│                    ArchiveSelection（-Exclude/-Ext）与 ArchiveFileList（-FileList）、
│                    ResultsWriter、SecretRedaction（-RedactPasswords 落盘脱敏统一入口）、HttpTransport、GitHubRelease / GitHubAuth / AssetDownloader / RedirectPolicy、
│                    Upgrade（检查/提示/后台流程）、UpgradeTransport（TLS/重定向/下载）、PendingUpdate（待应用更新与自我替换）、
│                    UpgradeVersion（版本比较）、UpgradeModels（DTO/JSON 源生成）、OnlineService、CostEstimate（慢速解码预警）、
│                    Ledger（-Json 账本：状态口径/原子写/逐包重写）、SelfCheck（-Check 环境自检）、
│                    Scanner（-Scan 只读扫描）、RunLog（-Log 运行日志）、TransientRetry（只读判读的瞬时重试）、
│                    Resume（-Resume 断点续跑 Manifest v2：账本读取 / 三层指纹（任务清单·归档身份·阶段输入）/ 阶段过滤 / 轨迹合并）
├─ Ui/               界面输出与交互引导（Spectre.Console：Ui / Banner / ConsoleTitle / InteractivePrompts）
└─ Properties/       多语言资源（resx，en/zh-CN/ja/fr/ru）

ArchivePasswordTestTool.Tests/   xUnit 测试（样本自动生成；ArchitectureTests 架构守卫）

build/                          构建期工具：BuildTasks.cs / AppIconTask.cs（csproj 里 UsingTask 的源码）、verify-workflows.py、
                                capture-m0-baseline.ps1、measure-perf-smoke.ps1、benchmark.ps1
```

### 新格式接入清单（M8）

新增一种归档格式时按此顺序补齐，格式能力判断一律走 `Core/FormatCapabilities`（未知格式默认全部不支持），不要在各业务模块散写 GUID 比较：

1. `Interop/SevenZipGuids.cs`：登记 `CLSID_CFormat*` 与 `SevenZipFormats.GuidToName` 名称。
2. `Interop/ArchiveFormatDetector.cs`：补签名/结构校验与检测分派（检测适配器本身仍直接使用 CLSID）。
3. `Core/FormatCapabilities.cs`：新增 `ArchiveFormat` 枚举值、`FormatCapability` 条目与 `For` 映射；按实际支持情况填写 `FastFilter`、`SupportsHashcatExport`/`HashcatModes`、`SupportsTruncationCheck`、`SupportsRangeExtent`、`SupportsProofMaterial`、`SupportsMultiProcess`、`GpuMinPasswords`、`DefaultEffort`（未支持的能力保持 false/默认值，默认档规则为 `Quick`）。
4. 按能力表声明补齐对应适配器：快筛探针（`FastFilter/`，并在 `PasswordProbeFactory.TryCreate` 的 `FastFilterKind` 分支登记）、hashcat 导出器（`Hashcat/Export/`，模式需加入 `HashcatModeCatalog.Exportable`）、`ProofMaterialReader` 分支、截断检查（如格式需要，新增/扩展 `*Truncation` 并在 `ArchiveChecks` 接线）、`ArchiveExtent` 终点计算、`Ladder.DefaultEffort` 规则（若需要新规则则扩展 `DefaultEffortRule`）。
5. 测试：`FormatCapabilitiesTests` 更新四（五）格式能力断言（导出模式必须与 `HashcatModeCatalog.Exportable` 一致），并跑现有四格式回归面（`LadderTests`、`InvariantTests` P1–P3、`HashcatExportTests`、`FastFilter*Tests`、`*TruncationTests`、`ArchiveExtentTests`、`ProofMaterialTests`、`ArchitectureTests`）。
6. 更新 `docs/PROJECT-OVERVIEW.md`（能力表/文件数/用例数）与本清单涉及的能力说明。

## 多字典与批量处理

### 职责拆分

```
BatchRunner   参数解析（一次）→ ArchiveEnumerator → 逐包 Runner → 汇总 + 失败清单 → 下一轮
Runner        单个压缩包：打开/探测 → 在线密码 stage-0 → Ladder.Build → StagePipeline（续跑过滤/预算/状态机）
              → CandidateExecutionService 执行单阶段 → 解压 → 返回 TestOutcome
StageExecution CandidateExecutionService.ExecuteStage：ExecutionRouter.DecideStage → FastFilterStageRunner /
              GpuStageRunner / CpuStageRunner（经 CandidateVerifier 用 7z.dll 确认）→ StageOutcome
Ladder        按 effort 与格式构建阶段表（显式候选 → 字典 → 规则变体 → 内置库 → 日期/PIN/掩码/增量）
```

Runner 不直接退出进程：单包失败返回带 `Error` 的 `TestOutcome`，由 BatchRunner 继续处理其余包，
最终退出码为「任一包失败 → 1；全部完成（含未找到密码）→ 0」。这样批量里一个损坏的包
不会吞掉其余包的结果。**例外**：显式给 `-Expect`/`-ExpectFile` 且找到的密码与期望不一致时记
`PasswordMismatch`，该包置退出码 1（仍报出实际密码）。

### 多字典

- `-D` 可重复，按出现顺序读入一个有序队列并**全局去重**；在线共享密码每轮插到队首。
- **每份文件独立做编码探测**（GBK / UTF-8 / BOM），避免多字典混用编码时整份读成乱码。
- `PasswordDictionary.Reset()` 把游标移回起点，供下一个压缩包复用。代价是密码集合常驻内存
  （旧实现 Pop 后逐槽释放）——这是多包复用不重复读盘的取舍。
- 「按顺序」指队列优先级与找到即停，不是逐行串行：线程/多进程模式下实际执行仍是并发的。

### 文件夹展开

`ArchiveEnumerator` 的规则：递归子目录 → 扩展名白名单（`.7z/.zip/.rar/.exe/.001`）→
签名确认（复用 `ArchiveFormatDetector`）→ 分卷只取首卷（`.000`/`.001`/`.part1.rar`）→ 跳过隐藏/系统文件 →
按完整路径去重 → 输入顺序优先、目录内按名称排序。

显式传入的文件**不做白名单过滤**（用户点名时应当看到真实格式错误），但非首卷仍会被跳过。
白名单之外的文件不读取、也不计入跳过统计，避免大目录刷屏。

### 结果与交互

- 批量开始前统一询问一次是否保存；每包写 `<压缩包>[results].txt`，不再逐包询问。
- 只有「无参数启动且终端可交互」才进入下一轮；带参/管道调用跑完退出。
- 下一轮沿用上一轮字典与开关，只重新询问压缩包/文件夹；直接按 Enter 结束会话。
- `Tests/ArchiveEnumeratorTests`、`ArgumentsTests`、`PasswordDictionaryMultiTests`
  守护上述规则；`UpgradeTests` 用源码断言固定「更新提示先于本轮结束时的阻塞确认」，
  以及自更新的退出时机（后台静默下载 → 备用屏退出后替换 → 重启进程只报版本号）。

## 候选生成、回退阶梯与解压

2.6.0 把 archpass 的候选生成与回退策略移植进来，并把「候选从哪来」与「怎么消费」解耦。算法口径以真实 archpass（`candidates.py` / `strategies.py`）为权威，逐条对齐。

### 两层契约：源与游标

```text
ICandidateSource   纯算法、零 Interop：Name / long? Total / IEnumerable<string> Read()
ICandidateCursor   消费侧：Name / long? Total / long Tested / Pop() / PopBatch(n, list) / Prepend(pw)
```

- **源**（`Candidates/`）惰性产出候选：`LiteralSource`、`MaskSource`、`NumericRangeSource`、`IncrementalSource`、`RulesSource`、`DateSource`、`ChainSource`、`WordlistSource`、`WordlistsSource`、`DictionarySnapshotSource`、`BuiltinLibraries`。能廉价算出总量的给 `Total`，否则 null。
- **游标**两个实现：`MaterializedCursor`（包 `PasswordDictionary`，`Prepend` = `dictionary.Reset`）与 `StreamingCursor`（包任意源，`Prepend` 抛 `NotSupportedException`）。三个消费点（进程内并行 `Pop`、多进程批量分发 `PopBatch`、GPU 直接读单个字典文件）只依赖游标接口。
- `Total == null` 时进度条转 indeterminate，`Planner` 的 count 取 `long.MaxValue`（不触发 GPU 阈值误判）。
- **并发约束**：`PasswordDictionary.Pop` 无锁、`PopBatch` 锁内读游标，二者**不可并发混用同一游标**（会重复/越界）。生产中三模式各自只用一种取法、从不混用；`CursorTests` 按真实用法覆盖（并发纯 Pop / 并发纯 PopBatch / 顺序混用）。

### 算法保真要点（与 archpass 对齐）

- `leet` 是**单字符 translate**（a→4 e→3 i→1 o→0 s→5 t→7，含大写），不是变体展开；`capitalize` = 首大写 + 其余小写。
- `RulesSource` 支持 lower/upper/capitalize/swapcase/leet/reverse，`Total = base × multiplier`；`include_original=false` 时不含原词。
- `DateSource` = compact/dashed/slashed/month 四式、1970–2035 升序、month 仅每月 1 日，总量 **73110**。
- `IncrementalSource` 不去重字符集、max > 12 拒绝；`WordlistSource` 去重 + 跳空行 + 缺文件抛 `FileNotFoundException`；`WordlistsSource` 跨文件去重 + 按名 lower 排序 + 排除点文件。
- `BuiltinLibraries` 整行 strip + 跳 `#` 注释 + 去重，内联回退对齐 archpass `_embedded_common` 40 条；内嵌资产 common=170 / common-zh=171 / keyboard=87。

### 回退阶梯（Ladder）

`Ladder.Build(options, info, dictionary?, archivePath)` 产出阶段表，每阶段是「名称 + 游标工厂 + 预算 + 总量」。**工厂重跑时新建游标**而非复用（避免耗尽态污染）。

```text
① 显式候选（-p/-Mask/-Range/-Incremental/-Builtin）最先
② -D 词表 → wordlist（600s）
   NoFallback 到此为止（一个源都没有则返回空，调用方报 NoCandidateSource）
③ wordlist-rules（默认 lower/upper/capitalize/leet，include_original=false，600s；
   显式给 -Rules 时按给定规则，-Rules 必须配 -D，缺 -D 在 Options.Parse 阶段报错）
④ common / common-zh / keyboard（各 60s）          ← quick 起
⑤ dates(120s) / pin-4(30s) / mask-llll(60s) / pin-6(180s)   ← standard 起
⑥ mask-dddddd(300s) / mask-word-dd(900s) / incremental-4(900s)  ← deep
```

- **默认档**（`DefaultEffort`）：规则由能力表 `FormatCapabilities.DefaultEffort` 给出。`DefaultEffortRule.Zip`：ZipCrypto = standard；ZIP AES 字典 < 50 万 = standard，否则 quick。`DefaultEffortRule.Quick`（7z/RAR）：quick。判 AES 用 `ZipAesHashReader.TryRead`（`ArchiveInfo` 无 AES 标志）。`EffortAesDictThreshold = 500_000` 与 GPU 回本点常量**语义独立、勿共用**。
- **逐阶段预算**：`remaining = min(阶段限, 全局剩余)`；剩余 < 30s 不启 GPU。GPU 返回 `Failed/Unavailable` 时新建游标回退 CPU；仅阶段限时（调用方取消令牌到点）记 `Timeout` 且不回退；hashcat 退出码 4（显存/运行错误）按 `Failed` 回退 CPU。
- **阶段状态**：`Found / Exhausted / Timeout / Error / Skipped / Interrupted / PasswordMismatch`。`budgetHit || lastTimedOut → Timeout`，否则 `Exhausted`（对齐 archpass）。
- `wordlist-rules` 用 `include_original=false` 修掉 archpass「规则阶段重测正本」的缺陷。跨阶段全局去重 HashSet 为 v3 可选项，本期未实现（主缺陷已由 include_original 修复）。

### hashcat 退出码口径

2.12 起不再使用 `--runtime`，由 `CandidateExecutionService` 的 `CancellationTokenSource.CancelAfter` 触发取消：

| 退出码 | 含义 | 处理 |
|--------|------|------|
| 0 | 找到候选 | 交 7z.dll 复核；复核失败按 `Failed` 回退 CPU |
| 1 | 耗尽 | 阶段 `Exhausted` |
| 4 | hashcat 运行错误（显存不足等） | `Failed`，打印原因并回退 CPU |
| 2/3 | 中止（信号 / restore checkpoint） | 调用方取消失败时为 `Timeout` 且**不回退**；否则按 `Failed` 回退 CPU |
| 255/其他 | hashcat 报错或未预期退出码 | `Failed`，打印原因并回退 CPU |

### 失败清单（FailureLog）与 AOT 源生成

`FailureLog.Append` 把失败/异常包追加为 JSONL（`<压缩包目录>/aptt-failures.jsonl`，不可写退临时目录）。kind 分类：`not-found / timeout / password-mismatch / extract-failed / archive-error`；找到且解压正常**不记录**。

**AOT 关键**：`FailureRecord` 是走 `JsonSerializer` 的唯一新增类型，**必须登记进 `WorkerJsonContext`**（`[JsonSerializable(typeof(FailureRecord))]`），否则 AOT 下运行期炸。`StageOutcome`/`LadderOutcome`/`ExtractOutcome` 不做 JSON 序列化（阶段明细以文本进结果文件），无需登记。原则：凡走 `JsonSerializer` 必登记，CI AOT 冒烟兜底。

### 多进程协议未变

`-Worker` 行协议不变，新旧主进程/worker 可互操作。S4 仅给 `MultiProcess.RunWorkers` 加 `CancellationToken externalToken = default`（`CreateLinkedTokenSource` 合并阶段取消），未知总量时批大小用 `int.MaxValue → 64`。停等协议、重投容错、stderr 持续消费均不变。

### 解压（S1）

- `ArchiveContext.Extract` 经独立 COM 回调（`ComCallbacks.FileOutStream` / `ExtractToFileCallback`）逐成员写盘，`ExtractOutcome(Destination, FileCount, TotalBytes, Skipped, Error)`。
- `MemberPathGuard.TryResolve` 写盘前判定成员名安全并解析出落在解压根内的绝对路径：照 archpass `extract.py`（统一分隔符、拒绝对路径/盘符、拒 `..`、前缀校验）+ Windows 特有规则（ADS 冒号、保留设备名、尾点/尾空格）。
- **安全落盘（staging）**：解压先落到目标同级唯一目录 `.<名>.aptt-staging-<随机>`。目标路径（含祖先）逐层检查 junction/符号链接；文件用 `CREATE_NEW + FILE_FLAG_OPEN_REPARSE_POINT` 打开（不覆盖、不跟随链接），打开后按句柄 `GetFinalPathNameByHandleW` 复核真实路径仍在 staging 内；链接/重解析点成员按非法成员处理（`-StrictMembers` 整包失败）；每个成员在 `SetOperationResult` 立刻释放句柄；资源上限（文件数 / 单文件 / 总字节声明+实际 / 深度 64 / 路径长度 1024，CLI 可配文件数与 MB 上限）超限即失败；全部成功后再合并进目标目录，合并前再复核目标路径与已存在目标的重解析点；任何失败清理 staging（目标保持原样；`-Overwrite` 合并中途失败时已合并文件无法回滚）。Hashcat 安装包解压 `ArchiveExtractor` 复用同一套 `MemberPathGuard` + `SafeExtraction` 原语与资源上限。
- **解压威胁模型（2.12.3 起 fail-closed 三态）**：防护承诺覆盖「恶意归档成员 + 目标路径/祖先上静态预置的重解析点」——成员路径护栏拒绝绝对路径/`..`/ADS/保留名/链接成员；`SafeExtraction.QueryReparsePoint` 基于 `GetFileAttributesExW` 返回 `NotReparsePoint / IsReparsePoint / Unknown` 三态：成功按 `FILE_ATTRIBUTE_REPARSE_POINT` 判定，失败仅 `ERROR_FILE_NOT_FOUND(2)` / `ERROR_PATH_NOT_FOUND(3)` 视为不存在，**其余错误（拒绝访问、网络路径不可达等）一律 `Unknown`**；`FindReparsePointOnPath` 把 `Unknown` 当作该层存在重解析点直接阻断，`EnsureDirectoryTree` / `CreateNewFile` / `MergeStaging` 对 `Unknown` 抛 `ExtractionBlockedException` 且不产生任何副作用（不再存在「属性读取失败被当成普通目录放行」的 fail-open 路径；旧 `IsReparsePoint` 已移除）。staging 内写入用句柄级最终路径复核；`MergeStaging` 的 `File.Move` 落点前也做三态复核。**M15-1 决策（未变）**：不把本地同权限并发写者纳入威胁模型（与同用户 ACL 信任边界一致）；若未来纳入，需改为句柄相对/原子替换操作并补可重复并发竞态测试。回归由 `ExtractionSecurityTests` 守护（悬空 junction、三态区分、`Unknown` 在 Find/Ensure/CreateNewFile/MergeStaging 全部阻断且无副作用）。
- 目标非空停手（`-Overwrite` 逐文件覆盖、不清空目录）；空间不足跳过；非法成员默认跳过（`-StrictMembers` 整包失败）。**解压失败不影响退出码**。

## 性能边界与隐式不变量

### 实测吞吐（可复现）

测量条件：16 逻辑核、AOT 产物、数据加密 7z（402 B）、2000 条全错字典、
`-NoGpu -NoQuery -NoReport -NoFallback`。命令：

```text
set APTT_PARALLELISM=1 & ArchivePasswordTestTool.exe -D wrong2000.txt -NoFallback -F Secret.7z -NoGpu -NoQuery -NoReport
ArchivePasswordTestTool.exe -D wrong2000.txt -NoFallback -F Secret.7z -NoGpu -NoQuery -NoReport
```

| 路径 | 端到端吞吐 | 相对单线程 |
|------|-----------|-----------|
| 单线程（`APTT_PARALLELISM=1`） | 102 个/秒 | 1× |
| 多进程（16 worker，默认） | 698 个/秒 | ≈6.8× |
| GPU（header 加密 7z，RX 6650 XT，见 USER_GUIDE 实测） | ≈3,900 个/秒（14,459,679 行约 61 分钟） | ≈38× / 对 16 线程 CPU ≈7.6× |

**必须区分两个数**：hashcat 内部候选率 ≈468k/s 是**内核速率**，不是端到端。端到端还受
stdin 喂词、outfile 轮询、以及「每个候选都过 7z.dll 确认」限制，实测落在 3,900 量级。
把 468k/s 当端到端会得出「GPU 已 4500×」的错误结论。

### M15-2 扩展性基准与决策（2026-12-21 本机 Release 实测）

- **账本整写扩展性**：100 目标 214 ms / 累计写入 6.26 MB；1,000 目标 3.44 s / 614 MB；10,000 目标 180.6 s / 61.35 GB（最终账本 12.27 MB，峰值工作集 397.8 MB），呈近似 \(O(N^2)\)。决策：**保持 JSON 快照格式，暂不引入 JSONL journal**；常态单批超过 ~1,000 目标或出现明显保存卡顿时再评估，重跑 `M15BenchmarkTests` 做前后对比。
- **流式哈希**：256 MiB 文件 `HashFileContent` 1466.5 MiB/s、`ArchiveIdentity.TryCompute` 1362.6 MiB/s、`ContentFingerprint` 1403.5 MiB/s；顺序流式已足够快，不做缓存/并行分块，只由 M15-3 `HashingProgress` 在真实交互终端显示进度。完整数据与运行方式见 `docs/BENCHMARK.md`「M15-2 扩展性基准」。

### 为什么单密码成本降不下来

- 单密码 ≈9.8ms（102/s），几乎全部是 7zAES `PrepareKey` 的 SHA-256 迭代；
  `NumCyclesPower` 由归档自身写死，**改代码改不了**。此数字成立的前提是
  **错误密码在首个压缩块或首个加密头就被否决**（小包、压缩编码、header 加密均属此类）。
- 吞吐 ≈ 并行能力 ÷ 单密码 KDF 成本。CPU 上界 ≈ 核数 × 单核速率；本机 16 逻辑核只拿到 6.8×，
  差额来自超线程争用与内存带宽。
- **并行度有两个口径，别混用**：全量解密路径（进程内线程）按**物理核数**给——8 核 16 线程上
  8 线程 9.6–11.2 个/秒、15 线程只有 6.4–7.3，超订的代价是缓存与带宽争用；7z 多进程路径仍按
  **逻辑核数**给（瓶颈是 dll 内全局锁，进程越多越好）。物理核探测见 `CpuTopology`：先查
  `GetLogicalProcessorInformationEx`，再用 `GetProcessAffinityMask` 按实际可用逻辑核收一次
  （「设置相关性」与 Job object 只改掩码，两个 API 都不看它），探测失败退回逻辑核数。
- **「优化代码拿 100×」在 KDF 主导的形态下不成立**；这类形态的端到端 100× 也未在实测中出现
  （多进程 6.8×、GPU 端到端 ≈7–38×，取决于基线是 16 线程还是单线程）。
- **唯一已知的例外是「每候选都要解全量」的形态**：归档用 Store（不压缩）编码且未加密文件名时，
  错误密码必须解到文件尾才能被 CRC 否决，单候选成本由文件大小决定，与 KDF 无关。
  此时只解首块 + 比对内容签名（PNG/JPEG/MP4/ZIP… 魔数）可把错误候选的代价压成常数——
  本仓已按这个思路落地快筛（7z Copy / RAR4 / ZipCrypto，见「快速判错（FastFilter）」一节）：
  7z 256 MB 9.9×（64 MB 3.5×）、RAR4 256 MB 7.7×（64 MB 2.1×）、ZipCrypto 约 1.1×；
  上游 dawn-lc 2.9 在 512 MB 样本量到 ZipCrypto 96.3×、7z Copy 53.5×、RAR4 19.5×，
  差别来自样本体积与实现细节，趋势一致（比值随文件增大而上升）。
  注意它**不跳过任何候选、也不采信未确认候选**（命中的仍要 7z.dll 全量确认）；整段签名否决时
  结果标为「不确定未找到」而非确定未命中，因此不违反下面的不变量。
- 唯一能到 10³ 量级的是 GPU **内核**速率，它不是端到端，且只对有廉价验证 oracle 的格式生效
  （header 加密 7z 有 CRC、ZIP AES 有 2 字节 verifier）。数据加密 7z、ZipCrypto、RAR 必须解压校验
  CRC，GPU 无有效路径，仍受 CPU 的 KDF 上界约束。
- 推论：声称「CPU 上 100×」时先问口径——**换更便宜的否决方式（快筛）可以做到 10–100×；
  跳过候选 / 采信未确认候选 / 降低 KDF 迭代则是破坏功能**，两者必须分清。

### 隐式不变量（证明见 `InvariantTests`）

「不写下来就会被想当然」的约定。每条都有对应测试；标 ⚠ 的是与直觉相反、最容易理解错的。

| # | 不变量 | 代码位置 | 测试 |
|---|--------|----------|------|
| A1 | 合并字典构造期按 Ordinal 去重、保留文件序、重复行只在首现处服务一次 | `PasswordDictionary` ctor | `D1_DedupPreservesFirstOccurrenceOrder` |
| A2 | `Count` == 可服务数；第 Count+1 次 Pop 防御性返回 null | `PasswordDictionary.Pop` | `D4_CountEqualsExactlyServablePops` |
| A3 | **单方法**并发消费恰好一次（纯 Pop / 纯 PopBatch 各自） | `Pop` / `PopBatch` | `D5` / `D6` |
| A4 | ⚠ 线程安全是**逐方法**的：并发混用 Pop/PopBatch 不保证（共享 Cursor，无锁推进 vs 锁内读改） | 同 A3 | `D7`（仅顺序混用） |
| B1 | `MaterializedCursor.Total` == `dictionary.Count`（含在线密码） | `MaterializedCursor` | `C1` |
| B2 | ⚠ `Materialized.Prepend` == `dictionary.Reset`：**回到起点**，丢弃已消费进度，不是插队 | `MaterializedCursor.Prepend` | `C2` |
| B3 | `Materialized.Dispose` 不释放字典（调用方持有，跨包复用） | `MaterializedCursor.Dispose` | `C3` |
| B4 | `Streaming.Prepend` 抛 `NotSupportedException`（在线密码走独立 stage-0） | `StreamingCursor.Prepend` | `C4` |
| B5 | 生成源在消费边界过滤 `\r`/`\n`；字典源不过滤（兼容旧版） | `StreamingCursor.ProduceAsync` | `C5` |
| B6 | `Total == null` → 进度 indeterminate、Plan 取 `long.MaxValue` | `StreamingCursor` / `CandidateExecutionService` | `C6` |
| C1 | GPU 边界 7z ≥ 25,000、ZIP ≥ 500,000（含等号）；`APTT_GPU_MIN` 可覆盖 | `FormatCapabilities.GpuMinPasswords` → `Planner.GpuWouldBeUsed` | `P1`/`P2`/`P3` + `FormatCapabilitiesTests` |
| C2 | 多进程仅 7z && count ≥ 256 && workers > 1 | `FormatCapabilities.SevenZip.SupportsMultiProcess` / `Planner.Plan` | `M2` + 既有 Planner 测试 + `FormatCapabilitiesTests` |
| C3 | 批大小 `clamp(ceil(count/(workers×4)), 8, 64)` | `MultiProcess.ResolveBatchSize` | `M1` |
| C4 | 进程数：`APTT_WORKERS` 显式优先，但同样被 `APTT_PARALLELISM` 截断；未设置时 `min(cores, APTT_PARALLELISM)` | `ResolveWorkerCount` | `M2` `M6` |
| D1 | worker 无回复退出 = 异常（stderr 为空也要报错） | `IsUnexpectedWorkerExit` | `M3` |
| D2 | 收尾仍有未消费重投 → 必须报错，不得输出「未找到」 | `HasUnconsumedRetries` | `M4` |
| D3 | ⚠ 全局是 **at-least-once**：崩溃整批重投、GPU 失败新建游标从头重跑 | `WorkerLoop` / `Runner` | 既有 `MultiProcessFailureTests` |
| D4 | GPU 候选必须经 7z.dll 确认；ZIP AES 有 1/65536 假阳性，复核失败按 `Failed` 回退 CPU | `HashcatBackend.MapRunResult` / `CandidateVerifier.CreateConfirm` | `HashcatBackendTests` + 真机标定 |
| D5 | hashcat 退出码 4/255/其他 = `Failed` 回退 CPU；2/3 中止仅在调用方取消时记 `Timeout`（不回退）；0/1 为跑完 | `HashcatRunner` / `HashcatBackend` | `HashcatInvariantTests.F3` / `HashcatBackendTests` |
| D6 | 无进展看门狗已移除；阶段限时由调用方 `CancellationToken` 取消（`--runtime` 不再使用），runner 另有 6 小时硬上限兜底 | `HashcatRunner` / `Runner` | `HashcatInvariantTests.F3/F4` |
| E1 | ⚠ 跨阶段**不去重**：字典词与内置库重叠会各测一次 | `Ladder.Build` | `L1_CrossStageNotDeduped_CORRECTION` |
| E2 | ⚠ 在线密码在 stage-0 测过后，wordlist 用 `Reset(null)` 仍会再测 | `Runner` / `Reset` | `L2` / `D3_ResetNull…` |
| E3 | ⚠ `wordlist-rules` 的 `include_original=false` 去掉的是「独立原词 pass」，恒等规则仍会重产原词串；`Total` 是去重前上界 | `RulesSource` | `L3` |
| E4 | 退出码：完成（含未找到/超时）= 0；包错误 = 1；`-Expect` 不一致 = 1；解压失败不改退出码 | `BatchRunner` / `Runner` | 既有 E2E + AOT 冒烟 |
| E5 | 非空目标停手、空间不足跳过、非法成员默认跳过（`-StrictMembers` 整包失败）；安全落盘：目标/祖先/目标内重解析点拒绝、唯一 staging 新建不覆盖、句柄级复核真实路径、链接成员拒绝、每成员即时释放句柄、资源上限（文件数/单文件/总字节/深度/路径长度）、失败清理 staging、合并再复核、Hashcat 安装包解压共用护栏 | `ArchiveContext.Extract` / `MemberPathGuard` / `SafeExtraction` / `ComCallbacks.ExtractToFileCallback` / `ArchiveExtractor` | `ExtractionTests` / `ExtractionSecurityTests` / `MemberPathGuardTests` |
| E6 | 分卷断档：只认第一分卷为入口（`.000`/`.001`/`.part1.rar`）；序列中间缺卷时**开测前**报错（退出码 1，点名缺失文件），不会跑完再报「未找到密码」；命名判据对齐 7-Zip `CSeqName`（2–9 位数字、位宽到顶自然变长 `.999`→`.1000`），全项目只有 `VolumeSet` 一份；**解压目录命名也走同一份规则**（`Options.ArchiveStem` → `VolumeSet.StripVolumeSuffix`），否则 `.0001` 这种能被识别成分卷、目录名里序号却剥不掉 | `VolumeSet` / `Options.ArchiveStem` / `Runner.RunCore` | `VolumeSetTests` / `VolumePathTests` / `ArchiveStemTests` |
| E7 | 7z 截断/尾卷缺失：用 32 字节明文起始头的 `nextHeaderOffset/Size` 推算应有长度（**从格式检测给出的签名偏移起算**，SFX/前置杂数据同样成立），短于预期即报错（退出码 1，给出应有/实际字节数）；比预期长（夹带数据）不报 | `ArchiveTruncation` | `ArchiveTruncationTests` |
| E8 | ZIP 截断/尾卷缺失：找 EOCD（中央目录结束记录），`归档起点 + EOCD 位置 + 22 + 注释长度` 或 `归档起点 + cdOffset + cdSize` 超过实际字节数即报错（退出码 1）；EOCD 整个消失时报「缺少结束记录」；ZIP64 在 EOCD64 取值并兼容「相对起点/文件绝对」两种偏移写法，解析不出则退回旧行为 | `ZipTruncation` / `Runner.RunCore` | `ZipTruncationTests` |
| E9 | RAR 截断/尾卷缺失：RAR 头里没有「应有总长」，改为顺块链走（RAR5 `CRC + vint 头体长度 + type/flags/[extraSize]/[dataSize]`；RAR4 固定 7 字节头，`HEAD_SIZE` 已含盐与服务块数据，**文件块其后另有 `PACK_SIZE` 字节数据区**，`LHD_LARGE` 时高 32 位在固定头之后），**起点取格式检测给出的签名偏移**（SFX/前置杂数据），块跨过末尾即报错（退出码 1，给出块偏移）；多卷每卷自带结束头时按卷签名继续；头加密/未知块/`LHD_SPLIT_*` 一律不适用。漏跳数据区时，数据首字节恰好构成合法头字段的归档会误报「归档不完整」——真实加密档已复现，17 个真实未加密 RAR4 归档不触发 | `RarTruncation` / `Runner.RunCore` | `RarTruncationTests` / `Rar4TruncationTests` |
| E10 | 前置杂数据：头部签名不命中时在文件前 64MB 内分块扫描（1MB/块 + 8 字节重叠），取最早的可信签名；ZIP 的 4 字节签名必须通过本地文件头结构校验（版本 10–63、方法集合、名长 1–4096）才接受，随机碰撞概率被压到可忽略；7z/RAR 签名 6–8 字节不做结构校验 | `ArchiveFormatDetector` | `FormatDetectionTests` |
| E11 | 归档范围：起点取签名扫描结果，终点按格式自算（7z 的 `32 + nextHeaderOffset + nextHeaderSize`、ZIP 的 EOCD 声明结尾），`-SeparateArchive` 只在这两者都确定且确有夹带数据时才写 `<名称>[clean]<扩展名>`；分卷、RAR 等终点不可知的形态明确拒绝 | `ArchiveExtent` / `Runner.TrySeparateArchive` | `ArchiveExtentTests` |
| E12 | 格式检测缓存只收「检测真跑完」的结论：`Detect` 不再吞异常，读取失败（被独占/权限/瞬时 IO）直接返回"无法识别"且**不入缓存**，否则一次瞬时失败会把该文件在本进程内永久记成非压缩包 | `ArchiveFormatDetector.DetectArchiveFormat` | `FormatDetectionTests.TransientReadFailureIsNotCached` |
| E13 | `-ExpectFile` 解析口径唯一（`ExpectAnswers`：首个空格/制表符分隔、名与密码都非空才算一行）：文件存在但**一行可用都没有**在参数阶段报错（否则每个包都静默跳过校验）；文件有行但本包无条目时照常跑完，找到密码时提示「未做校验」，「校验通过」不能是假象 | `ExpectAnswers` / `Options.Parse` / `Runner.ResolveExpect` | `ExpectAnswersTests` |
| E14 | 自更新只在「本进程最后一次退出」生效：后台下载全程静默（不与 Spectre Live 抢控制台）、替换排在备用屏退出之后、重定向场景不替换不重启、带 `-UpdateRestarted` 的新进程只报版本号**不重跑**测密；无就绪更新时 Ctrl+C 保持系统默认中断 | `Upgrade.CheckAndDownload` / `BatchRunner.OnCancelKeyPress` | `UpgradeTests.BuildRestartArgs*` / `RestartWaitsForAlternateScreenAndSkipsRedirected` / `CancelKeyPressTakesOverOnlyWithReadyUpdate` |
| E15 | 快筛只排除、不认定：签名命中必须由 7-Zip 完整解包确认；整段字典被否决时默认不再逐条完整解密，但必须明确告知（`FastFilterExhausted`）并继续其余来源，`-FallbackFullDecode` 才复核；三档各自的可适用条件是白名单，任一不满足即退回完整解密（7z 只认「明文头或仅 LZMA 编码头 + 每 folder 一条打包流 + AES→Copy + 可识别扩展名」，多文件按子流顺序映射文件名；RAR4 只认「未加密文件名 + 存储 + 首个条目 + 扩展名可识别」，ZipCrypto 只认「ASCII 密码 + store + 已知扩展名」，压缩编码 / `-mhe` / AES 一律不适用） | `FastFilter` / `PasswordProbeFactory` / `FastFilterStageRunner.Run`（`CandidateVerifier.ConfirmCandidate` 确认） | `FastFilterTests` / `FastFilterEndToEndTests` / `SevenZipStoreProbeTests` / `Rar4FastFilterTests` |
| E16 | 引导用户打开发布页时，只有「元数据来自认证通道」且 `html_url` 是 https 绝对地址才采信它；空 SNI 通道（tag/digest/html_url 同源、可被整段改写）一律打开硬编码 `ReleasesPageUrl`，`file:`/UNC/自定义协议即使来自认证通道也回落 | `Upgrade.ChooseReleasesUrl` | `UpgradeTests.ChooseReleasesUrlTrustsHtmlUrlOnlyOverAuthenticatedHttps` / `GuideToReleasesPageUsesChosenUrlNotRawHtmlUrl` |
| E17 | 退出码默认语义不可静默改动（`0` 含「未找到」），细分只在 `-StrictExitCodes` 下生效（0 全命中 / 1 部分 / 2 全未命中含全部跳过 / **3 优先于一切命中统计**）；未加密包计 `skipped`、不进可测集合；所有机器可读状态（账本 `status`、`counts`、失败清单 kind）由同一份 `TestOutcome` 推导，不各算一遍 | `Cli/ExitCodes` / `Services/Ledger.StatusOf` | `ExitCodesTests` / `LedgerTests` / `EndToEndTests.StrictExitCodes*` / `JsonLedgerRecordsFoundOutcome` |
| E18 | `-Json` 账本未知总目标或 ≤200 目标时每完成一个包整体重写（原子改名、临时名带进程号）；>200 目标时每 25 个目标或每 5 秒节流落盘、结束 `Flush()` 强制落盘（异常最多丢最后不足 25 个目标，重跑幂等）；写失败只警告一次且**不中断整批**；`-Check` 只报告环境、不测包不写盘、缺 hashcat/7z.dll 仍返回 0；两者都必须在主屏输出（备用屏会整块丢弃） | `LedgerWriter` / `SelfCheck` / `BatchRunner.Run` / `Scanner.Run` | `LedgerTests.WriterRewritesAfterEachTarget` / `SelfCheckTests` / `EndToEndTests.CheckReportsEnvironmentWithoutInputs` |
| E19 | `-D` 目录递归只收 `*.txt`（说明/备份被当字典读进去就是几百万条垃圾候选）；顺序默认「命令行先后 + 目录内文件名」，`-DictOrder name/size/hitrate` 全局重排；命中率历史**只在 `hitrate` 模式读写**（默认不落盘，避免记录用户行为），命中归属按密码回查字典文件（命中才读、找到即停） | `DictionaryPlanner` / `DictHistory` / `Options.Parse` | `DictionaryPlannerTests` / `DictHistoryTests` |
| E20 | `-Exclude`/`-Ext` 只作用于目录扫描，`-F`/`-FileList` 点名的文件永远照跑（规则写错时必须还能得到真实结果）；`-Ext` 分卷按基础扩展名判断（`-Ext 7z` 放行 `a.7z.001`）；`-FileList` 条目缺失即报错，相对路径相对清单所在目录 | `ArchiveSelection` / `ArchiveFileList` / `ArchiveEnumerator` | `ArchiveSelectionTests` / `BatchInputEndToEndTests` |
| E21 | `-Config` 只认显式路径、未知键报错、路径相对配置文件目录、CLI 永远压过配置；一次性候选参数刻意不进配置 | `ConfigFile` / `Options.Parse` | `ConfigFileTests` |
| E22 | `-Log` 是跨运行追加的 TSV 流水（与账本的「快照重写」分工明确），制表符/换行在写入前替换成空格，写失败只提示一次；`-Scan` 走独立分支（不建字典、不进备用屏，输出即交付物），账本 `status=scanned` 单独成类，严格模式扫描错误返回 3 | `RunLogWriter` / `Scanner` / `BatchRunner` | `RunLogTests` / `ScanTests` / `LedgerTests.ScannedOutcomeHasOwnStatusAndCount` |
| E23 | 只读判读（`ZipTruncation` / `ArchiveTruncation` / `RarTruncation` / 格式探测）对**瞬时占用**（`IOException` / `UnauthorizedAccessException`）统一走 `TransientRetry`：3 次尝试、40/80 ms 退避；**内层 catch 必须加 `when (!TransientRetry.IsTransient(e))`**，否则会把瞬时异常吞成「不适用」，外层重试永远接不到（2.6.11 就是这样写着、实际没生效）。结构解析失败仍按「不适用」 | `TransientRetry` / `ZipTruncation.Inspect` / `ArchiveTruncation.Inspect` / `RarTruncation.Inspect` / `ArchiveFormatDetector` | `TransientRetryTests` / `ZipTruncationTests` / `ArchiveTruncationTests` / `RarTruncationTests` |
| E24 | ZIP64 里 locator 声明的 EOCD64 偏移超过归档实际长度时**判残缺**（两种偏移写法下都不成立，只能是记录被截）；结构在窗口里对不上则「不属于残缺」但保留 `Applies=true`，不退回不适用。理由：ZIP64 分支返回 `default` 等于把整个 ZIP 完整性检查关掉，而 `Applies` 是「这套检查是否适用」的唯一标记 | `ZipTruncation.TryReadCentralDirectoryRange` | `ZipTruncationTests.Zip64EndRecordBeyondFileIsDetected` |
| E25 | 掩码阶段（`-Mask` 与内建 `mask-*`）整条交给 `hashcat -a 3`，不经 stdin：键空间 10⁶–10¹¹ 逐条传输会把 GPU 优势吃光。进度取 `--status-json` 的 `progress[0]`（要求 hashcat ≥ 8.1.0）。自定义字符集经 `-Charset1..4` 透传为 `-1..-4`，`?b` 与 hashcat 有一字节差异（1–255 vs 0–255），由 7z.dll 确认兜住 | `HashcatBackend.RunMask` / `HashcatPreparation.TryPrepareMask` / `HashcatRunner.BuildArguments` / `GpuStageRunner.RunMask` | `HashcatBackendTests` / `HashcatInvariantTests` / `GpuMaskTests` |
| E26 | 断点续跑只到「目标 × 阶段」，不做逐候选偏移：候选生成不完全可复现（增量源吃运行时参数、日期源吃当前年份），逐候选续跑必须额外维护游标状态，而阶段级的最大漏做面只是重跑一个阶段。**Manifest v2（三层指纹，缺一即 fail-closed）**：① 目标级——`found` 整包跳过要求 `targetIdentity`（整文件或整个分卷集合「名+长度+内容+顺序」的 SHA-256）一致；② 任务级——`manifest` 记录阶段目录版本、候选计划指纹（掩码/字符集/范围/增量/规则/内置库/effort/阶梯开关）、字典内容摘要（流式内容 SHA-256，同长度同时间戳改内容也能识别），任一不一致阶段跳过整体失效；③ 阶段级——只认 `StageId` + `InputFingerprint` 与 `not-found` 目标上 `Exhausted` 的阶段（`timeout`/`error` 重跑）。旧版账本（schema<2/无 manifest）只读历史、不跳过任何目标或阶段；账本缺字段/身份计算失败一律不跳过。被跳过的阶段要**并回账本**并累加尝试数，否则下一次续跑链条断掉。账本缺失/损坏降级为新批次而非中止 | `ResumeManifest` / `ArchiveIdentity` / `ResumePlan` / `BatchRunner.RunBatch` / `Runner.RunCore` / `Ladder.Build` / `Ledger.Build` | `ResumeTests` / `ResumeIdentityTests` / `ResumeEndToEndTests` |
| E27 | 启动阶段的流式内容哈希（归档身份与字典内容摘要在 `-Json`/`-Resume` 时计算）只有真实交互终端显示进度条；重定向输出（脚本/CI/CLI 快照）零新增输出。进度回调按累计已读字节严格递增、不超过总字节，且不改变摘要结果 | `HashingProgress` / `ResumeManifest.HashFileContent` / `ArchiveIdentity.TryCompute` / `ResumePlan.ContentFingerprint` | `HashingProgressTests` |

### 最容易被误解的几条

1. **「每个密码全局只测一次」**：exactly-once 只在「字典构造期」与「单阶段单方法消费」内成立，
   跨阶段/回退/重投都是 at-least-once（E1/E2/D3）。重复是设计取舍，不是 bug。
2. **「Pop/PopBatch 都线程安全 → 可并发混用提速」**：线程安全逐方法成立；并发混用会重复或越界（A4）。
   生产三模式各自只用一种取法。
3. **「顺序 = 串行优先级」**：顺序是出队优先级，完成是并发的；`Tested` 是尝试数（含在途收尾），
   不等于「找到位置」。
4. **「GPU 报出来就是找到了」**：必须过 7z.dll；ZIP AES 的 verifier 有假阳性（D4）。
5. **「exit 0 = 找到 / exit 1 = 没找到」**：未找到与超时都是 exit 0（E4）。
6. **「不重测原词 = 产物绝不含原词」**：恒等规则仍会重产原词，且产物全局去重、`Total` 是上界（E3）。
7. **「Reset 保留在线密码去重」**：`Reset(null)` 完全回到文件序列（A2/E2）。
8. **「100× 靠优化代码」**：KDF 主导的形态受 KDF × 核数约束；例外只有 Store 编码的大文件
   （否决代价随体积增长，快筛 7z 3.5×/9.9×、RAR4 2.1×/7.7×），见上一节。

### 改动这些代码时的检查清单

| 改动对象 | 必跑 |
|----------|------|
| `Pop` / `PopBatch` / `Cursor` | `D5`/`D6`/`D7` + 多进程 E2E |
| `Reset` / `Prepend` / 字典构造 | `D1`–`D4`、`C1`–`C3` + wordlist 阶段相关用例 |
| `Ladder` 阶段表 / effort | `LadderTests`、`L1`–`L3`、`-Budget`/`-Expect` E2E |
| 阈值 / 批大小 / 进程数 | `P1`–`P3`、`M1`、`M2` |
| `MultiProcess` 容错 | `M3`/`M4` + `MultiProcessFailureTests`（漏测必须报错） |
| `HashcatBackend` / `HashcatRunner` 退出码与超时 | `HashcatInvariantTests.F3/F4/F8`、`HashcatBackendTests`、`HashcatRunnerTests`（真机门控） |

## GPU 加速（hashcat 后端，2.12+）

详细模块划分、接口契约与不变量见 [HASHCAT-BACKEND.md](HASHCAT-BACKEND.md)。要点：

- **不 merge 上游**：本仓库保留自有的候选生成、回退阶梯、账本与运维参数，按层移植上游 2.10/2.11 的 hashcat 能力（同步策略见 [UPSTREAM-PORT.md](UPSTREAM-PORT.md)）。
- **层结构**：`Hashcat/Export`（8 模式导出：7z 11600、RAR4 12500/23700/23800、RAR5 13000、WinZip AES 13600、ZipCrypto 17200/17210）→ `Hashcat/Prepare`（hash 文件/字典/掩码输入）→ `Hashcat/Run/HashcatRunner`（进程、状态 JSON 解析、退出码语义）→ `Hashcat/Run/HashcatBackend`（定位/下载许可/超时区分/7z.dll 复核）。
- **安装与定位**：`HashcatInstallLocator` 只读定位（缓存 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\` → 程序目录及一级子目录），要求 hashcat ≥ 8.1.0（`--status-json`）且模式模块齐全；`HashcatInstaller` 仅在调用方明确允许（`-UseHashcat` 或交互式同意）时联网下载；重定向/CI 绝不下载。
- **引擎选择**：仅单个原样字典文件与掩码阶段走 hashcat（多字典合并走 CPU）；默认自动路径快筛优先，掩码或快筛不适用/已复核后达阈值时走 GPU，失败回退 CPU；`-UseHashcat` 时字典型阶段跳过快筛直接 GPU；`-NoGpu`/`-NoHashcat`/`APTT_GPU=0` 禁用（优先级 `-NoGpu`/`-NoHashcat` > `-UseHashcat` > `APTT_GPU=0`）。
- **超时与退出码**：不向 hashcat 传 `--runtime`；阶段限时使用 `CancellationTokenSource.CancelAfter(limits.TimeLimit)`。仅调用方取消触发导致的 Aborted 记 `Timeout`（不回退）；hashcat 退出码 4（显存/运行错误）与 255、复核失败、后端不可用一律 `Failed/Unavailable` 并回退 CPU。
- **结果确认**：hashcat 命中候选必须经 `ArchiveContext.TestPassword`（header 加密按候选重开上下文）复核，复核通过才记 `Found`。
- **掩码**：`HashcatInputs` 支持 `Dictionary` 与 `Mask`（`-a 3`），并透传 fork 的 `-Charset1..4` → `-1..-4`。
- **慢速完整解码预警**：加密条目走完整解码路径（各加密流均为存储，或快筛命中文件为存储）时，`ArchiveInfo.FailurePathBytes/FailureRequiresFullDecode` 由 `CostEstimate` 估算，≥ 1 小时提示一次（仅预警）。
- **守护测试**：`HashcatInvariantTests` 守护 F1–F8（无下载许可不建缓存、参数优先级、退出码 4 非超时、取消令牌超时、先定位后下载、旧版本可见报错、`-UseHashcat` 跳过快筛直接 GPU、多字典不走 GPU）。
## 多进程测密（仅 7z）

### 为什么需要多进程

7-Zip 的 7zAES 密钥派生在 `7z.dll` 内部受进程级全局锁串行化（源码 `7zAes.cpp` 的
`PrepareKey`，注释自述 "BCJ2 threads use same password. So we use long lock."）。
线程再多，吞吐也锁死在单密码 KDF 成本上（默认参数约 16ms/密码 → 约 66/s）。

绕开方式只有隔离地址空间：对 7z 格式且字典超过阈值（256 行）时，主进程启动多个**自身副本**
作为无 UI 工作进程，每个副本加载独立的 dll 实例（独立全局锁），KDF 不再互相排队。
RAR5/Zip 的 KDF 不在全局锁内，仍走进程内线程模式，可正常线性扩展。

### 进程间通信

- 传输：`Process.Start` 重定向的 stdin/stdout 匿名管道
- 序列化：行式 JSON，源生成（`WorkerJsonContext`，IL 裁剪后可用）
- 协议：严格停等（写一批 → 阻塞等回复 → 再写下一批），控制帧 `READY` / `STOP` / `QUIT`
- 容错：工作进程中途退出时整批重投（宁可重测，不可漏测）；**无回复退出本身就是错误**，
  stderr 为空也要用一句明确原因报错，并**在收尾时检查重投队列已清空**——否则其余进程
  若已收工，那批密码一次都没测过，最终却输出「未找到密码」（退出码 0），
  用户会据此放弃本来正确的字典。取消中（已找到密码）退出不算异常。
- **stderr 必须持续消费**：重定向后若无人读取，工作进程写满管道缓冲（未处理异常、OOM、
  failfast 都会写）就会阻塞在 Write，而主进程在 `stdout.ReadLine` 等回复——双方互等即死锁。
  `WorkerStderrTail` 异步读取并保留尾部 20 行：工作进程无回复退出时，这就是崩溃线索
  （为空则退回 `WorkerExitedNoReply` 文案，不再静默）。

**传输层不需要更复杂的方案**（实测依据）：5000 密码 / 20 进程达 1318 个/秒，单进程 121 个/秒
→ 10.9× 线性扩展；单批 64 个密码约 1.2s 计算，一次管道往返 <1ms，开销占比 <0.1%。
换命名管道或共享内存的收益上限不足 1%。

### 批大小自适应

批大小决定调度粒度：固定批过大时，小字典只够少数进程瓜分，其余进程启动即空转退出。
实测 300 密码时 20 进程（905ms）比 5 进程（841ms）还慢——白付 15 个进程的启动成本。

```text
batchSize = clamp(ceil(count / (workers × 4)), 8, 64)
```

`TargetBatchesPerWorker = 4` 让每个进程约摊到 4 批；大字典自动饱和到 64（与原固定批实现等价），
只有小字典才收缩。实测 300 密码 905ms → 625ms，1200/5000 密码持平。

工作进程启动到 `READY` 的开销：Debug apphost 66–87ms，单文件发布版 144–152ms
（bundle 需解压），这也是小字典并行收益的下限。

### 实测吞吐（i7-12700F，字典全错误密码）

| 字典 | 20 进程 | 10 进程 | 5 进程 | 1 进程 |
|------|---------|---------|--------|--------|
| 300 | 625ms | 636ms | 814ms | 2482ms |
| 1200 | 1245ms | 1489ms | 2349ms | 9571ms |
| 5000 | 3825ms | 5393ms | 9245ms | 41320ms |

## 快速判错（FastFilter）

字典阶段的候选是「原样字符串」，可以用比完整解密便宜得多的判据先筛一遍：
用候选密码自己派生密钥、只解归档数据的**首块**，比对文件格式签名。判错率从
「格式自带校验值的强度」提升到约 2⁻³²。

### 适用边界（三档：7z Copy / RAR4 / ZipCrypto）

三档都只覆盖一个很具体的经济条件：**完整解密的代价与文件大小成正比**——错误密码必须解到文件尾
才能被 CRC 否决。压缩编码（LZMA2 / BZip2 / deflate）与头部加密（`-hp` / `-mhe`）都不满足：
垃圾数据在首个压缩块或首个加密块就违反结构，7-Zip 打开即退出，快筛只剩派生密钥的开销。

`PasswordProbeFactory.TryCreate` 按能力表 `FormatCapabilities.For(info.Type).FastFilter` 分派到对应探针（7z `SevenZipStore` / RAR4 `Rar4Store` / ZIP `ZipCrypto`），未知或未声明格式返回 null
（退回完整解密）。各档的准入条件是白名单，任一不满足即不建立探针：

| 档 | 准入条件 |
|----|---------|
| 7z | 7z 格式、加密但**文件名未加密**、头为明文或仅 LZMA 编码（多文件默认形态，先展开再解析）、每级编码链恰为 `[AES, Copy]`、每个 folder 一条打包流、打包大小 = 该 folder 明文补零到 16 的倍数、扩展名能映射到文件签名；多文件按「有流条目顺序 → 子流顺序」映射到具体文件，固实与非固实都覆盖 |
| RAR4 | RAR4、至少 1 个文件（只认**首个条目**）、加密但未加密文件名、存储模式（`method 0x30`）、`UNP_VER ≥ 29`、未分卷、未用 `LHD_LARGE`、`packSize` = `unpSize` 补零到 16 的倍数、扩展名可识别 |
| ZipCrypto | ZIP 整体加密且非 header 加密、传统 ZipCrypto（`method != 99`）、条目 store、`PackedSize > 12`、扩展名可识别、密码全为 ASCII（ZIP 密码字节由 7-Zip 按 CP_ACP 转换，编码随机器而变，猜错会漏判） |

7z 与 RAR4 两档还要求**整档所有条目都加密**：混有明文条目时 7-Zip 自带的最小文件快测已经足够便宜
（`ArchiveInfo.SupportsQuickTest`），不再建探针。

键派生的落地位置：7z 用 `Interop/SevenZipAesKeyDerivation`（CNG SHA-256 批量喂数据，`2^NumCyclesPower`
次迭代），RAR4 用 `Interop/Rar4KeyDerivation`（SHA-1，`2^15`），两者都只解首块比对签名，
误判率约 2⁻³²；ZipCrypto 只需解 12 字节头，其 1 字节校验留下 1/256 的假阳性交给完整解密。

### 语义

- **签名命中不等于找到密码**：候选一律交 7-Zip 完整解包确认（`CandidateVerifier.ConfirmCandidate`），
  快筛永远只是排除手段。签名是**启发式**，不是「绝不会漏掉正确答案」：内容不符只是高度可疑，最终结论必须带不确定性标注。
- **短载荷不建探针（H1 2.12.3）**：`ContentSignature.RequiredPrefixLength` 取 All 签名最远落点与 Any 分支最近落点（含
  `RequirePlausibleBoxSize` 的 4 字节）的较大者；探针可用明文不足该长度时直接放弃快筛（`ZipCryptoProbe` payload 不足、
  `SevenZipStoreProbe` 与 `Rar4StoreProbe` 解压后内容短于 `RequiredPrefixLength` 时返回 null），交回完整解码，避免把短文件误判为内容不符。
- **整段字典被签名否决时默认给出不确定结论**：阶段以 `ExhaustedBySignature` 结束（`StageOutcome` 记录 `fastFilterTested` /
  `fullDecodeTested` / `fastFilterFallback` 及候选确认次数），`Runner.IsInconclusive()` 判定为「无密码 + 阶梯耗尽 + 存在
  `ExhaustedBySignature` 阶段」；控制台与批量汇总用 `PasswordNotFoundInconclusive`（黄色 `!` 头、黄边）而不是确定的「未找到」，
  结果文件追加 `FastFilterExhausted` 说明，账本 `targets[].inconclusive = true`、`counts.inconclusive`（not-found 的子集，
  默认省略 0）、`status` 仍为 `not-found`；`-Resume` 把 `ExhaustedBySignature` 与 `Exhausted` 一样视为已完成，候选计划/字典没变时
  不会因为续跑再完整解一遍。打印 `FastFilterExhausted`（或不确定提示）后继续跑阶梯里的**其余**候选来源（内置库、日期、PIN、
  掩码……），它们不属于快筛覆盖面。
- `-FallbackFullDecode`：否决后仍把字典完整解一遍（无人值守、不能接受「扩展名与实际内容不符」造成的漏判时用）；回退时账本阶段
  `fastFilterFallback = true`，结果不再是「不确定」。
- `APTT_NO_FAST_FILTER=1`：整条快筛关闭，退回 2.6.5 的行为（排查误判时用）。
- `-Budget`（时间预算）下不启用：快筛的并行循环不可中断，会让预算失效。

### 实测

301 条字典（正确密码在末位）、仅数据加密、本机 Debug 构建（i5-13400F，16 逻辑核）：

7z `-mx=0`（Copy）单文件：

| 样本 | 快筛（默认） | 完整解密（`APTT_NO_FAST_FILTER=1`） | 加速比 |
|------|-------------|-----------------------------------|--------|
| 64 MB | 1.0s | 3.45s | 3.5× |
| 256 MB | 1.65s | 16.31s | 9.9× |

两个量级：快筛耗时基本恒定（`候选数 × 7zAES 派生`，与文件大小无关，可占满 16 逻辑核），
完整解密则随文件线性增长（7zAES 派生 + 每候选全文件解密 + CRC）——样本越大，比值越接近
「解密 1 次 256 MB ≈ 50 ms × 300 条」的上限，外推 1 GB 档约 35–40×。

RAR4 存储单文件（`Rar4ArchiveWriter` 合成，`UNP_VER ≥ 29`、数据加密、未加密文件名）：

| 样本 | 快筛（默认） | 完整解密（`APTT_NO_FAST_FILTER=1`） | 加速比 |
|------|-------------|-----------------------------------|--------|
| 64 MB | 1.57s | 3.31s | 2.1× |
| 256 MB | 1.87s | 14.44s | 7.7× |

比值比 7z 低，原因是 RAR4 的 KDF（SHA-1，`2^15`）比 7zAES（`2^NumCyclesPower` 次 SHA-256）
便宜得多，完整路径里「每候选全文件 AES-CBC 解密」占的比重更大——但 AES-NI 下这段很快
（256 MB 单候选约 48 ms），所以同样随样本增大而上升。收益结构与 7z 同形（无校验字段 →
每候选全文件解密）。**真实 `-ma4` 加密样本仍是空白**：本机无 WinRAR，17 个真实 RAR4
档案都是未加密包（不建探针，只用于验证块链走法不误报）。

ZipCrypto 档在本仓只有约 **1.1×**（16MB / 301 条）：`ArchiveContext.TestPassword` 只测最小的
加密条目，而 12 字节头里有 1 个校验字节，错误密码在头解密阶段就被否掉，不会解整个文件；
完整路径代价 ≈ `候选数 × 头解密 + 候选数/256 × 文件大小`，快筛抹掉的是后一项。
这一档的现实意义是「把 1/256 的假阳性全解也省掉」，外加接线样板。

RAR5 **不在快筛范围内**，这是有意的：它有 `PswCheck`，7-Zip 对错误密码在首块就否决，
完整路径的代价本来就只有「一次密钥派生 + 一块解压」。实测一个真实 RAR5 档
（28.9 MB / 41 块 / 加密 + LZMA 压缩）：单候选约 15 ms、整机约 64 个/秒，
快筛能省下的部分不超过一次首块解压，不值得为此维护第三份头解析。

## 版本号与更新检查


**唯一真相源是 git tag**，源码里不存在版本常量。

- csproj 定义 `AppVersion`（默认 `0.0.0`）/ `AppVersionType`（默认 `Dev`），
  写入 `<AssemblyMetadata>`，同时 `<Version>$(AppVersion)</Version>` 让 exe 文件属性同步
- 发布时工作流解析 tag，用 `-p:AppVersion=x.y.z -p:AppVersionType=Type` 注入
- 运行时由 `Program.ResolveMetadata` 经 `AssemblyMetadataAttribute` 反射读取
  （裁剪 + 单文件下可用，IL 链接器默认保留程序集级特性，也不需要 `DynamicallyAccessedMembers`）
- **`publish` 必须重复传版本参数**：它会重新构建，漏传就产出 `0.0.0` 的包

两个必须守住的约束：

1. **版本号必须恰好三段 `x.y.z`**。`Upgrade.IsNewerVersion` 在段数与线上 tag 不一致时
   直接返回 false（"段数不同无法比较，视为不更新"）——静默失效，用户永远收不到更新提示。
   工作流与单元测试都会校验。
2. **"开发构建"的判定必须依据显式标记 `VersionType == "Dev"`，不能依据"版本号是否为 0"**。
   后者在元数据意外缺失时会把发布版误判成开发版，从而静默关闭更新检查。
   CI 的发布产物实测会断言版本号等于注入值——这是唯一能覆盖裁剪路径的检查
   （单元测试跑的是未裁剪的 apphost）。

更新检查在后台异步进行，配置（`lastCheckUpgrade`、`lastNotifiedVersion`）保存在
`%LOCALAPPDATA%\ArchivePasswordTestTool\config.json`。

### 两个独立状态，各管一件事

| 字段 | 职责 |
|------|------|
| `lastCheckUpgrade` | **请求节流**，1 小时一次。GitHub 未认证配额 60 次/小时，1 小时远在限额内 |
| `lastNotifiedVersion` | **每个版本只提示（并下载）一次**，是缩短节流的必要配套 |

早期实现只有「24 小时节流」一个状态，于是「发布紧跟在上次检查之后」的用户要整整一天
才可能看到提示（实测撞到过）。缩短节流会带来重复骚扰，因此必须配合 per-version 去重。
`lastCheckUpgrade` 在**发起请求时**就写入（无论成败），用来约束失败重试频率；
`lastNotifiedVersion` 只在**确实把事办完**（下载成功，或无 exe 资产已引导到发布页）后才写，
否则下载失败会把这个版本永久跳过。

### 自更新：启动即后台下载 + 结束时替换重启

单文件发布的 exe 运行期间无法覆盖自身，因此更新仍要跨进程完成，但**不再等用户下次启动**：

1. **启动时**（`BatchRunner.RunSession` 首屏之后）：由**同一个后台任务**完成
   「查最新版本 → 判定可否自动更新 → 下载到 `自身.exe.new.downloading` →
   按 GitHub 的 `sha256:` digest + 体积校验 → 改名 `自身.exe.new` 并写旁车 `自身.exe.new.sha256`」。
   下载与用户输参数、看引导、测密全程重叠，因此不会再有「测完了才当着用户面下 12MB」。
2. **本次运行结束、备用屏退出之后**（`BatchRunner.Run`）：若 `PendingUpdate.IsReady` 且不是重定向场景，
   `TryApplyAndRestart` 做 `自身 → 自身.exe.old`、`自身.exe.new → 自身`，
   再以**原参数 + `-UpdateRestarted`** 启动新进程，当前进程返回 0。
3. **新进程只认标记**：`Program.RunCore` 在启动路由之前看到 `-UpdateRestarted` 就打印
   「已更新到 x.y.z」并退出，**不重跑**上一次的测密（参数原样透传，照跑等于把长任务又跑一遍）。
4. **Ctrl+C**（`BatchRunner.OnCancelKeyPress`）：有就绪更新才接管——退回主屏、还原标题、
   替换并重启（成功 0 / 失败 130）；没有就绪更新则保持系统默认的中断语义。
5. **兜底路径**：若上次替换后新进程没能起来（用户关窗口、重启失败），`.new` 仍在原地，
   下次启动最早时机（`Program.Main` 第一行，早于任何路由）会照旧替换并重启。

关键取舍：

- **「重命名自身」不需要额外 updater 进程**：Windows 允许重命名正在运行的 exe
- **落盘必须在同目录**：Windows 只允许同卷重命名，跨盘会退化成复制+删除，不再原子
- **先下到 `.downloading` 再改名**：避免半截文件在下个启动被当成有效更新
- **后台下载必须静默**：此时 Spectre 的 Live 区正在逐帧刷新，任何控制台输出都会撕裂画面；
  成败只通过返回值交回主线程，由 `CompleteBackgroundCheck` 在结果面板之后统一说
- **替换排在备用屏退出之后**：新进程的版本号要落在主屏上，否则用户只看到屏幕闪一下
- **重定向（`IsInputRedirected || IsOutputRedirected`）既不下载也不替换不重启**：
  脚本要的是本次的输出与退出码，多拉起一个进程只会打乱调用方解析
- **替换失败时尽力回滚**到旧二进制：`自身 → .old` 未完成则保持原样；已完成而 `Process.Start`
  失败时，磁盘上已是新版本（下次启动生效），当前进程继续用旧映像跑完 —— 不会出现「两个文件都不完整」的状态
- 无 exe 资产或下载失败时退回发布页引导，不阻塞退出

**信任边界：只有「元数据经认证通道获取 + 资产带 `sha256:` digest」才自动替换**。
GitHub 会为 Release 资产提供 digest（现网发布都带），缺失只出现在手工/早期 Release；
而更关键的是**摘要本身也从网络来**——若检查请求走了空 SNI 通道（主机名不校验），
中间人可以连 tag 和 digest 一起伪造，此时摘要只是完整性校验、不是身份认证。
因此：

- 检查请求**先用标准 TLS**（证书链 + 主机名都校验），结果标记为「已认证」；
- 标准 TLS 失败才退回空 SNI，结果只用于「提示有新版本」，**一律不自动替换**，
  只引导到发布页手动下载；
- 两者都不满足时（无摘要、无 exe 资产）同样只提示并引导。
- **「打开发布页」的地址也受这条边界约束**：`html_url` 与 tag、digest 来自**同一次响应**，
  空 SNI 通道下整段 JSON 都能被中间人改写。因此未认证时只打开硬编码的
  `ReleasesPageUrl`（`Upgrade.ChooseReleasesUrl`），认证通道下也只接受 **https 绝对地址**
  （`OpenReleasesPage` 走 ShellExecute，`file:`/UNC/自定义协议一律回落硬编码地址）。
  漏了这一条，提示语说「请前往发布页手动下载」、点确认却被带去任意站点，等于把
  「去哪下载」的决定权交回给可被篡改的一方。

`Upgrade.CanAutoUpdate(authenticated, asset)` 是唯一的准入判定，回归测试锁定它排在下载之前。

`Console.IsInputRedirected` 为 true（管道/无人值守）时既不提示也不下载：12MB 无人消费纯属浪费。

### 下载的候选地址矩阵

下载走「候选地址 × TLS 模式」的兜底矩阵，任一成功即返回：

| 顺序 | 地址 | 说明 |
|------|------|------|
| 1 | `assets[].url`（**API 形式**） | `api.github.com/.../releases/assets/{id}` + `Accept: application/octet-stream`，302 到下载 CDN |
| 2 | `assets[].browser_download_url` | `github.com/.../releases/download/...` |

每个地址都先试**空 SNI**、失败再试**标准 TLS**。空 SNI 不校验证书域名，但它要守的只是
「内容没被改」：摘要已由 `CanAutoUpdate` 保证来自认证通道，被换掉的 exe 过不了 sha256 比对。
**只有资产带 `sha256:` digest 时才启用空 SNI**，否则只走标准 TLS（此时也不会进入自动替换流程，见上节）。

**为什么 API 形式必须排第一**（实测教训）：部分网络环境只阻断 `github.com` 的 TLS 握手，
`api.github.com` 却通畅。此时更新检查正常（能查到新版本），但 `browser_download_url` 指向
`github.com` → 握手失败 → 「发现得了却下不下来」。API 形式复用已经打通的那条通路。

两个配套细节：

- `Accept: application/octet-stream` **必须显式声明**：否则 API 把资产当元数据返回 JSON，
  200 却下错内容（会被 digest 校验拦住，但白跑一次）
- 下载用 `ConnectTimeout = 30s` + 整体 `Timeout = 10min` 分离设置：候选最多试 4 次，
  沿用整体超时会让一个静默丢包的地址把退出卡住半小时

## HTTP 传输

`HttpTransport` 是**唯一**的 `HttpClient` 构造点，统一装配 User-Agent
（`ArchivePasswordTestTool x.y.z-Type`）。两种客户端：

| 工厂 | TLS 行为 | 用途 |
|------|----------|------|
| `CreateClient` | 空 SNI，仅豁免证书域名不匹配（链与有效期仍校验） | 更新**下载**与检查的降级路径——部分网络环境按 SNI 域名嗅探并阻断 `github.com`；结果不足以作为自动替换依据 |
| `CreateStandardClient` | 标准 SNI + 完整校验（可选 `followRedirects`，默认 true；在线服务传 false） | 在线服务、更新检查的首选（唯一能认证来源的通道）与下载的回退路径 |

两者都接受可选的 `connectTimeout`：大文件下载需要「短建连（30s）+ 长传输（10min）」，
避免静默丢包的候选地址把退出卡住。

在线服务必须用标准客户端：其地址可由 `-Api` 指向任意端点，空 SNI 会豁免域名不匹配，
等于对任意地址放宽校验。同时它**禁止自动跟随重定向**（`followRedirects: false`）：回传请求体含验证材料与明文密码，
3xx 交给对端指向任意主机（307/308 还会原样带上请求体）等于把敏感数据送出去；3xx 直接按非 2xx 失败。

**显式授权（opt-in）**：`-OnlineLookup` 开启查询、`-ShareFoundPassword` 开启回传，默认均关闭；
`-NoQuery` / `-NoReport` 保留为显式关闭且优先。`Options.QueryOnline` / `ReportOnline` 是唯一授权来源，
`Sync.RequestOnlinePassword` / `ReportFoundPassword` 均带 `authorized` 参数，未授权直接返回（零外发，纵深防御）。
任务开始时 `Sync.AnnounceOptIn` 对已配置地址且显式开启的功能提示一次连接地址与出网数据。

**客户端加固**：`OnlineService.IsSupportedUrl` 只接受绝对 http/https 地址（非 http(s) 直接拒绝并提示 `OnlineInvalidUrl`）；
响应体按解压后字节边读边限（`MaxResponseBytes = 64 KiB`，超限抛 `OnlineResponseTooLarge`，不整体读入）；
下发密码长度上限 4096。地址**不是 HTTPS 且不是环回**时，查询与回传都会先打印一次明文传输提示
（回传内容是「验证材料 + 明文密码」，明文上网等于把密码交给整条链路）。
只提示一次：`Sync` 用 `int` + `Interlocked.CompareExchange` 做闸，避免每个包刷屏。
判定集中在 `OnlineService.ShouldWarnInsecure`（纯函数，便于单测）。

### 在线服务契约

索引键是**验证材料算出的 id**，不是整文件哈希：客户端只读归档头与一小段密文（≤1 MiB + 1056 B），
服务端从收到的材料自己重算 id —— **仅凭 id 不能投毒**，但持有归档材料的人仍可付 PoW 成本提交任意候选密码，
所以服务端不能把提交当事实：参考实现（2.12.3 起）按 `(id, password)` 存**候选 + ok/wrong 票数**，提交只给对应候选加票、
绝不覆盖/删除其他候选，查询只返回 `okVotes ≥ 1` 且净票数最高者；PoW 通过只说明 `proofStatus = valid`，
`verification` 永远是 `unverified`，客户端命中后仍由本地 7z.dll 完整解包确认。客户端也不必把几十 GB 的包读一遍。完整规范见 [`docs/ONLINE-SHARE-PROOF.md`](ONLINE-SHARE-PROOF.md)。

```text
查询  GET  {url}?id={proofId}  → 200 + {"password":"..."}（404/空=无记录）
回传  POST {url}  body {"format","header","sample","password","pow","result"} → 2xx + {"id":"..."}
```

回传响应里的 `id` 是服务端重算的结果：与本地不一致就告警（`OnlineIdMismatch`）——
那是两端规范化实现漂移的唯一实时信号，否则表现只是"查不中"。

部署实际服务后修改 `ServiceEndpoints.DefaultOnlineServiceUrl`（默认占位地址指向本机保留端口，
未修改时提示"未配置"并跳过，保证离线环境不会因超时拖慢启动）。

所有 `APTT_*` 与 `CI` 环境变量读取集中在 `Configuration/AppEnvironment.cs`（变量名与动态读取语义保持不变，
业务模块不直接调用 `Environment.GetEnvironmentVariable`，由 `ArchitectureTests` 守卫）；优先级判断仍留在
`OptionPolicies` 等纯函数中，由 `OptionPriorityTests` / `InvariantTests` 锁定。

并发与 GPU 资源上限口径统一在 `Configuration/ResourceLimits.cs`（M12）：`Planner` 线程模式用物理核数默认值、
快筛与 `-Check` 用逻辑核数默认值，二者都由 `APTT_PARALLELISM` 只收紧不放大；`MultiProcess.ResolveWorkerCount` 经
`ResourceLimits.WorkerCount` 统一「`APTT_WORKERS` 显式优先、否则逻辑核数、最后受总并发上限截断」；GPU 阈值覆盖
（`APTT_GPU_MIN`，0 有效）与剩余预算 ≥ 30 秒判定也走同一策略对象。纯函数 `ApplyCap` / `ResolveWorkerCount` /
`ResolveGpuMinPasswords` / `GpuBudgetAllows` 由 `ResourceLimitsTests` 锁定，不引入全局 `IResourceGovernor` 抽象
（当前逐包串行，没有多归档并发预算场景）。

### 在线共享防伪（PoW）

上游把提交门槛从「算个哈希」换成了「证明自己算过内存硬函数」：客户端按归档头与一小段密文
算出验证材料 → 材料规范化得到 id → 对 id 做 Argon2d + 默克尔承诺，服务端按同一套规则复算。
之所以只有算过才知道，是因为 Argon2d 的生产参数要填 4 GiB 内存，批量伪造在主板上不划算。

**三段都已落地**：

- 算法层 `Proof/`：Argon2d、Blake2b、MemoryHardPow、MerkleCommitment、PowSeed、
  ProofCanonical、ProofFormat、ProofMaterial
- 材料提取 `Proof/ProofMaterialReader`：从归档里取 `header`（≤ 1 MiB）与 `sample`（≤ 1056 字节）
- 协议接线：`Sync` / `OnlineService` 用材料 id 查询、回传时附带 PoW；`Runner` 只在
  真要发请求时才提取材料（查询与回传共用一份缓存）

材料提取的硬性约束是**读多少字节由结构决定，不由文件大小决定**——这正是相对旧契约
（整文件 SHA-256，几十 GB 要全读一遍）的核心改进：

| 格式 | header | sample |
|------|--------|--------|
| 7z 明文头（单文件 / `-mhc=off`） | 起始头 ‖ 明文头 | 首个链首为 AES 的 folder 的打包流 |
| 7z 编码头（多文件默认，LZMA1） | 起始头 ‖ **展开后**的明文头 | 同上 |
| 7z `-mhe=on` | 起始头 ‖ 编码头 ‖ 它的密文打包流 | 无（没有密码解不开头） |
| RAR4 数据加密 | 签名 ‖ 主头 ‖ 首个加密文件头 | 该文件数据区 |
| RAR4 `-hp` | 签名 ‖ 主头 ‖ 512 字节加密头窗口 | 无 |
| RAR5 数据加密 | 签名 ‖ 主头 ‖ 带加密记录的文件头 | 该文件数据区 |
| RAR5 `-hp` | 签名 ‖ 加密头 ‖ 16 IV + 16 密文 | 无 |
| ZIP（ZipCrypto / AES） | 首个加密条目的本地头 | 该条目密文（1024 与 32 两段规则） |

几处需要单独记住的边界：

- **多文件 7z 的头默认被 LZMA1 压缩**（`kEncodedHeader`），所以需要 `Formats/LzmaDecoder`：
  头未加密，展开它不需要密码，材料仍与密码无关。单文件 7z 的头是明文。
- **分卷必须按逻辑流读**（`Formats/LogicalFileStream`）：只读首卷会让 `sample` 截在卷边界上，
  同一份数据算出另一个 id。
- **没有密文就不提交**：空文件条目、未声明大小的加密条目、明文归档（无加密即无材料）一律
  返回 `null`（提示 `OnlineMaterialUnavailable` 并跳过共享）。
  17 个真实未加密 RAR4 样本实测全部返回 `null`，符合预期。

**成本必须记住**：查询只读归档头（毫秒级，与体积无关）；回传要算一次生产参数的证明，
本机（i5-13400F，Debug）实测 **33 s / 4 GiB 峰值内存**，比一次完整测密还贵。
所以它只在「确实要提交」时算一次，并且先打印 `OnlinePowComputing` 再停住——
否则用户会以为程序卡死。内存不足时 `OutOfMemoryException` 被 `Sync` 捕获成黄色提示，
不影响本地测密结果与退出码。

**密码来自服务端时不回传**（`foundStage == online` 即跳过）：上游会在查询命中并测通后再回传一次，
等于每次缓存命中都白付一次工作量证明。本仓实测同一个包第二次运行 **30+ s → 0.4 s**。

服务端侧有一个可跑的参考实现 [`tools/ProofServer`](../tools/ProofServer/README.md)：
只做查询/验 PoW/落库，直接链接客户端 `Proof/` 的同一份源码，两端不会漂移。
本机已实测「首次回传落库 → 二次运行查询命中」的完整闭环。

**参考实现仅限本机回环地址（2.12.3 加固，不做公网部署 / Kestrel）**：

- `--url` 只接受 `localhost` / `127.0.0.1` / `[::1]`，其他主机名或地址启动即退出码 2；README 明确禁止公网暴露。
- 每连接一个线程池任务异步处理（慢 POST 不阻塞 GET）；并发上限 32（满回 503），按来源 IP 每分钟 30 次（超回 429 + `Retry-After`）。
- 请求体流式读取（`RequestBodyReader`）：边读边计字节，超 8 MiB 即停（`Content-Length` 超限不读正文直接 413；chunked 中途超限同样 413，
  不再 `ReadToEnd` 造成数倍内存放大）；空闲 5 s / 总时长 15 s 超时后强制断开连接并释放并发槽位（HttpListener 请求流不响应取消，实测靠
  `Response.Abort()` 解除阻塞读）。
- 字段在 base64 解码**前**检查长度：header ≤ (1 MiB+2)/3×4 字符、sample ≤ 1056 字节对应 base64、password ≤ 4096 字符、pow ≤ 512 KiB；
  format 必须是已定义枚举值。
- 候选上限每 id 8 个（满后拒绝新候选，已有候选仍可加票）；旧版单密码 `passwords.json` 启动时自动迁移为候选/票数格式，文件损坏直接报错。
- 由新的 `tools/ProofServer.Tests`（入 `.sln` 与 CI）守护 27 项：票数/防覆盖/迁移/损坏、HTTP 防投毒/非法 PoW、Content-Length 与 chunked
  超限、超长字段、慢 POST 并发不阻塞、空闲超时释放槽位、并发 503、限流 429、非回环地址拒绝、流式读取器超时与取消。

上游的 scaling 基准（`HeavyFact`，需 `APTT_HEAVY_TESTS=1`）本仓未移植，也未跑。

## 测试

```text
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj
```

- xUnit 2.9.2 + VSTest adapter，net10.0
- 样本夹具 `TestDataFixture` 幂等生成 `TestData/`（不入库）：需要 7-Zip CLI；
  可用 `APTT_SEVEN_ZIP_EXE` 指定路径，或把独立 `7za.exe` 放到 `tools\7zip\full\7z.exe`；
  精简版没有 `7z.sfx` 模块时，SFX 样本退化为「PE stub + 7z 数据」合成。
  RAR 系样本由 `Infrastructure/Rar5ArchiveWriter` 纯托管合成（固定盐/IV，字节可复现），不需要 WinRAR，CI 上照跑
- 覆盖范围：格式识别（含 SFX 签名偏移）、分卷收集规则、字典消费语义（含并发出队）、
  多进程协议与批大小调度、在线服务交互（内置 fake HTTP server）、多语言资源一致性、
  源码编码与 CET 位、以及针对真实 exe 的端到端矩阵

### 测试稳定性（flake 防治）

用例要在「慢一点、换个时序」的机器上同样通过：

- **不猜瞬时状态**：断言「最终不存在」时给上限（如 3 秒）轮询，而不是 sleep 一个固定值后断言一次。
- **失败路径也要清理**：产品侧写临时文件一律 `try/finally`，任何异常路径都不留 `.tmp`；
  否则「偶发失败」会被误判成排程概率问题——`EmbeddedSevenZipTests` 就踩过一次：同一提交
  CI 失败、Release 成功，最后定位到产品侧清理与断言之间的时间差。
- **样本自己造**：归档样本由 `Rar5ArchiveWriter` 或 7-Zip CLI 现场合成，不依赖本机装了什么。
  依赖外部工具的真实代价是「CI 上没有 → 用例静默 return → 永远绿但什么都没验」。
- **共享夹具只许串行**：`TestDataFixture` 每次构造都会**覆盖重写** RAR 样本（清掉旧分卷）。
  自己 `new TestDataFixture()` 的测试类必须加入 `TestDataCollection`，否则它的构造会与集合内的
  读样本用例并行，读者可能拷到刚被截断的文件——本地稳定复现
  `RarTruncationTests.CompleteRarIsNotFlagged(Rar5Split.part1.rar)`，CI 上表现为
  `JunkPrefixedCutTailIsDetected` 偶发 `Applies=false`。
- **不写绝对耗时断言**：性能用例只断言正确性与相对关系，绝对耗时会随机型、负载、杀毒软件波动。

### 断言必须与界面语言无关

- E2E 判据统一使用 ASCII 密码 `Correct123!`，绝不断言中文文案
- 需要断言"某提示未出现"时，**文案从各语言资源枚举**，不能写死一两种语言——
  写死会在其它 UI 语言下永不命中（假绿），失败被静默吞掉

> 输出编码：主程序在 `Console.IsOutputRedirected` 时把 stdout/stderr 改为 **UTF-8 无 BOM**
> （见 `Program.Main`）。默认编码是系统 OEM 代码页（中文 Windows = 936/GBK），
> 而界面支持 5 种语言——法语重音、俄语西里尔在 GBK 下无法表示，会变成 `?`（数据损坏）。
> **任何 `RedirectStandardOutput` 的测试都必须显式设 `StandardOutputEncoding = UTF8`**，
> 否则读到的中文是乱码。

### 关键守护测试

| 测试 | 守护的内容 |
|------|-----------|
| `LocalizationTests` | 五套 resx 键集一致、占位符一致、无空值、`ResourceManager` 能解析每种语言、`Designer` 属性覆盖所有键 |
| `CetCompatTests` | apphost 的 `IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS(20)` 不含 CET 位 |
| `VersionMetadataTests` | 版本号恰好三段、元数据注入生效、`Version` 确实来自元数据 |
| `SourceEncodingTests` | 全仓源码文件为 UTF-8 无 BOM |
| `ConsoleInitializationTests` | 控制台初始化早于更新检查、备用缓冲区进入后首帧前再修字体、退出双路径还原、字体写入读回校验、两种结构声明都在 |
| `FormatCapabilitiesTests` | 格式能力表（M8）：四种格式 CLSID 映射与未知格式全不支持、快筛探针类型、hashcat 导出模式与 `HashcatModeCatalog.Exportable` 完全一致、截断/范围/proof/多进程资格、GPU 阈值档与默认 effort 规则 |
| `HeaderParsingRobustnessTests` | 归档头异常输入鲁棒性（M13/M15-4）：固定种子 SplitMix64 变异 7z golden corpus（含文件入口）、ZIP 中央目录与本地头、RAR4 布局、RAR5 头/加密参数/vint/extra，覆盖截断/位翻转/随机字节/超大字段；显式回归 `nextHeaderOffset + nextHeaderSize` 越过 `long.MaxValue` 的溢出路径；M15-4 起对每个解析结果断言 `offset + size` 落在输入流内、长度字段非负且不超过解析上限，并显式回归 RAR5 第 10 字节 vint 溢出 |
| `ConfigurationTests` | 配置口径（M9）：`AppEnvironment` 变量名与 README 外部契约一致、`PositiveInt`/`NonNegativeInt`/`IsSetToOne` 既有语义（动态读取）、`ServiceEndpoints` 默认占位地址与 `Sync.IsConfigured` 口径 |
| `FastFilterTests` / `FastFilterEndToEndTests` | 快筛适用边界（AES / 压缩条目 / 未知扩展名 / 非 ASCII 密码一律退回完整解密）、候选上限是保险丝、探针异常退回复核、`RequiredPrefixLength` 与短载荷不建探针、内容不符缺省 `NoMatch`；端到端对照 `APTT_NO_FAST_FILTER`、`-FallbackFullDecode`、假阴性场景默认给出「不确定未找到」及账本字段（`inconclusive` / `exhaustedBySignature` / `fastFilterTested` / `fullDecodeTested` / `fastFilterFallback`）与回退后找回密码 |
| `SevenZipStoreProbeTests` / `Rar4FastFilterTests` | 7z 与 RAR4 两档的探针判定与端到端：正确/错误密码、非 Copy 编码与 `-mhe` 一律不适用、多文件 store（含 LZMA 编码头、`-mhc=off` 明文头、首个条目为空流时按下一条目映射）、RAR4 多文件取首个条目、部分加密（明文 + 加密条目，走真实 `ArchiveContext` 断言 `SupportsQuickTest` 且不建探针）、`APTT_NO_FAST_FILTER` 对照、短于签名所需长度的载荷不建探针、文本冒名 `.mp4` 时默认给出不确定结论而 `-FallbackFullDecode` 能找回密码 |
| `ArchiveTruncationTests` / `ZipTruncationTests` / `RarTruncationTests` | 三形态截断：完整档不误报、分卷求和、缺尾卷报残缺、非对应格式不适用；**前置杂数据与 SFX** 按格式检测给出的起点计算（完整包不误报、被截断仍抓到、端到端 exit 1） |
| `Rar4TruncationTests` | RAR4 块链走法：完整档不误报、切尾报残缺、前置杂数据按扫描起点走、头加密判「不适用」（`Rar4ArchiveWriter` 现场合成样本） |
| `Argon2dTests` / `MemoryHardPowTests` / `PowDemoTests` | PoW 算法层：Argon2d 与 BLAKE2b 对照、篡改/锚点/多 lane/往返、默克尔承诺；`HeavyFact` 五例为生产参数基准，默认跳过 |
| `ProofMaterialTests` | 材料提取：文档测试向量、7z 明文头/编码头/密文头、多文件固实与非固实、分卷与拼接等价、ZipCrypto 与 RAR4/RAR5（合成样本）各形态、无密文即拒收 |
| `LzmaDecoderTests` | LZMA1 原始流解码：liblzma 生成的内联向量，加多文件 7z 的头必须解成 well-formed 结构 |
| `UpgradeTests` | 版本比较/节流/每版本只处置一次、下载门槛（认证元数据 + sha256 摘要）、候选地址顺序、自更新的退出时机（后台静默下载 → 备用屏退出后替换 → 重启标记只报版本号、不重跑）、打开发布页的地址只采信认证通道的 https `html_url`（未认证/非 https 一律回落硬编码发布页） |
| `MultiProcessBatchSizeTests` | 每个工作进程至少分到一批活 |
| `MultiProcessFailureTests` | worker 无回复退出按异常报错、收尾时重投队列不得残留（漏测不许报"未找到"）；异常计数累计（`WorkerFailures`/`RequeuedBatches`/`RequeuedPasswords`） |
| `WorkerJobObjectTests` | 进程树清理（M10）：`KILL_ON_JOB_CLOSE` Job Object 关闭后已分配子进程被内核终止（真实子进程故障注入） |
| `DictionaryEncodingTests` | 字典编码探测（GBK/UTF-8/BOM/截断尾字符）与真实密码可读性 |
| `ResultsWriterTests` | 结果文件密码行三态；保存询问按"已探测"而非"已加密"守卫；`-RedactPasswords` 下命中密码行与整份结果文件写 `<redacted>`（未找到/未加密语义行不变） |
| `OnlineServiceTests` / `OnlineTransportTests` / `RedactionEndToEndTests` | 在线共享（opt-in）：只给 `-Api` 未给开关时零网络请求；`-OnlineLookup` 只查不回传、`-ShareFoundPassword` 才回传（PoW 可验）；`-NoQuery` 优先于 `-OnlineLookup`；非 http(s) 地址本地化告警且不发请求；3xx 不跟随（查询与回传两条路径，重定向目标零请求）；响应体超 64 KiB 拒绝；`-RedactPasswords` 下账本/运行日志/失败清单与 `-Resume` 跳过输出均不含明文（控制台仍显示），不加开关保持旧版明文落盘；环路假服务端用独立后台线程收发（不占线程池），避免并行全量测试线程池饥饿把 5 秒超时打成偶发失败 |
| `HashingProgressTests` | M15-3：归档身份与字典内容指纹的流式哈希进度回调严格递增、终值等于总字节数、不改变摘要结果（多卷/多字典跨文件累计） |
| `M15BenchmarkTests` | M15-2 重型基准（`APTT_HEAVY_TESTS=1` 手动跑）：账本逐包整体重写随目标数扩展、归档身份/字典指纹哈希吞吐，只打印实测数据不设墙钟阈值 |
| `LedgerTests` / `ExitCodesTests` / `SelfCheckTests` | P1 自动化层：账本状态口径与计数（found/not-found/skipped/password-mismatch/error，及 not-found 子集 `inconclusive`）、camelCase 字段契约、原子写无残留、逐包重写（≤200 目标保持每目标落盘）、>200 目标自动节流（每 25 条或每 5 s、`Flush()`/批次结束强制落盘）、`-Json` 参数校验、可选 `runId` 与阶段 worker 异常计数（0/缺失省略，兼容旧账本）；默认退出码逐条锁定（0 含未找到）与 `-StrictExitCodes` 四码矩阵（错误优先、跳过不计未命中）；自检行序与 `[check]` 前缀、dll 不可用回落内嵌、原因压单行 |
| `DictionaryPlannerTests` / `DictHistoryTests` | P2 字典治理：目录递归只收 `*.txt`、四档排序语义（given/name/size/hitrate）、去重、空目录报错；历史文件缺失/损坏不阻塞、runs/hits 速率、大小写不敏感、camelCase 无 BOM、无变更不落盘 |
| `ArchiveSelectionTests` | P2 输入治理：通配与子串排除、大小写不敏感、`-Ext` 归一化与非法值、分卷按基础扩展名放行、目录扫描计入 `Excluded`、显式文件不受过滤、`-FileList` 注释/相对路径/缺失条目/空清单 |
| `ConfigFileTests` | P2 配置：驼峰键与相对路径解析、未知键/坏 JSON/缺文件报错、CLI 覆盖配置、`dict`/`ext`/`exclude`/`fileList` 接线 |
| `RunLogTests` | P2 日志：TSV 八字段、密码内制表符/换行不破坏行结构、汇总计数、跨写入器追加、UTF-8 无 BOM、父目录自动创建；可选头部 `runId=`、非零 worker 异常计数时行尾追加 `workerFailures=`/`requeuedPasswords=` 且前 8 列不变 |
| `ResumeTests` / `ResumeIdentityTests` / `ResumeEndToEndTests` | P3 断点（Manifest v2）：只跳身份一致的 `found`、只跳 `not-found` 且指纹全匹配的 `Exhausted` 阶段（`Timeout`/`Error` 重跑）；反例集覆盖同长度同时间戳改字典内容、替换归档/替换分卷/缺卷、掩码/字符集/范围/增量/规则/内置库/effort 变化、阶段目录版本变化、旧账本与缺字段 fail-closed、任务清单/阶段输入失配；账本缺失/损坏降级、`-Resume` 缺 `-Json` 报错；端到端真跑两次进程，断言 `resumed`、`targetIdentity`、累计 `attempts`、阶段轨迹不丢 |
| `ScanTests` / `BatchInputEndToEndTests` | P5/P2 端到端：`-Scan` 不测密码且账本 `status=scanned`、严格模式扫描错误 exit 3、`-Log` 可写；`-D` 目录、`-Ext`/`-Exclude` 过滤、`-FileList` 多条目、运行日志记录命中 |
| `EmbeddedSevenZipTests` | 内嵌 `7z.dll` / 许可证存在性、提取落地尺寸、缓存复用、并发提取不互相踩踏 |
| `EndToEndTests.EmbeddedSevenZipWorksWhenNoInstalledSevenZip` | 强制走内嵌 dll 时真的能解包破密（语言无关判据：exit 0 + ASCII 密码命中） |
| `MemberPathGuardTests` / `ExtractionTests` / `ExtractionSecurityTests` | S1 解压成员路径护栏（绝对路径/`..`/ADS/设备名/尾点空格）与真实解包；安全解压（PR-2）：真机 junction 拦截（目标祖先/目标内部）、悬空 junction 检测、`QueryReparsePoint` 三态区分、`Unknown` 在 Find/Ensure/CreateNewFile/MergeStaging 全部 fail-closed 阻断且无副作用、符号链接（本机允许时）、staging 失败清理、文件数/总字节/单文件上限、`CREATE_NEW` 不覆盖、句柄复核与合并拒绝重解析目标、CLI 接线与 `-ExtractMax*` 选项 |
| `tools/ProofServer.Tests`（独立测试工程，入 sln 与 CI） | `PasswordStoreTests`（票数/防覆盖/负票不隐藏/净票排序/仅负票无结果/重载持久/旧格式迁移/损坏抛错/候选上限 8）、`ProofServerHostTests`（查询与回传、非法 PoW、仅负票不服务、HTTP 层防投毒、未知格式/坏 JSON、Content-Length 超限不读正文即 413、chunked 流式中途 413、超长字段 400、慢 POST 不阻塞并发 GET、慢 POST 空闲超时释放槽位、并发 503、限流 429、非回环地址拒绝）、`RequestBodyReaderTests`（限内读取、可寻址/不可寻址超限、空闲超时、总时长超时、调用方取消传播） |
| `CursorTests` | S2 游标契约与并发用法（并发纯 Pop / 并发纯 PopBatch / 顺序混用） |
| `CandidateSourceTests` / `StreamingCursorTests` / `OptionsGenerationTests` | S3 候选算法保真（掩码/区间/增量/规则/日期/内置库，期望值用真实 archpass 实测）与生成参数解析（含 `-Rules` 缺 `-D` 报错、`-Charset` 缺省 0-9 在前） |
| `LadderTests` | S4 档位阶段表、NoFallback、显式候选优先、wordlist-rules 不含原词（Total=base×4）、`-Rules` 覆盖默认规则集、未知规则报错、ParseEffort |
| `FailureLogTests` | S4 失败清单 kind 分类、JSONL 追加、`-NoFailureLog` 关闭、找到且解压正常不记录 |
| `EndToEndTests`（S4 新增 6 例） | `-p` 无字典破解、NoFallback 无源 exit 1、`-Expect` 不一致 exit 1 / 一致 exit 0、`-Mask` 现场建包破解、`-Budget` 超时 exit 0 |
| `EndToEndTests`（P1 新增 7 例） | 账本真实落盘与字段（`counts`/`probe`/`password`）、`-Json` 缺值 exit 1、`-StrictExitCodes` 的 0/2/3 三态、`-Check` 无任何输入即可完成且输出 `[check]` 行 |
| `InvariantTests` | 隐式不变量真值表：单方法 exactly-once、Reset/Prepend 语义、`Total` 可空、控制字符过滤、GPU 阈值边界、批大小公式、无静默漏测、跨阶段不去重（30 例，含 6 条 CORRECTION） |

## 控制台显示适配（Windows）

界面 5 种语言 + Spectre 的 Unicode 边框，在中文 Windows 的默认控制台上会被两件事破坏，处理都在
`Program.InitializeConsole` / `WindowsNativeMethods` 里：

- **代码页**：控制台默认跟随系统 ANSI 代码页（936/GBK），法语 é、俄语西里尔字母会被编成 `?`
  （数据损坏，不是显示问题）。重定向时切 UTF-8（输出要被别的工具读，必须自描述）；交互终端同样
  切，并显式 `SetConsoleOutputCP/SetConsoleCP(65001)`——`Console.OutputEncoding` 的 setter 不一定
  同步原生输入侧。设置之前先 `CaptureConsoleCodePage()` 记原值。
- **字宽**：Spectre 按 Unicode East Asian Width 把 `± → … · °` 当一格，而东亚默认字体（新宋体 8x16）
  画成两格，于是"正好铺满一行"的内容折行，备用缓冲区里 Live/Progress 的光标回退量错位。程序改不了
  字形宽度，只能实测后换字体：写一个 `±` 看光标前进几格，两格时依次试 Consolas / Lucida Console /
  Courier New，已经一格就不动用户的字体。拉丁字体没有 CJK 字形，中文由 conhost 回退渲染，不会变方块。
- **进入备用缓冲区后要再修正一次**：conhost 的备用缓冲区有独立字体，切进去会被恢复成默认字体；
  修正必须发生在首帧绘制之前（`Ui.RunInAlternateScreenWhenSupported`）。
- **退出必须还原**：从终端启动时窗口属于 shell，字体与代码页是用户的设置；不还原会让后续 cmd/pwsh
  一直停在我们换的字体上。正常返回走 `finally`，`Environment.Exit`（错误路径、Ctrl+C 接管）走
  `ProcessExit`，靠内部标记幂等。
- **写字体的两个坑**：① conhost 对「内联 `fixed char[32]`」与「定长字符串 `ByValTStr`」两种结构声明
  接受度不同（一个方向只认其中一种），所以两种都保留、都试；② `SetCurrentConsoleFontEx` 会返回
  `true` 却只应用字号，必须读回字体名比对才算成功。还原时字宽固定传 0——把读回的 8 这类具体值原样
  写回，conhost 会认为「字体 + 该字宽」不合法而只改字号。

## 字典编码

`DictionaryEncoding` 按文件探测编码，**不能硬定 UTF-8**：GBK 密码本（简中 Windows
记事本另存为 ANSI 的默认结果）整份读成乱码时，密码就在字典里也必然报"未找到"。

探测顺序：BOM → 严格 UTF-8 校验（64KB 窗口，容忍切在多字节字符中间）→ GBK(936) → 系统 ANSI。
探测到非 UTF-8 时界面会提示一行，避免用户对"怪字符"密码困惑。

两个 .NET 陷阱：

- `Encoding.Default` 在 .NET Core 起**恒为 UTF-8**，不是系统 ANSI
- `Encoding.GetEncoding(936)` 需先 `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`
  否则抛 `NotSupportedException`。该包在 .NET 10 内置（`NU1510` 会提示无需显式引用），
  但**引用 `CodePagesEncodingProvider` 会让裁剪器保留整份代码页数据：实测 +494 KB（+4%）**。
  这是"能破解 GBK 字典 vs 不能"的必要代价。

## 多语言资源约定

- 五套 resx（`Resources.resx` 中性 + `ResourcesZhCn` / `ResourcesJa` / `ResourcesFr` /
  `ResourcesRu`）必须**键集一致、占位符一致**：缺键会在运行时静默回退英文，
  丢 `{0}` 会丢参数
- **不生成卫星程序集**：各语言 resx 的文件名去掉了 `.Culture` 段，再用 `LogicalName`
  指定 `{BaseName}.{culture}.resources` 直接编进主程序集。原因是 Native AOT 无法打包
  卫星程序集，否则产物必然是「exe + 语言目录」，与「单 exe 下载 + 自更新替换单文件」冲突
- `Resources.Designer.cs` 是手工维护的（无 VS 设计器自动同步），新增 resx 键后
  必须同步添加属性，否则代码里无法强类型引用。所有属性都走 `EmbeddedResourceManager`，
  不能用默认的 `ResourceManager`——后者只在卫星程序集里找 culture 资源，
  资源编进主程序集后它只会返回英文
- `EmbeddedResourceManager` 的 culture 参数可能为 **null**（`Designer` 传进来的是
  `resourceCulture`）：必须回退到 `CultureInfo.CurrentUICulture`，否则全部界面都是英文
- `zh` / `zh-Hans` / `zh-CHS` / `zh-SG` 等别名统一归到 `zh-CN`；
  `zh-Hant` 系（繁体）不在支持列表内，按 culture 链回退到英文

## 构建与发布

```text
dotnet build -c Release

# 形态 A：单文件 + 裁剪 + bundle（CI 构建验证，不对外发布）
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64.pubxml

# 形态 B：Native AOT（默认自动用 UPX 压缩；upx.exe 自动获取）—— **对外发布就是这个**
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64-aot.pubxml -o dist\aot
```

**为什么命令里要写 csproj**：`-p:PublishProfile` 的路径相对**项目目录**解析，不指定项目就在仓库根
发布了整个解决方案——那个配置文件在测试项目里不存在，会多出一条 NETSDK1198 警告，并在
`ArchivePasswordTestTool.Tests\bin\Release\net10.0\publish\` 里凭空产出一份无意义的发布。
测试项目已设 `IsPublishable=false`（`Publish` 目标的条件就是它），所以从根目录发布也不会再出这些噪音；
显式写 csproj 是为了让意图明确、也避免误发布将来的其他项目。

两种形态都只产出一个 exe。单文件落在默认目录 `bin\Release\net10.0\win-x64\publish\`，AOT 在 CI 里被 `-o` 重定向到 `dist\aot\`。

**为什么 AOT 必须单独指定输出目录**：两种形态默认写同一个 `publish\`，顺序执行会互相覆盖（先构建的产物被后构建的抹掉）。CI 的 `Publish single file` 与 `Publish Native AOT` 是连续两步，不分开就必然踩到。

**为什么叫 `dist` 而不是 `artifacts`**：`artifacts/` 在 .NET 8+ 是 SDK 托管输出目录的名字（`--artifacts-path` / `UseArtifactsOutput`），而本仓库实测 `--artifacts-path` 会让 `TestPaths.FindRepoRoot()` 找不到仓库根、大量测试假失败。用同名目录会误导后来的人以为是那个东西；`dist`（distribution）语义也更准确——这里是最终分发产物，不是中间产物。

| 形态 | 体积 | 启动（热，交替 10 次） |
|------|------|------------------------|
| 单文件 + 裁剪 + bundle | 13.31 MB | 335 ms |
| Native AOT | 11.30 MB | 130 ms |
| AOT + UPX | 4.17 MB | 108 ms |

均含内嵌的 `7z.dll`（+1.92 MB 未压缩；内嵌前后逐形态增量见「内嵌 7z.dll → 体积代价」）。

几个刻意的取舍：

- **`PublishTrimmed` + `BuiltInComInteropSupport`**：裁剪默认禁用内置 COM 互操作，
  必须显式启用，否则运行时抛 "Built-in COM has been disabled via a feature switch"。
  COM 部分用 `[LibraryImport]` 源生成 P/Invoke，AOT 另需
  `[GeneratedComInterface]` / `[GeneratedComClass]`（详见下文「Native AOT」）。
- **不启用 `InvariantGlobalization`**：不变全球化会把 `CurrentUICulture` 固定为
  InvariantCulture，ResourceManager 只探测中性资源，中文卫星资源完全失效
  （实测卫星 dll 就在 exe 旁也回退英文）。体积收益仅约 0.16MB。
- **单文件形态不用 UPX**：与 `PublishSingleFile` 的 bundle 机制不兼容——host 启动需按
  原始布局从磁盘读自身文件提取运行时组件，改写布局即失败。bundle 内置 deflate 已是等效手段。
  **AOT 形态可以**：产物是普通原生 PE，没有 bundle 自解压过程。

### 构建期 MSBuild 任务

csproj 里的 `EnsureResvgToolTask` / `EnsureUpxToolTask` / `EnsureSevenZipDllTask` / `PackAppIconTask` 都是 `RoslynCodeTaskFactory` 内联任务，但**源码不在 csproj 里**——`<Code Source=...>` 指向仓库根的 `build/`：`BuildTasks.cs`（前三个「定位或下载外部工具」共用同一份 `BuildTaskHelpers`）与 `AppIconTask.cs`（把 resvg 渲染出的 PNG 帧装进 ICO）：

```xml
<UsingTask TaskName="EnsureUpxToolTask" TaskFactory="RoslynCodeTaskFactory" AssemblyFile="$(MSBuildToolsPath)\Microsoft.Build.Tasks.Core.dll">
  <ParameterGroup> ... </ParameterGroup>
  <Task>
    <Code Type="Class" Language="cs" Source="$(MSBuildThisFileDirectory)..\build\BuildTasks.cs" />
  </Task>
</UsingTask>
```

`<ParameterGroup>` 必须留在 csproj（MSBuild 靠它做参数校验与类型转换），只有 `<Code>` 换成了引用。

为什么不用 CDATA 内嵌：

- CDATA 里写 C# 没有语法高亮、补全、重构和错误提示，改错只能靠构建时报错发现；
- 两个任务原先各自复制了一份 `GetBytesWithRetry` / `Describe` / TLS 设置，改一处漏一处；现在统一为 `BuildTaskHelpers`；
- 不受 XML 转义限制（不必担心 `&&`、`<`，也不会被 `]]>` 意外截断）。

两点注意：

- `build/` 在仓库根，**不在任何项目的 `**/*.cs` 通配范围内**，不会被编进程序集（`dotnet msbuild -getItem:Compile` 可验证）。因为这些文件被多个 `UsingTask` 引用，所以没有 namespace —— `RoslynCodeTaskFactory` 按 `TaskName` 全名匹配类型。
- `RoslynCodeTaskFactory` 的编译参考集较旧：没有 `ProcessStartInfo.ArgumentList`（只能手工拼 `Arguments` 并自行加引号，见 `BuildTaskHelpers.Quote`），也缺部分 .NET Core 后才有的 API。

#### 构建工具清单（版本与摘要单一真相源）

仓库根 `tools/manifest.json`（`schemaVersion: 1`，被 `ToolsManifestTests` 守卫）固定三件外部工具的版本与 SHA-256：

| 工具 | 清单字段 | 摘要环境变量（仅显式覆盖） | 当前固定 |
|------|----------|--------------------------|----------|
| 7-Zip `7zr.exe` | `sevenZip.sha256_7zr` | `APTT_TOOL_SHA256_7ZR` | `26.05` |
| 7-Zip 安装包 | `sevenZip.sha256_installer` | `APTT_TOOL_SHA256_7Z_INSTALLER` | `26.05` |
| UPX win64 zip | `upx.sha256` | `APTT_TOOL_SHA256_UPX` | `5.2.1` |
| resvg win-x64 zip | `resvg.sha256` | `APTT_TOOL_SHA256_RESVG` | `0.49.0` |

- **本地默认构建与 CI/Release 共用一份清单**：`EnsureResvgToolTask` / `EnsureUpxToolTask` / `EnsureSevenZipDllTask` 未显式传 `-p:*Version` 时从 `tools/manifest.json` 读取固定版本（不再默认跟 `releases/latest`），下载后由 `BuildTaskHelpers.EnforceDigest` 强制比对清单摘要（也可用 `APTT_TOOL_SHA256_*` 显式覆盖，值可写 `sha256:<hex>` 或纯十六进制）。摘要来源会打在构建日志里（`来源：工具清单 …`）。
- 版本缺失/不匹配时：resvg 与启用了 `RequireEmbeddedSevenZip` 的 7-Zip 直接失败；UPX（非强制）与本地 7-Zip 降级为警告/跳过。缺少摘要且 `APTT_REQUIRE_TOOL_DIGESTS=1` 时失败——CI 的 composite action 默认开启该开关；本地不设则只记高重要度日志。
- **升级工具只改 `tools/manifest.json`**：版本与摘要同处修改，同时 `actions/cache` 的 key 使用 `hashFiles('tools/manifest.json')` 自动失效，工作流不再写死任何版本/摘要。仍可临时用 `-p:SevenZipVersion=...` / `-p:UpxVersion=...` / `-p:ResvgVersion=...` 覆盖（传 `latest` 才跟随上游）；显式换版本时请同步用环境变量覆盖摘要。
- 为什么用清单而不是源码常量或 workflow `env`：`BuildTasks.cs` 是 `RoslynCodeTaskFactory` 内联任务（旧参考集无 `System.Text.Json`），所以清单用固定结构 JSON 由 `BuildTaskHelpers` 正则读取；集中在 JSON 后本地与两条流水线共享同一真相源，新增工具也只改清单。

### Native AOT

AOT 产物没有 apphost / bundle 概念，COM 与资源两条链路都需要专门处理（7z.dll 见下文专章）：

- **COM**：运行时 CCW（`[ComVisible]` + `ClassInterface`）依赖内置封送，AOT 下直接报 `COM Interop requires ComWrapper instance registered for marshalling`。接口改 `[GeneratedComInterface]`、回调类改 `[GeneratedComClass]`，用 `ComInterfaceMarshaller<T>.ConvertToManaged` 取代 `Marshal.GetObjectForIUnknown`。事件不会因为 AOT 而少——反而更严：指针参数必须是 `byte*` / `ulong*` 形式。
- **资源**：AOT 无法把卫星程序集打进 exe（产物会变成「exe + 语言目录」，与单 exe 自更新替换冲突）。因此各语言 resx 去掉文件名里的 `.Culture` 段、用 `LogicalName` 直接编进主程序集，由 `EmbeddedResourceManager` 按 culture 链查找。默认的 `ResourceManager` 只在卫星程序集里找 culture 资源，这里会静默回退英文。
- **JSON 源生成**：凡走 `JsonSerializer` 的类型必须登记进对应的源生成上下文（`WorkerJsonContext` 用于多进程协议与失败清单，`LedgerJsonContext` 用于 `-Json` 账本，`ConfigJsonContext` 用于 `-Config`，`DictHistoryJsonContext` 用于命中率历史），否则 AOT 下运行期炸。新增类型只加 `[JsonSerializable]`、不加到错误的上下文里同样会炸；`JsonSourceGenerationOptions` 的 `PropertyNamingPolicy` 决定字段名，改它等于改对外契约。阶段明细进账本时由 `LedgerStage` 承载，不进 `WorkerJsonContext`。
- **符号**：`DebugType` / `DebugSymbols` 管不到 ILCompiler 的原生符号，由 `CopyOutputSymbolsToPublishDirectory` 控制（默认 true，会多出一个 35 MB 的 .pdb）。
- **UPX**：在 csproj 的 `UpxCompressNativeBinary` target 里做，挂在 `AfterTargets="CopyNativeBinary"`。不能挂在 `Publish` 上——`CopyNativeBinary` 本身也是 `AfterTargets="Publish"`，两个 target 相对顺序不确定，UPX 跑在前时压缩的是中间产物，随后被「删除 + 复制」覆盖回未压缩文件（日志会显示 "Packed 1 file" 但输出目录仍是 9.4 MB，就这么来的）。`UpxPath` 为空则整个 target 跳过。

注意：UPX 压缩过的 exe 是杀软误报的经典模式，而本工具本身是密码破解器，发布前必须在开启实时防护的机器上实测确认。

### 程序图标

唯一真相源是 `build/AppIcon.svg`，仓库里不存 `.ico`。构建期 `GenerateAppIcon` target（`BeforeTargets="CoreCompile"`）分两步：resvg 按 8 档尺寸分别 `--width/--height` 渲染 PNG，再由 `PackAppIconTask` 把这些 PNG 原样装进 ICO 容器，路径通过 `ApplicationIcon` 交给 Csc 的 `/win32icon`；AOT 用 `--win32resourcemodule` 把托管 PE 的 Win32 资源整段搬进原生产物，图标自动跟过去。

几个不那么直观的决定：

- **不用自写渲染器**：内联任务不参与 NuGet 还原，引不进任何图形库，`System.Drawing` 也只在 WindowsDesktop 共享框架里；自己画则要放弃贝塞尔、transform、渐变、mask 等全部标准 SVG 特性。resvg 是单个静态链接的可执行文件，且是完整 SVG 渲染器，代价只是首次构建下载一次（之后命中 `tools/resvg/` 缓存）。
- **resvg 缺失直接失败，不降级**（与 UPX / 7z.dll 不同）：图标是产物的一部分，少一个图标或不报错地画错，都比构建失败难发现。
- **每一帧都原样嵌 PNG，不做 DIB 转换**：ICO 自 Vista 起允许任意尺寸用 PNG 帧。早期实现把 <256 的帧转 32 位 DIB，理由是「System.Drawing 读不了 ≥64px 的 PNG 帧」；实测该顾虑不成立（全 PNG 与 DIB 版在 System.Drawing 下读取结果相同、Shell 位图摘要逐像素一致，两者请求 256 都退回 64），而 DIB 转换要多写 PNG 解码与反滤波约 300 行、ICO 体积也大 3 倍（51.6 KB vs 17.7 KB）。本项目最低要求 Windows 10，故全部直嵌。
- **仍校验帧尺寸**：只读 PNG 签名与 IHDR 的宽高。resvg 若没按 `--width/--height` 出图，ICO 目录项记的尺寸会与真实像素不符，得到一个「能打开但显示错乱」的图标——这类问题极难发现。
- **`ApplicationIcon` 必须在 target 里赋值**：项目求值阶段 `$(IntermediateOutputPath)` 还不带 `$(TargetFramework)`，提前取会指到 `obj\Debug\` 而不是 `obj\Debug\net10.0\`，Csc 找不到文件就报 CS7064。
- **不挂 `Inputs`/`Outputs`**：那样 target 在增量构建时会被整体跳过，里面给 `ApplicationIcon` 赋值的 `PropertyGroup` 也跟着不执行，Csc 就收不到 `/win32icon`。增量判定改在 `PackAppIconTask` 内部按内容比对（内容没变就不写文件，避免无谓触发重新编译）。

## 内嵌 7z.dll

### 为什么内嵌

原先 `7z.dll` 是硬性外部依赖：没装 7-Zip 的用户双击即报错退出。「下载单个 exe 即可用」因此不成立。内嵌后零依赖，多进程工作进程也能拿到同一份 dll。

### 构建期：自动获取官方件

7-Zip 官方**不提供**独立的 `7z.dll` 下载，只有安装包。因此走「官方件自举」：

1. 下载 `7zr.exe`（602 KB，官方独立解包器）
2. 下载 `7z<版本>-x64.exe`（官方安装包，本质是 7z SFX）
3. 用 `7zr` 解包，取出 `7z.dll` + `License.txt`

三个文件全部来自 `github.com/ip7z/7zip`。**该仓库是 7-Zip 官方发布点**（不是第三方镜像），
证据：7-zip.org 下载页的每一个下载链接都指向 `github.com/ip7z/7zip/releases/download/...`
（含首页主下载按钮）；该仓库所有提交作者均为 `Igor Pavlov`；官网版权声明同为 Igor Pavlov。

落地在 `tools\7zip\`（`.gitignore` 排除），csproj 的 `EnsureSevenZipDllAsset` target 在
`PrepareForBuild` 前把 `7z.dll` / `License.txt` 以 `LogicalName` 加入 `EmbeddedResource`。
**必须用 target 动态添加**：项目求值阶段文件可能还不存在（首次构建要现下载），
字面 `Include` 一个不存在的文件会直接让构建报错。

版本默认取 `tools/manifest.json`（当前固定 `26.05`，下载后按清单 SHA-256 校验）。
只有显式传 `-p:SevenZipVersion=latest` 才走 `releases/latest` 的 **302 重定向**读 tag（不查 GitHub API，避免未认证 60 次/小时配额被耗尽）。下载失败只警告不失败：没有内嵌时程序退回「需自行安装 7-Zip」的原行为（CI 传 `RequireEmbeddedSevenZip=true` 时失败）。

| 参数 | 作用 |
|------|------|
| `-p:SevenZipVersion=26.05` | 显式覆盖清单版本（产物可重现）；传 `latest` 跟随上游 |
| `-p:SevenZipForceUpdate=true` | 忽略缓存，重新获取清单固定版本 |
| `-p:EnableEmbeddedSevenZip=false` | 不内嵌 |
| `-p:SevenZipAutoDownload=false` | 禁止下载（本地已有 `tools\7zip\7z.dll` 时仍会内嵌） |

### 运行期：解压到用户缓存再加载

`EmbeddedSevenZip.TryExtractDll()` 把资源写到
`%LOCALAPPDATA%\ArchivePasswordTestTool\native\7z.dll`，再交给 `SevenZipLibrary`
按普通文件加载。

**为什么不直接在内存里映射 PE**：`7z.dll` 有大量内部导入与 TLS，内存加载需要自实现
PE 映射和导入修复，风险远高于收益。落地成文件还带来两个好处：用户可以用自己的
`7z.dll` 覆盖（满足 LGPL 的可替换要求），也能继续用 `-lib` 显式指定。

**并发安全**：多进程测密一次拉起 N 个工作进程，它们几乎同时走到这里。做法是
「写唯一临时名 → 原子改名」，并接受「别人已经写好」的结果（目标文件尺寸一致即视为成功）。

**开销**（AOT+UPX 产物实测）：冷启动 149 ms（含解压 1.9 MB），热启动 117 ms——
与内嵌前 121 ms 基本持平，热路径零开销。

### 解析优先级

| 顺序 | 来源 | 说明 |
|------|------|------|
| ① | 系统已安装的 7-Zip | 不写盘；用户自己更新过就跟着用新版 |
| ② | `-lib` 指定 / 程序目录 `7z.dll` | 便携场景；`-lib` 指向的文件不存在时**直接报错**，不静默改用内嵌版——否则会掩盖用户的配置错误 |
| ③ | 内嵌版 | 「没装 7-Zip」的兜底 |
| ④ | 都没有 | 报错 + 官方下载引导 + 等待确认退出 |

诊断开关 `APTT_FORCE_EMBEDDED_7Z=1` 跳过 ①，强制走内嵌版：既可验证内置 dll 本身可用，
也供「系统那份 7-Zip 版本过旧/损坏」的用户临时绕开。

### 许可证（必须遵守）

`7z.dll` 采用 **GNU LGPL 2.1+**（含 unRAR 限制）+ 部分 BSD，**不是公有领域**。
官方 `license.txt` 明确要求「以二进制形式再分发时必须附带相关许可证信息」，因此：

- `License.txt` 与 dll 一起内嵌，运行期写到解压目录旁
- 构建期若解包结果里**没有** `License.txt`，直接放弃内嵌（宁可不内嵌也不能不合规）
- 落地成独立文件而非内存映射，客观上也满足了 LGPL 对「可替换库」的要求

### 体积代价（实测）

| 形态 | 内嵌前 | 内嵌后 | 增量 |
|------|--------|--------|------|
| 单文件 + 裁剪 + bundle | 12.46 MB | 13.31 MB | +0.81 MB |
| Native AOT（未压缩） | 9.38 MB | 11.30 MB | +1.92 MB（正好等于 dll 大小） |
| AOT + UPX | 3.59 MB | 4.17 MB | +0.55 MB |

### 已知不足

7-Zip 官方**不提供**发布包的 GPG 签名或独立哈希列表（release 正文只有更新日志），
因此构建期下载只依赖 HTTPS 传输安全，没有密码学级来源校验。要更稳就在 CI 里
固定版本并缓存审核过的 `tools\7zip\`。

> 取证坑：想用 SourceForge 交叉对比哈希是**无效**的——`sourceforge.net/.../download`、
> `downloads.sourceforge.net/...`、`master.dl.sourceforge.net/...` 三条路径都返回
> 120 KB 左右的 HTML 拦截页。只看哈希会误判成「文件被篡改」，必须先检查首两字节是否 `MZ`。

### 旧版 Windows 兼容（CET）

.NET 9 起 SDK 默认给 apphost / singlefilehost 打 `/CETCOMPAT`。旧版 Win10（累积更新未打全）、
旧 Win11 等在启用影子栈后缺少特殊用户态 APC，.NET 10 会在**托管 Main 之前** fail-fast
（`Your Windows doesn't fully support CET`，0x80131506）——`try/catch` 捕不到，用户只看到闪退。

项目用 `<CetCompat>false</CetCompat>` 退出该标记，使进程不启用影子栈，代价是失去 CET 加固。
CET 位**不在** `OptionalHeader.DllCharacteristics`，而在调试目录
`IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS(20)` 指向的 ushort 低位 `0x1`。

## 持续集成与发布

两个工作流都在 `windows-latest` 上运行（项目 Windows-only：COM 互操作 + Win32 API），
共用 `.github/actions/build-verify`：Restore（`--locked-mode`）→ Build → Test（主测试 + `ProofServer.Tests`）→ CLI 行为基线校验 → Publish 单文件 → Publish AOT → 冒烟测试（两种形态共用一份断言）。

**构建可复现性（2.12.3）**：仓库根 `global.json` 固定 SDK `10.0.405`（`rollForward: latestFeature`，禁止预览版），两个 workflow 的 `actions/setup-dotnet@v6` 改为 `global-json-file: global.json` 并缓存 `**/packages.lock.json`；四个项目（主程序/主测试/ProofServer/ProofServer.Tests）均设 `RestorePackagesWithLockFile=true` 并提交 `packages.lock.json`，主程序另声明 `RuntimeIdentifiers=win-x64` 使锁文件包含 RID 依赖图（publish 的隐式 restore 与无 RID restore 都能通过 locked-mode）；CI/Release 的 Restore 步骤使用 `dotnet restore ArchivePasswordTestTool.sln --locked-mode`，锁文件与项目不一致时直接失败。**publish 例外**：单文件/AOT 发布会由 SDK 追加 `ILLink.Tasks`/`ILCompiler` 等随 SDK 漂移的框架包引用，两个 pubxml 用 `NuGetLockFilePath` 把发布还原的锁文件定向到 `obj\publish-singlefile.lock.json` / `obj\publish-aot.lock.json`，仓库根 `packages.lock.json` 只反映普通构建/测试依赖图，publish 不会污染它也不会触发 NU1004（2.12.3 本机验证：两种 profile restore 后根锁文件哈希不变，sln `--locked-mode` 仍通过）。Actions 完整 SHA 固定、Release SBOM 与 EXE 代码签名按计划排后（仍用 node24 系大版本标签，无 Node.js 20 弃用警告）。更新 `packages.lock.json` 的唯一方式：本地改完 csproj 后执行 `dotnet restore ArchivePasswordTestTool.sln --force-evaluate` 并一并提交。

| 工作流 | 触发 | 内容 |
|--------|------|------|
| `CI` | 推送 `master`、PR、手动 | 上述全部，两种形态各留一份 artifact |
| `Release` | 推送 `v*` 或 `[0-9]*` tag、手动指定 tag | 上述全部 + 把 **AOT 产物**上传到 GitHub Release |

发布新版本只需打 tag（版本号由 tag 注入，不需要改源码）：

```text
git tag -a 2.1.0-Release -m "2.1.0-Release"
git push origin 2.1.0-Release
```

- **必须用 `-a`（annotated）**：`2.0.0` 起的正式 tag 都是 annotated，带 tagger 与日期，
  可 GPG 签名。lightweight（`git tag` 不带 `-a`）只是 commit 指针——凡依赖 tag 对象的
  工具都会看不到它（`git describe` 默认忽略、`git push --follow-tags` 不会推、`git show`
  或 `git tag -n` 也没有标签消息）。发布流程本身不受影响（版本号取自 tag **名字**，
  `--verify-tag` 与 `checkout` 都正常），但会留下与历史不一致、且无法事后补救的记录——
  已发布的 tag 删掉会连带删掉 GitHub Release 并重跑整个工作流。
- tag 格式 `v2.0.0` / `2.0.0` / `2.0.0-Release` 均可；`Upgrade` 会剥掉 `v` 前缀，
  无后缀按 `Release` 处理，同版本号时按 `-Type` 后缀比较等级
- **自更新源是本仓库（fork）**：`Upgrade.RepoSlug = libai4hao/ArchivePasswordTestTool`，
  API 与发布页都由它派生。**不要改回上游 dawn-lc**——本项目是上游 fork、版本号同处一条数字线，
  指向上游时 fork 构建会在测试结束时把自己替换成上游 exe，fork 独有能力（候选生成/回退阶梯/
  自动解压）静默消失。上游仓库链接仅作为署名留在 `AppHomePage` 资源里。
- fork 的版本序列必须单调递增；合并上游新版本时，tag 取「该上游版本或更高」，
  避免两条数字线交叉后用户分不清自己装的是哪一支。
- 工作流硬校验版本号为三段 `x.y.z`，不合法直接失败
- 校验值由 GitHub Release 自身提供，不额外生成 sha256

### 为什么发布 AOT 而不是单文件

| 形态 | 体积 | 启动（热） | 是否发布 |
|------|------|-----------|---------|
| AOT + UPX | 约 4.9 MB（2.7.0 实测 4,886,528 B；2.6.12 为 4,873,216 B；早期 2.x 为 4.17 MB，随功能增长） | 108 ms | ✅ Release 资产 |
| 单文件 + 裁剪 | 约 13 MB | 335 ms | 仅在 CI 构建验证 |

- **只能挂一个 exe**：`Upgrade.MainAsset` 取「第一个 `.exe` 资产」，两个 exe 会让自更新在
  两种形态间不确定地切换（用户装的是 13 MB 版，更新后变成 4 MB 版，或反之）
- 单文件形态仍在 CI 里构建，因为 `PublishTrimmed` + 内置 COM 的坑只在裁剪路径暴露，
  砍掉这一步等于放弃对该形态的回归保护（用户仍可自行用 pubxml 构建）
- AOT 没有 bundle 自解压步骤，旧版 Windows 上受 CET / 安全软件干扰的概率更低

### CI 的三条硬门禁

这三条都是「漏了以后本地/CI 全绿但产物是坏的」的典型，因此必须显式断言：

1. **`-p:RequireEmbeddedSevenZip=true`**：内嵌 7z.dll 拿不到时**构建失败**而不是警告。
   本地默认仍是警告（缺网也能开发），但 CI 上必须严格——否则下载失败只会产生一条 warning，
   而 smoke test 因为 runner 装了 7-Zip 会走「已安装」分支照样通过，
   于是不自包含的产物静默上传，恰好是本功能要消除的那个问题。
2. **强制内嵌的 smoke test**：`APTT_FORCE_EMBEDDED_7Z=1` + 先清
   `%LOCALAPPDATA%\ArchivePasswordTestTool\native`。不清缓存就命中上次解压的文件，
   证明不了「资源真的在产物里」。
3. **UPX 必须真的压缩过**：直接问 `upx -l <exe>` 退出码，而不是比对体积阈值
   （阈值会随 .NET 版本漂移）。压缩器没跑时产物仍能运行，只有体积变成 11 MB——
   光看「能跑通」测不出来。

### 冒烟测试矩阵（一份断言，两种形态）

`Smoke test published binaries` 一步跑完 **{单文件, AOT} × {默认路径, 强制内嵌}** 四次真实解密：

| | 默认路径 | 强制内嵌 |
|---|---|---|
| 单文件 | ✅ | ✅ |
| AOT | ✅ | ✅ |

- **两种形态共用同一份断言**（退出码 / 密码 / 版本号 / 内嵌 dll 落地）。原先各写一份，
  结果是版本号断言只加在了单文件那份里，AOT 那份漏了——典型“改一处漏一处”。
  合并后新增一形态只需在 `$products` 里加一行。
- **每形态跑两条 dll 解析路径**是有意的不对称消除：只测内嵌版看不出“用户装了 7-Zip”
  这个最常见场景是否正常；只测默认路径则永远测不到内嵌资源（runner 自带 7-Zip，
  优先级在已安装版上）。
- 形态专属检查单独做：两种形态都必须是单文件（语言资源已内嵌），且 **AOT** 还必须被 UPX 压缩过
  （单文件形态不能用 UPX，见上文“单文件形态不用 UPX”）。

构建期依赖版本与 SHA-256 摘要统一固定在仓库根 `tools/manifest.json`（M11 起本地构建与 `ci.yml` / `release.yml` 共用同一份清单，不再在 workflow `env` 里重复写版本/摘要）：同一 commit 两次构建拿到同一份 7z.dll / UPX / resvg，否则产物不可重现。改清单即触发 `actions/cache` 的 `hashFiles('tools/manifest.json')` key 变化，下次重新下载。

## 编码约定

- 源码统一 **UTF-8 无 BOM**（根目录 `.editorconfig` 声明 `charset = utf-8`），行尾 CRLF
- 命名：类型/方法/属性 PascalCase，私有字段两种风格并存（`Interop/` 用 `_camelCase`，
  `Services/` 新代码用 camelCase），`static readonly` 用 PascalCase；**修改时跟随所在文件，不要全仓重排**
- 修改 UTF-8 文件时避免使用 PowerShell 5.1 的 `Get-Content/Set-Content` 往返
  （按 ANSI/GBK 解码会破坏中文），需要脚本处理时用 .NET 的
  `[System.IO.File]::ReadAllText($path, [Text.Encoding]::UTF8)` 或 Python `newline=''`

