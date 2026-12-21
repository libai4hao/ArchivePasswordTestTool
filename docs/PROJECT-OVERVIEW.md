# 项目总览：设计 · 代码地图 · 进度

> 统计基准：2026-12-21，代码快照 `master`（M0–M15 内部重构 + 2.12.3 正确性与安全硬化完成并发布 `2.12.3-Release`；M13 业务基线 `f71bbd8`），工作树干净。
> 更细的维护者说明见 [DEVELOPMENT.md](DEVELOPMENT.md)、[HASHCAT-BACKEND.md](HASHCAT-BACKEND.md)、[ARCHITECTURE.md](ARCHITECTURE.md)、[UPSTREAM-PORT.md](UPSTREAM-PORT.md)；使用方式见 [USER_GUIDE.md](USER_GUIDE.md)。

## 1. 项目设计

### 1.1 定位

Windows 控制台压缩包密码测试工具（net10.0，Native AOT + UPX 单文件发布，约 4.2 MB）：对 7z / ZIP / RAR 做**字典与候选生成式测密**，强调「先证伪、再回退、结果可审计」——快筛拒绝明显错误的候选，7z.dll 是密码命中的唯一权威，未命中时按阶梯回退到更强候选，并把过程写入结构化账本/日志。

### 1.2 核心架构

单一可执行项目 + 一个 xUnit 测试项目，无 DI 容器/中间件/数据库。同一程序集内按目录/命名空间与架构守卫维持边界（规则见 [ARCHITECTURE.md](ARCHITECTURE.md)，由 `ArchitectureTests` 强制执行）：`Core` 只放纯策略与契约，`Runner`/`BatchRunner` 只做编排与状态持有，基础设施模块（`Hashcat`/`Interop`/`Formats`/`FastFilter`/`Proof`/`Candidates`）不反向依赖 `Runner`，`Cli` 不引用归档/执行业务类型或 `OnlineService`；环境变量读取集中在 `Configuration/AppEnvironment`，固定端点（默认在线服务地址）在 `Configuration/ServiceEndpoints`，并发/GPU 资源上限口径在 `Configuration/ResourceLimits`；多进程 worker 进程树由 Windows Job Object 兜底清理，账本/RunLog 以可选 `runId` 与 worker 异常计数做轻量可观测。

```text
Program.Main
  └─ Cli/Instance（启动路由：工作进程 / GUI 委派 / 自更新替换）
       └─ Services/BatchRunner.Run（批量编排、参数解析、账本/续跑/下一轮）
            └─ Services/Runner.Run（单包流程：打开探测 → 在线 stage-0 → Ladder → StagePipeline → 解压 → TestOutcome）
                 ├─ Core/StagePipeline + Services/CandidateExecutionService  阶段状态机与单阶段候选执行编排
                 ├─ Core/ExecutionRouter + Services/Execution/*              执行路由纯策略、快筛/GPU/CPU 后端、7z 确认、进度口
                 ├─ Cli/Options + Services/Ladder + Planner                  参数、阶段表、执行规划
                 ├─ Interop/ArchiveContext + SafeExtraction                  7z.dll COM 打开归档、权威确认、安全解压
                 ├─ Formats/* + FastFilter/* + Hashcat/*                     格式解析、快筛探针、可选 GPU 后端
                 ├─ Candidates/*                                             字典、掩码、规则、日期、增量、内置库等候选源
                 ├─ Services/MultiProcess*                                   多进程 CPU 测密（主进程/Worker/协议）
                 ├─ Services/{Ledger,RunLog,Resume,Scanner,ExpectAnswers}    结果、日志、断点、扫描
                 └─ Ui/*                                                     Spectre.Console 输出与交互
```

### 1.3 关键设计原则 / 不变量

| 主题 | 约定 |
|---|---|
| 权威确认 | 任何候选（快筛命中、hashcat 破解、-Expect）都必须经 7z.dll `ArchiveContext.TestPassword` 实际验证 |
| 回退阶梯 | `Ladder` 构建阶段序列；预算按阶段/全局取小；剩余 < 30s 不启 GPU；`-NoFallback` 可关闭回退；续跑过滤、预算扣减与阶段状态迁移统一走 `Core/StagePipeline` |
| 引擎顺序 | 默认快筛优先；单个原样字典达阈值时 GPU，失败回退 CPU；`-UseHashcat` 字典型阶段跳过快筛直接 GPU（多字典合并不走 GPU）；掩码阶段整条交 `hashcat -a 3` |
| hashcat | 仅支持 ≥ 8.1.0；8 模式导出（11600/12500/23700/23800/13000/13600/17200/17210）；退出码 4/255/其他 = Failed 回退 CPU；仅调用方取消的 Aborted = Timeout 不回退 |
| 完整性 | 截断检测按签名偏移计算（支持前置杂数据/SFX）；只读判读对瞬时 IO 做 `TransientRetry`，格式探测失败必须抛给外层重试而不是吞成「不适用」 |
| 解压安全 | 先落到同级唯一 staging 目录（新建不覆盖、逐层重解析点检查、句柄级复核、链接成员拒绝、资源上限），成功后受控合并；失败清理 staging；重解析点属性查询三态 fail-closed（除文件/路径不存在外的任何错误一律按不安全阻断，`Unknown` 在建树/新文件/合并落点均抛 `ExtractionBlockedException`） |
| 结果与运维 | `-Json` 账本（schemaVersion=2，可选 `runId` 与阶段 worker 异常计数；≤200 目标逐目标重写，>200 目标每 25 目标/5 秒节流并在结束 `Flush()`；快筛不确定未找到记 `inconclusive: true` / `counts.inconclusive` / 阶段 `exhaustedBySignature`）、`-Log` TSV（可选头部 `runId=`/行尾异常键值列）、`-Check` 自检、`-StrictExitCodes`、`-Scan` 只读扫描、`-Resume` 阶段级续跑（Manifest v2 三层内容级指纹）、多进程 worker 进程树 Job Object 清理 |
| 在线共享 | PoW（Argon2d + Blake2b，约 33s / 4GiB）抬高提交成本；显式 opt-in：`-OnlineLookup` 查询、`-ShareFoundPassword` 回传，默认关闭且未授权零外发，`-NoQuery`/`-NoReport` 仍可显式关闭；不跟随重定向、响应上限 64 KiB；`-RedactPasswords` 统一落盘脱敏；`Proof/*` 协议保持不变。参考实现 `tools/ProofServer` 仅本机回环地址（禁止公网部署）：候选 + ok/wrong 票数模型（不覆盖其他候选、每 id 上限 8）、请求体流式上限 8 MiB、空闲/总时长超时 5s/15s、并发 32、按 IP 限流 30/分钟、字段解码前限长；由 `tools/ProofServer.Tests`（CI）守护 |
| 架构边界 | `Core` 不依赖 UI/进程/网络/文件系统；基础设施不反向依赖 `Runner`/`BatchRunner`；`Cli` 不引用归档/执行业务类型与 `OnlineService`；失败分类在 `Core/FailureClassifier`；执行路由纯策略在 `Core/ExecutionRouter`；四种格式能力（快筛/导出模式/截断/范围/proof/多进程/GPU 阈值/默认 effort）单一真相源在 `Core/FormatCapabilities`；环境变量（`APTT_*`/`CI`）唯一读取入口在 `Configuration/AppEnvironment`，默认在线服务地址在 `Configuration/ServiceEndpoints`，并发/GPU 预算口径（`APTT_PARALLELISM`/`APTT_WORKERS`/`APTT_GPU_MIN`/30 秒预算）统一在 `Configuration/ResourceLimits`；worker 进程树由 `Interop/WorkerJobObject` 的 `KILL_ON_JOB_CLOSE` Job Object 清理；账本/RunLog 的可选 `runId` 与 worker 异常计数保持旧 JSON/TSV 兼容；构建工具版本与 SHA-256 摘要单一真相源在 `tools/manifest.json`（本地构建/CI/Release 共用）；由 `ArchitectureTests`、`FormatCapabilitiesTests`、`ConfigurationTests`、`ResourceLimitsTests`、`WorkerJobObjectTests` 与 `ToolsManifestTests` 守护 |
| 版本与上游 | 版本唯一真相源是 annotated git tag（`x.y.z-Release`）；fork 不 merge 上游，按层移植并记录在 `UPSTREAM-PORT.md` |
| 测试 | xUnit；主测试项目 126 个 `.cs`（105 个 `*Tests.cs` + 基础设施，展开为 1241 个用例：1220 通过 / 21 跳过）；`tools/ProofServer.Tests` 4 个 `.cs` 展开 27 个用例全通过（独立项目，入 sln 与 CI）；共享夹具用 `TestDataCollection`；重型基准/真机 hashcat 用环境变量门控。截至 2.12.3 本机 Release 实测：主测试 1241 总数 / 1220 通过 / 21 跳过 / 0 失败，ProofServer 27/27 |
| 多语言 | 改资源必须同步 en / zh-CN / ja / fr / ru 5 套 + 手写 `Resources.Designer.cs`；中文区域统一回退 zh-CN |

### 1.4 运行依赖

- `7z.dll`：优先用户已安装 7-Zip（注册表/默认路径），其次 `-lib`，最后内嵌提取。
- hashcat（可选）：缓存 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\` 或程序目录/一级子目录；`APTT_HASHCAT_CACHE` 可覆盖；交互同意或 `-UseHashcat` 才允许从 GitHub 下载。
- 在线服务：默认地址为占位/可配，网络失败只提示不阻断。

## 2. 代码地图

目录统计（第一方 `.cs`，不含 `bin/obj`，含 `Resources.Designer.cs`）：`Services 52`（含 `Services/Execution/` 7 个文件）、`Hashcat 19`、`Candidates 17`、`Interop 15`、`Formats 13`、`Proof 9`、`Cli 7`、`FastFilter 7`、`Core 5`、`Ui 4`、`Properties 3`、`Configuration 3`、`Acceleration 2`、根 `Program.cs 1`（合计 157）；主测试项目 126 个 `.cs`；`tools/ProofServer` 4 个 `.cs`、`tools/ProofServer.Tests` 4 个 `.cs`（独立测试工程，合计 27 用例）。

| 目录 | 主要文件 / 职责 |
|---|---|
| `Program.cs` | 入口：启动模式路由、版本号读取 |
| `Core/` | 纯策略与契约：`StagePipeline`（续跑过滤/预算/阶段状态迁移）、`ExecutionRouter`（GPU 资格/快筛跳过/CPU 回退/下载提议/状态归一路由）、`FormatCapabilities`（四格式只读能力表：快筛/hashcat 导出模式/截断/范围/proof/多进程/GPU 阈值/默认 effort）、`TestFailure`（`FailureKind`）、`FailureClassifier` |
| `Configuration/` | 外部配置唯一入口：`AppEnvironment`（`APTT_*` 与 `CI` 环境变量名、动态读取与 `PositiveInt`/`NonNegativeInt`/`IsSetToOne` 类型化）、`ServiceEndpoints`（在线服务默认地址 `DefaultOnlineServiceUrl` 与 `IsOnlineServiceConfigured`）、`ResourceLimits`（M12：线程/快筛/worker 并发上限、`APTT_GPU_MIN` 覆盖与 30 秒 GPU 预算判定的统一策略） |
| `Cli/` | `Options`（组装不可变运行配置）、`OptionParsers`（参数/路径/7z.dll 读取）、`OptionPolicies`（GPU/在线/解压/退出码优先级真值表）、`Arguments`、`Instance`（进程分流）、`ExitCodes`、`ConfigFile`（`-Config`） |
| `Services/` | `Runner`（单包编排与状态持有）、`CandidateExecutionService`（单阶段候选执行编排，226 行）、`Services/Execution/`（`FastFilterStageRunner`、`GpuStageRunner`、`CpuStageRunner`、`CandidateVerifier`、`GpuExportResolver`、`GpuDownloadConsentFlow`、`IStageProgress`/`SpectreStageProgress`）、`ProgressFactory`（进度条外观）、`BatchRunner`、`Ladder`、`Planner`（阈值/规划/上下文池）、`Resume`（Manifest v2 指纹、账本读取与合并）、`Ledger`、`RunLog`、`Scanner`、`SelfCheck`、`ArchiveChecks`、`ArchiveTruncation`/`ZipTruncation`/`RarTruncation`、`ArchiveExtent`、`ArchiveEnumerator`、`ArchiveSelection`、`ExpectAnswers`、`FailureLog`、`MultiProcess`/`MultiProcessWorker`/`MultiProcessProtocol`、`PasswordDictionary`、`DictionaryEncoding`、`DictionaryPlanner`、`VolumeSet`、`SevenZip`、`TransientRetry`、`CostEstimate`、`GitHubRelease`/`GitHubAuth`/`AssetDownloader`/`RedirectPolicy`、`HttpTransport`、`Upgrade`/`UpgradeTransport`/`PendingUpdate`/`UpgradeVersion`/`UpgradeModels`、`OnlineService`、`Sync`、`ResultsWriter`、`SecretRedaction` |
| `Hashcat/` | 根：`HashcatMode`、`HashcatExport`、`HashcatSession`、`HashcatRunModels`、`HashcatAdvisor`、`HashcatDeviceProbe`；`Export/`（`HashcatExporter` + 7z/RAR4/RAR5/ZIP 导出器）；`Install/`（`HashcatInstaller`、`HashcatInstallLocator`、`ArchiveExtractor`）；`Prepare/`（`HashcatPreparation`、`HashcatDictionaryFile`）；`Run/`（`HashcatRunner`、`HashcatBackend`、`HashcatStatusParser`、`HashcatDownloadConsent`） |
| `Candidates/` | 候选源契约与实现（Literal/Mask/NumericRange/Incremental/Rules/Date/Chain/Wordlist/Wordlists/BuiltinLibraries）、`MaskSpec`、游标（Materialized/Streaming）、内嵌词表资产 `Data/` |
| `FastFilter/` | `FastFilter`、`PasswordProbeFactory`、`ZipCryptoCipher`/`ZipCryptoProbe`、`SevenZipStoreProbe`、`Rar4StoreProbe` |
| `Formats/` | `SevenZipHeaderReader`（主入口/`.Streams.cs`/`.Files.cs`/`.Reader.cs`/`.Hashcat.cs` 五个 partial）、`LzmaDecoder`、`LogicalFileStream`、`ZipCentralDirectory`/`ZipEntryReader`、`Rar4HeaderReader`/`Rar5HeaderReader`、`Crc32`、`ContentSignature` |
| `Interop/` | `ArchiveContext`（7z.dll 打开/确认/元信息含 `SignatureOffset`、`FailurePathBytes`、`FailureRequiresFullDecode`）、`SafeExtraction`（安全落盘 staging）、`MemberPathGuard`、`ArchiveFormatDetector`（签名扫描 + `DetectArchiveFormatChecked`）、COM 契约、`EmbeddedSevenZip`、密钥派生、`Native/DisplayAdapters`、`CpuTopology` |
| `Proof/` | Argon2d、Blake2b、MemoryHardPow、MerkleCommitment、`PowSeed`、`ProofCanonical`、`ProofFormat`、`ProofMaterial`、`ProofMaterialReader` |
| `Acceleration/` | 仅保留 `HashExtraction/ZipAesHashReader.cs`（阶梯默认档判定）与 `HashExtraction/VolumeReader.cs`（截断检测） |
| `Ui/` | `Ui`、`Banner`、`ConsoleTitle`、`InteractivePrompts` |
| `Properties/` | 5 语言 `Resources*.resx`、`Resources.Designer.cs`、`EmbeddedResourceManager` |
| `ArchivePasswordTestTool.Tests/` | 单元/端到端/不变量/标定；`Infrastructure/TestDataFixture` 自动生成样本；`ArchitectureTests`（Core/基础设施/Cli 依赖方向 + 环境变量读取集中守卫）；`FormatCapabilitiesTests`（格式能力表守卫）；`ConfigurationTests`（配置口径契约 3 例）；`WorkerJobObjectTests`（进程树 Job Object 故障注入）；`ToolsManifestTests`（构建工具清单 schema/摘要/工作流去重守卫）；`ResourceLimitsTests`（并发/GPU 预算纯策略 20 例）；`HeaderParsingRobustnessTests`（归档头解析固定种子变异/溢出边界 5 例）；`ExecutionRouterTests`（执行路由纯策略 30 例）；`HashcatInvariantTests` 守护 F1–F8；`Resume*Tests` / `ExtractionSecurityTests` / `StagePipelineTests` / `OptionPriorityTests` / `SevenZipHeaderGoldenTests`；真机用例受 `APTT_HASHCAT` 门控 |
| `tools/manifest.json`、`build/`、`.github/workflows/` | 构建工具清单（7-Zip / UPX / resvg 固定版本与 SHA-256 摘要单一真相源）；构建期任务（`BuildTasks.cs`、`AppIconTask.cs`）、`verify-workflows.py`、`capture-m0-baseline.ps1`（CLI 行为快照校验）、`measure-perf-smoke.ps1`、`benchmark.ps1`（M5 低负载基准）、`ci.yml`、`release.yml`、`actions/build-verify` |

**核心调用链**

1. 参数：`Program` → `Options.Parse` → `Instance` → `BatchRunner.Run` → 逐包 `Runner.Run`。
2. 单包：`ArchiveChecks.EnsureComplete` / `ArchiveContext` 打开 → `Ladder.Build` 得阶段表 → `StagePipeline.FilterCompletedStages` / `StagePipeline.Run` 管续跑过滤、预算与状态迁移。
3. 每阶段：`CandidateExecutionService.ExecuteStage`：`ExecutionRouter.DecideStage` 判定 GPU 路由/是否跳过快筛 → `FastFilterStageRunner`（适用时）→ `Planner` 规划 GPU/多进程/线程 → `GpuStageRunner`（`HashcatBackend.RunDictionary/RunMask`）或 `CpuStageRunner`（`MultiProcess`/线程）→ `CandidateVerifier` 经 7z.dll 复核；进度经 `IStageProgress` 上报。
4. 结果：`TestOutcome` → `Ledger`/`RunLog`/`ResultsWriter`/`FailureLog`；`BatchRunner` 负责批量与 `-Resume` 整包跳过/阶段轨迹合并；`ArchiveContext.Extract` 经 `SafeExtraction` 安全落盘。

## 3. 进度更新

### 3.1 当前状态

| 项 | 状态 |
|---|---|
| 最新发布 | `2.12.3-Release`（2026-12-21，https://github.com/libai4hao/ArchivePasswordTestTool/releases/tag/2.12.3-Release，资产 `ArchivePasswordTestTool.exe` 5,135,360 字节，SHA-256 `0613ef6e3c1c7b8eae54b237963c6b7fcdeea71d741cd39d8a7cd0c08c198eff`） |
| 代码快照 | 发布 tag `2.12.3-Release` → commit `8bba184`（`master` 在 `ac4d6dc` 后另有发布记录提交）：在 `e348e77` 基础上完成 2.12.3（Correctness & Security Hardening，详见 3.2/3.4）、回填 CI 结果与真机 hashcat/账本节流后基准复测 |
| 上游关系 | 上游 `dawn-lc/ArchivePasswordTestTool` 2.11.0（`1c1be13`）参考已导出；不 merge 上游，按层移植并核销，详见 `UPSTREAM-PORT.md` |
| hashcat | 本机已安装 8.1.0 到 `<工具目录>\hashcat-8.1.0`，缓存目录用 junction 指向该处；`-Check` 识别为 cache 8.1.0 |

### 3.2 近期版本里程碑

| 版本 | 日期 | 主要变化 |
|---|---|---|
| 2.12.1 | 2026-12-20 | 多字典 + `-UseHashcat` 不再绕过 GPU 限制；截断检测瞬时占用异常外抛重试；文档口径统一 |
| 2.12.0 | 2026-12-20 | 引入 hashcat 后端（8 模式导出、安装/定位/≥8.1.0 门槛、`-UseHashcat`/`-NoHashcat`、掩码 `-a 3`、下载提议、回退语义）；慢速解码预警；退役旧 GPU 实现；上游 2.11 对齐；测试依赖与 actions 升级 |
| 2.12.3（已发布 `2.12.3-Release`） | 2026-12-21 | Correctness & Security Hardening（H1–H8）：FastFilter 假阴性结果语义（`ExhaustedBySignature` / `TestOutcome.Inconclusive` / 短载荷不建探针 / 账本 `inconclusive` 等 additive 字段）、SafeExtraction 三态 fail-closed、联网行为文档与网络行为表、`global.json` + `packages.lock.json` + CI `--locked-mode`、ProofServer 本地参考实现加固（候选/票数 + 流式上限/超时/并发/限流/字段限制）与 `ProofServer.Tests` 入 CI、账本 >200 目标自动节流（25 条/5 s）、`docs/VERIFICATION.md` 与文档计数修正；主测试 1241 用例（1220 通过/21 跳过）+ ProofServer.Tests 27 通过；CI run `50832878044`/`50836302225` 与 Release run `50837973678` 均通过（无 Node 20 警告），GitHub Release 已发布（Latest），资产 Native AOT + UPX 5,135,360 字节 |
| 2.12.2 | 2026-12-21 | M0–M15 内部重构与正确性硬化（详见 3.4），含 M14 分卷缺失区间化/续跑分卷身份 fail-closed/账本 schema 校验/尝试数口径统一、M15 解析器范围不变量与越界溢出修复/交互终端哈希进度/扩展性基准、P3 在线测试稳定性和 CLI 快照版本归一化；1215 用例，Release 资产 AOT + UPX 5,130,752 字节 | M0 基线冻结（golden SHA-256 / CLI 快照 / 重型基准）→ M1 三个 P0（Resume Manifest v2、安全解压 staging、在线显式授权与落盘脱敏）→ M1.5 架构守卫与 `FailureKind` 分类 → M2 Runner 拆分（`Core/StagePipeline`、`CandidateExecutionService`）→ M3 `MultiProcess`/`HashcatRunner`/`Upgrade` 边界拆分 → M4 `Options` 拆分与优先级真值表 → M5 低负载基准 harness → M6 `SevenZipHeaderReader` golden corpus 与按职责拆分 → M7 `CandidateExecutionService` 再分解（`Core/ExecutionRouter` 纯策略、`Services/Execution/*` 后端、`CandidateVerifier`、`GpuDownloadConsentFlow`、`IStageProgress` 进度口）→ M8 格式能力表（`Core/FormatCapabilities` 单一真相源，快筛/导出/截断/范围/proof/多进程/GPU 阈值/默认 effort 分支统一查表，`FormatCapabilitiesTests` 守卫）→ M9 配置口径收敛（`Configuration/AppEnvironment` 集中 `APTT_*`/`CI` 读取、`Configuration/ServiceEndpoints` 提供默认在线地址，`Options` 不再反向引用 `OnlineService`；`ArchitectureTests` 环境变量读取守卫 + `ConfigurationTests` 3 例）→ M10 可观测性与进程树（账本顶层可选 `RunId`、阶段可选 `WorkerFailures`/`RequeuedBatches`/`RequeuedPasswords`，RunLog 头部 `runId=` 与行尾可选异常键值列，保持旧 JSON/TSV 兼容；`MultiProcess` 每个 worker 挂 `KILL_ON_JOB_CLOSE` Windows Job Object；`WorkerJobObjectTests` 与账本/日志/统计测试 7 例）→ M11 构建工具清单（新增 `tools/manifest.json` 固定 7-Zip 26.05 / UPX 5.2.1 / resvg 0.49.0 版本与 SHA-256，`BuildTasks` 默认读清单版本并强制摘要，CI/Release 删除重复版本/摘要 env 与 action inputs 必填、缓存 key 改为 `hashFiles('tools/manifest.json')`，`ToolsManifestTests` 3 例）→ M12 资源上限口径收敛（`Configuration/ResourceLimits` 统一线程/快筛/worker 并发上限、`APTT_GPU_MIN` 覆盖与 GPU 30 秒预算；删除 `Services/ParallelismLimit`；`ResourceLimitsTests` 20 例）→ M13 归档头解析异常输入鲁棒性（固定种子 SplitMix64 变异 7z golden/ZIP/RAR4/RAR5 + 显式溢出回归，`HeaderParsingRobustnessTests` 5 例；修复 7z nextHeaderOffset+Size long 溢出导致流 Position 抛异常，新增安全范围检查） |
| 2.7.0 | 2026-12-11 | `-Resume` 阶段级断点续跑 |
| 2.6.8–2.6.12 | 2026-12-10 ~ 12-11 | 多文件 store 快筛、SFX/前置杂数据截断检测、瞬时重试、`-Json`/`-StrictExitCodes`/`-Check`、输入治理与 `-Scan`、`-Mask` GPU（已被 2.12 取代） |

### 3.3 验证状态

> 各类证据的来源与口径（STATIC / AUTO / ENV / MANUAL / PENDING）以 [VERIFICATION.md](VERIFICATION.md) 为单一真相源；本节只留版本节点摘要。

- 2.12.3（2026-12-21）：本机 Release 主测试 **1241 总数 / 1220 通过 / 21 跳过 / 0 失败**（2m30s），Debug 同口径（3m17s）；`ProofServer.Tests` **27/27 通过**；CLI 行为基线 6 场景 30 文件通过。GitHub CI（`master @ 8139744`，run 50832878044；`ac4d6dc`，run 50836302225 复核通过）：成功，主测试 **1220 通过 / 21 跳过 / 0 失败**（总数 1241），`ProofServer.Tests` **27/27**，locked-mode restore 与 CLI 快照通过，单文件 13,766,762 字节 / Native AOT + UPX 5,135,360 字节（开发版 v0.0.0）均发布并通过真实解密冒烟，**无 Node.js 20 弃用警告**。Release（tag `2.12.3-Release` @ `8bba184`，run 50837973678）：成功，GitHub Release 已发布（Latest），注入版本 2.12.3，测试 1220 通过 / 21 跳过 / 0 失败（总数 1241）+ `ProofServer.Tests` 27/27，CLI 快照 30 文件通过，单文件 13,766,780 字节（v2.12.3）/ AOT+UPX 5,135,360 字节冒烟通过，无 Node.js 20 弃用警告；真机 hashcat 12/12 与账本节流后基准已复测（MANUAL/重型，见 VERIFICATION.md）。
- CI（`master @ 1a221d9`，run 50809286466）：成功，测试 **1194 通过 / 21 跳过 / 0 失败**（总数 1215）；CLI 行为快照 6 场景 30 文件校验通过（`runId` 与注入版本均归一化），单文件与 Native AOT + UPX 产物均发布并通过真实解密冒烟；无 Node.js 20 弃用警告。（2.12.2 历史记录）
- Release（tag `2.12.2-Release` @ `1a221d9`，run 50809323061）：成功，GitHub Release 已发布（Latest），资产 `ArchivePasswordTestTool.exe` 5,130,752 字节（Native AOT + UPX）；测试 1194 通过 / 21 跳过 / 0 失败（总数 1215），CLI 快照（注入版本 2.12.2）通过，两种发布形态冒烟通过；无 Node.js 20 弃用警告。
- 重构基线（M0）：本机 957/938/19 → 各里程碑完成后 1103/1084/19 → 架构守卫扩展后 1105/1086/19 → M7 执行层拆分后 1135/1116/19 → M8 格式能力表后 1140/1121/19 → M9 配置口径收敛后 1144/1125/19 → M10 可观测性与进程树后 1151/1132/19 → M11 构建工具清单后 1154/1135/19 → M12 资源上限口径收敛后 1174/1155/19 → M13 归档头解析鲁棒性后 1179/1160/19 → M14 正确性硬化后 1209/1190/19 → M15 解析器范围不变量/哈希进度/扩展性基准后 1215/1194/21；Release 构建 0 警告 0 错误；Native AOT + UPX 单文件 5,077,504 字节（M0 记录；M8 CI 产物 5,012,983 字节）并通过 `-Check` 冒烟；CLI 行为快照 6 场景 30 文件在 CI 持续校验（runId 已归一化为 `<RUNID>`）。
- 本机真机 hashcat（`APTT_HASHCAT=<hashcat>\hashcat.exe`）：**MANUAL PASS 12/12（2026-12-21 复测，hashcat v8.1.0，AMD Radeon RX 6650 XT / OpenCL 2.0 / 8 GiB）**——`HashcatCalibrationTests` 9 例 + `HashcatRunnerTests` 3 例；覆盖 7z、RAR4 头/存储、RAR5、ZipCrypto（stored/deflate/data descriptor/Zip64）、WinZip AES；`-Check` 可识别缓存 8.1.0。CI 上相关 21 个用例为 SKIP，不计入 AUTO PASS；M0 首轮 12/12 记录日期与硬件待考。
- 测试门控：重型基准 `APTT_HEAVY_TESTS=1`；真实 hashcat 用例 `APTT_HASHCAT`；真实下载安装用例 `APTT_HASHCAT_INSTALL=1`（本轮已在本机通过）。
- 详细基线与刷新命令见 [BASELINE.md](BASELINE.md)、[BENCHMARK.md](BENCHMARK.md)。

### 3.4 已完成大项

- 2.12 hashcat 后端全链路（P0 仓库治理 → P1a 导出 → P1b 网络/安装/准备/运行/Backend → P1c Runner/Options/自检接入 → P1d 慢速预估 → P2 2.11 对齐 → P3 发布）。
- 2.12.x 内部重构 M0–M15：冻结基线（测试/AOT/真机 hashcat/CLI 快照/基准）→ 三项 P0（Resume Manifest v2、安全解压 staging、在线 opt-in 与脱敏）→ 架构守卫与失败分类 → Runner/StagePipeline/CandidateExecutionService 收敛 → MultiProcess/Hashcat/Upgrade 模块边界 → Options 解析与优先级表 → 低负载基准 → SevenZipHeaderReader golden corpus 与拆分 → 执行层再分解（ExecutionRouter 纯策略 + Services/Execution 后端 + 进度口 + 下载交互外移）→ 格式能力表统一（Core/FormatCapabilities 收敛快筛/导出/截断/范围/proof/多进程/GPU 阈值/默认 effort 的格式判断）→ 配置口径收敛（Configuration/AppEnvironment 集中环境变量读取、Configuration/ServiceEndpoints 持有默认在线地址、Options 解除对 OnlineService 反向引用）→ 可观测性与进程树（任务级 RunId、阶段 worker 异常/重投计数可选落账本与 RunLog、worker 进程树 Job Object）→ 构建工具清单（tools/manifest.json 固定版本与摘要，本地/CI/Release 共用）→ 资源上限口径收敛（Configuration/ResourceLimits 统一并发/GPU 预算策略，不引入全局 IResourceGovernor）→ 归档头解析异常输入鲁棒性（固定种子 fuzz 变异与 7z 偏移溢出修复）→ 正确性硬化（分卷缺失区间化、续跑分卷枚举完整性 fail-closed 身份、账本 schema 校验、GPU/CPU/FastFilter 尝试数统一）→ 安全与性能验证（解压威胁模型边界、解析器范围不变量与 7z/RAR5/ZIP 缺陷修复、交互终端哈希进度、账本/哈希扩展性基准与决策），最终发布 `2.12.2-Release`。
- 文档体系：`ARCHITECTURE.md`、`BASELINE.md`、`BENCHMARK.md`、`HASHCAT-BACKEND.md`、`UPSTREAM-PORT.md`、README/USER_GUIDE/DEVELOPMENT/BUILD 同步。
- 缺陷修复：英文系统 cp1252 字典被误判 GBK；多字典 GPU 静默漏字典；格式探测瞬时失败被吞导致截断检测误判不适用；格式探测签名首字节落在扫描尾部时的越界异常；CI 在线传输假服务端超时抖动。

### 3.5 待办 / 未验证

- 真机 hashcat 已在本机复测 12/12（见 3.3，MANUAL）；CI 仍无 hashcat，相关用例在 CI 跳过，更换显卡 / hashcat 版本时需手动复跑。
- 规则/内置库/日期/增量候选的 GPU 攻击本版未做，仅 wordlist 与 mask 走 hashcat。
- 在线服务默认地址仍为占位；公网服务端不在本仓交付范围（`tools/ProofServer` 仅本机回环参考实现）；PoW 生产参数的真实端到端验收只在历史人工记录中完成过（MANUAL），自动测试使用缩小参数。
- 排后 backlog：Actions 固定完整 commit SHA + dependabot、Release SBOM/SHA256SUMS、EXE 代码签名（需要证书与密钥流程）。
- 节流后账本基准已复测（1,000 / 10,000 目标 = 270 ms / 8.49 s，见 `BENCHMARK.md` / `VERIFICATION.md`）。
- 若后续继续跟进上游，按 `UPSTREAM-PORT.md` 的同步流程对比 `upstream/master`（当前参考为 2.11.0）。
- 架构后续候选已按优先级收敛：可选 `IProgressReporter` 替换非 `Ui/` 文件直接 UI 调用（M9/M12 仅做配置与资源口径收敛，UI 输出口另行确认）；格式能力表已在 M8 完成，配置与环境变量口径统一已在 M9 完成，可观测性关联 ID 与多进程进程树 Job Object 已在 M10 完成，构建工具清单单一真相源已在 M11 完成，资源上限口径已在 M12 完成，归档头解析异常输入鲁棒性（固定种子 fuzz/溢出回归）已在 M13 完成；多进程随机 kill 概率循环仍作为后续独立项（避免 CI 抖动）；评估报告中的目录大搬家/多程序集/全套 Ports 接口/`IResourceGovernor` 不采纳（见 `docs/ARCHITECTURE.md` 与评审记录）。