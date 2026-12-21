# 架构依赖规则

项目保持单个可执行项目与单个测试项目，不拆分多项目、不引入 DI 容器；边界通过目录、命名空间与测试守卫。

## 允许的依赖方向

```text
CLI / Runner / BatchRunner（组合根与流程编排：StagePipeline 负责阶段状态机，ExecutionRouter 负责执行路由策略，CandidateExecutionService 负责单阶段执行编排）
        ↓
Core（纯策略与契约：阶段过滤、执行规划/路由、失败分类）
        ↓
基础设施适配：Interop / Formats / Hashcat / Candidates / Proof / Services 工具（含 Services/Execution 执行后端）
```

- `ArchivePasswordTestTool/Core`（命名空间 `ArchivePasswordTestTool.Core`）只允许放纯策略、DTO 与契约：
  - 不得引用 `Spectre.Console`（UI）、`System.Diagnostics`（进程）、`System.Net.Http`（网络）、`File`/`FileStream`/`Directory`（文件系统实现）。
  - 不得引用 `Runner`、`ArchiveContext`、`Sync`、`HashcatRunner`、`MultiProcess`、`Options` 等编排/基础设施类型。
  - 输入参数由调用方整理为显式值对象或委托，不在 Core 内读环境变量、控制台或磁盘。
- 基础设施模块（`Hashcat`、`MultiProcess`、`Upgrade`、`Online`/`Sync`、解压）依赖 Core 契约，不反向依赖 `Runner`。
- `Runner` 只做组合与状态持有，不再新增直接策略分支；阶段过滤/预算/迁移走 `Core/StagePipeline`，执行路由走 `Core/ExecutionRouter`，单阶段候选执行走 `Services/CandidateExecutionService`（复用 `Planner`），新策略优先进 Core 并附单测。
- 执行层边界（M7）：`Core/ExecutionRouter` 只做纯策略（GPU 资格/快筛跳过/CPU 回退后端/下载提议/阶段状态归一），不读环境/磁盘/控制台；`CandidateExecutionService` 只做单阶段编排与一次性状态（hashcat 导出缓存、提示），实现在 `Services/Execution/`：`FastFilterStageRunner`、`GpuStageRunner`、`CpuStageRunner`（CPU 后端）、`CandidateVerifier`（7z.dll 权威确认，替代原 `CreateConfirm`/`ConfirmCandidate`）、`GpuExportResolver`、`GpuDownloadConsentFlow`（下载授权交互）；后端经 `IStageProgress` 上报进度，不直接操作 Spectre.Console/`ConsoleTitle`。GPU 回退后端选择与下载提议条件由 `ExecutionRouter` 判定，`ExecutionRouterTests` 穷举组合。
- 格式能力边界（M8）：`Core/FormatCapabilities` 是四种受支持格式（7z/ZIP/RAR4/RAR5）的只读能力表（快筛类型、hashcat 导出模式、截断/范围/proof 材料、多进程资格、GPU 阈值档、默认 effort 规则），按 `CLSID_CFormat*` 查表，不读磁盘/环境，也不做 CPU/GPU 选择；未知格式默认全部不支持。快筛探针与 `PasswordProbeFactory`、`HashcatExporter`、`ProofMaterialReader`、`ArchiveExtent`、`ArchiveTruncation`/`ZipTruncation`/`RarTruncation`、`Planner`、`Ladder`、`CandidateExecutionService` 的格式能力判断改为查能力表；`Interop/ArchiveFormatDetector` 与 `Interop/SevenZipGuids` 只保留签名探测与 CLSID 定义。执行路由仍由 `ExecutionRouter` 判定；由 `FormatCapabilitiesTests` 守护（含导出模式与 `HashcatModeCatalog.Exportable` 一致、未知格式全不支持）。新格式接入步骤见 `docs/DEVELOPMENT.md`「新格式接入清单（M8）」。
- 配置与端点边界（M9）：`Configuration/AppEnvironment` 是环境变量（`APTT_*` 与 `CI`）的唯一读取入口，保留变量名与每次实时读取语义，并提供 `PositiveInt` / `NonNegativeInt` / `IsSetToOne` 基础类型化；`Cli/OptionParsers`、`Cli/Options`、`FastFilter`、`HashcatInstaller`、`HashcatStatusParser`、`ComCallbacks`、`Planner`、`MultiProcess`、`ResourceLimits`、`Upgrade`、`GitHubAuth`、`GpuDownloadConsentFlow` 均经它读取，优先级判断仍留在 `OptionPolicies` 等纯函数中。`Configuration/ServiceEndpoints` 持有在线服务默认地址 `DefaultOnlineServiceUrl` 与 `IsOnlineServiceConfigured`；`Options` / `Sync` 不再反向引用 `OnlineService`（多语言提示与文档同步指向新常量）。由 `ArchitectureTests.OnlyConfigurationModuleReadsEnvironmentVariables` 与 `ConfigurationTests` 守护。
- 可观测性与进程树边界（M10）：任务级 `RunId` 由 `BatchRunner` 每次会话生成一次，写入账本顶层与 RunLog 头部（可选字段，旧账本缺失为 null）；阶段异常计数（`WorkerFailures`/`RequeuedBatches`/`RequeuedPasswords`）仅在非零时写入账本阶段和 RunLog 行尾可选键值列，旧 JSON/TSV 前 8 列不变。`MultiProcess` 每个 worker 挂 `KILL_ON_JOB_CLOSE` 的 Windows Job Object（`Interop/WorkerJobObject` + `WindowsNativeMethods`），主进程正常收尾或崩溃时内核回收句柄并终止 worker 进程树；创建/分配失败静默退化到既有 `Kill` 路径。由 `WorkerJobObjectTests`、账本/日志兼容测试与 `MultiProcessFailureTests` 守护。
- 构建工具清单边界（M11）：仓库根 `tools/manifest.json` 是三件外部构建工具（7-Zip、UPX、resvg）版本与 SHA-256 摘要的单一真相源；`build/BuildTasks.cs` 的 `BuildTaskHelpers` 在未显式传 `-p:*Version` 时读清单版本并强制校验对应摘要（环境变量 `APTT_TOOL_SHA256_*` 仅作显式覆盖）；`ci.yml` / `release.yml` 不再重复版本或摘要，缓存 key 用 `hashFiles('tools/manifest.json')`，`build-verify` 的版本/摘要 inputs 改为可选覆盖。由 `ToolsManifestTests` 与 `build/verify-workflows.py` 守护。
- 资源上限策略边界（M12）：`Configuration/ResourceLimits` 统一计算线程/快筛/worker 默认并行度并施加 `APTT_PARALLELISM` 收紧、`APTT_WORKERS` 优先级、`APTT_GPU_MIN` 覆盖与 GPU 30 秒剩余预算判定；`Planner`、`MultiProcess.ResolveWorkerCount`、`FastFilterStageRunner`、`SelfCheck`、`CandidateExecutionService` 只消费策略结果，不再各自手写核心数与环境变量判断。不引入全局 `IResourceGovernor` 抽象（无多归档并发场景）；由 `ResourceLimitsTests` 与 `InvariantTests` 守护。
- 异常输入解析边界（M13）：归档头解析入口（7z `TryReadProofMaterial`/`TryReadHashLayout`/`TryRead`、ZIP 中央目录与本地头、RAR4 布局、RAR5 头/加密参数）面对截断、位翻转、纯随机字节和超大长度/偏移只返回失败或空结果，不抛未处理异常、不产出越界字段；7z 头范围计算统一走 `TryValidateSignatureOffset`/`TryGetHeaderRange`/`IsRangeWithin` 防 `long` 溢出回绕（修复 `nextHeaderOffset + nextHeaderSize` 越过 `long.MaxValue` 导致流 `Position` 被设到非法值抛 `ArgumentOutOfRangeException`）。固定种子 SplitMix64 变异测试由 `HeaderParsingRobustnessTests` 守护，不引入外部 fuzz 框架。
- 多进程边界（M3）：`MultiProcess` 只负责主进程调度/重投/超时；`MultiProcessWorker` 是工作进程入口；`MultiProcessProtocol` 是标记、批/回复 JSON 与错误解析的线格式契约（`MultiProcessProtocolTests` 钉死字段名与标记值）。
- Hashcat 边界（M3）：`HashcatRunner` 只保留进程编排与参数/结果映射；结果模型在 `Hashcat/HashcatRunModels.cs`，状态 JSON 解析与进度聚合在 `Hashcat/Run/HashcatStatusParser.cs`。
- 自更新边界（M3）：`Upgrade`（partial）负责检查/提示/后台流程；`UpgradeTransport` 负责 TLS/重定向/下载；`PendingUpdate` 负责待应用文件与自我替换；`UpgradeVersion` 负责版本比较；模型与源生成 JSON 在 `UpgradeModels.cs`。
- 选项边界（M4）：`OptionParsers` 只做参数读取/路径与 7z.dll 解析；`OptionPolicies` 只做优先级真值表（GPU、在线、解压、排除/扩展名、严格退出码）；`Options` 负责组装结果。
- 7z 头解析边界：`Formats/SevenZipHeaderReader` 按职责拆为四个 partial 文件——主入口/proof/StoreLayout（`SevenZipHeaderReader.cs`）、流信息与 folder/coder 链（`.Streams.cs`）、文件信息/名字/摘要与属性跳过（`.Files.cs`）、顺序读取原语（`.Reader.cs`）；hash 导出布局仍在 `.Hashcat.cs`。拆分前已用 `docs/baseline/sevenzip-header-golden.json` 与 `SevenZipHeaderGoldenTests` 固定 7 份仓库内嵌小型归档（plain/store/header 加密/multi 三形态/SFX 前缀）的 proof 输出与 `SevenZipStoreLayout` 字段契约；corpus 不依赖随机盐的现场 TestData。
- 账本写入与快筛结论边界（2.12.3）：`LedgerWriter` 默认（未传 `expectedTargets` 或 ≤200 目标）保持每目标整体重写一次；`BatchRunner` 传入总目标数 >200 时自动节流为每 25 个目标或每 5 秒落盘一次并在批次/扫描结束 `Flush()`，异常中断最多丢最后不足 25 个目标的进度（`-Resume` 重跑幂等）。快筛按签名整段否决时阶段状态为 `ExhaustedBySignature`，`Runner.IsInconclusive()` 将「无密码 + 阶梯耗尽 + 存在 `ExhaustedBySignature` 阶段」判为不确定未找到（`TestOutcome.Inconclusive`，账本 `status` 仍 `not-found`，额外记 `inconclusive: true` 与 `counts.inconclusive`，阶段记 `fastFilterTested`/`fullDecodeTested`/`fastFilterFallback`）；`-Resume` 把 `ExhaustedBySignature` 与 `Exhausted` 同等视为已完成。详见 `docs/DEVELOPMENT.md`「快速判错」与 `docs/BENCHMARK.md`「M15-2」。
- 解压安全边界（M15-1，2.12.3 fail-closed）：安全承诺覆盖「恶意归档成员 + 目标路径/祖先上静态预置的重解析点（junction/symlink）」；`SafeExtraction.QueryReparsePoint` 返回 `NotReparsePoint / IsReparsePoint / Unknown` 三态，属性查询失败除 `ERROR_FILE_NOT_FOUND`/`ERROR_PATH_NOT_FOUND` 外一律 `Unknown`，路径检查/建目录/新建文件/合并落点对 `Unknown` 直接阻断（`ExtractionBlockedException`，无副作用）。`SafeExtraction.MergeStaging` 从 staging 合并到目标目录仍是检查后 `File.Move` 的路径式操作，**不把本机同权限并发写者在检查与移动之间替换目录/文件视为已防御的威胁**（与同用户 ACL 信任边界一致，已知边界与触发条件见 `docs/DEVELOPMENT.md`「解压威胁模型」）。若未来将该写者纳入威胁模型，再引入句柄相对操作并补 Windows 并发竞态集成测试。
- 在线共享参考实现边界（2.12.3）：`tools/ProofServer` 仅本机回环地址参考实现（禁止公网部署），候选/票数模型（不覆盖其他候选、每 id 上限 8），`RequestBodyReader` 流式上限 8 MiB + 空闲/总时长超时，并发上限 32、按 IP 限流 30/分钟、字段长度在 base64 解码前检查；`tools/ProofServer.Tests` 入 sln 与 CI。客户端可见线协议不变。
- 解析器范围不变量（M15-4）：7z hash 导出、ZIP 中央目录/本地头扫描、RAR4/5 头解析产出的每个 `offset + size` 都必须落在输入流范围内，畸形归档只能返回失败/跳过条目，不得向下游暴露越界区间或溢出的长度字段；由 `HeaderParsingRobustnessTests` 的固定种子变异语料与显式畸形用例守护。

## 失败分类契约

- 异常到稳定分类的映射放在 `Core/FailureClassifier.cs`，只按异常类型判断，不解析本地化消息。
- `TestOutcome.FailureKind` 为内部机器可读字段；用户可见文本仍走 `TestOutcome.Error`，二者互不替代。
- 新增异常类型时同步更新分类器与 `FailureClassifierTests`。

## 守卫测试

- `ArchivePasswordTestTool.Tests/ArchitectureTests.cs`：
  - 反射检查 `Core` 命名空间类型的字段/属性/构造参数/方法签名不得出现禁止的基础设施类型。
  - 文本扫描 `ArchivePasswordTestTool/Core/*.cs` 不得使用禁止的 API/类型（注释已剔除，含 `Ui.` 命名空间）。
  - 文本扫描基础设施目录（`Hashcat`、`Interop`、`Formats`、`FastFilter`、`Proof`、`Candidates`）不得引用 `Runner`/`BatchRunner`。
  - 文本扫描 `Cli/*.cs` 不得引用归档/执行业务类型（`ArchiveContext`、`ArchiveFormatDetector`、`HashcatExporter`、`HashcatBackend`、`HashcatRunner`、`HashcatInstallLocator`、`OnlineService`、`Planner`、`LedgerWriter`、`ResumePlan`、`Sync.`、`StagePipeline` 等）。
  - 文本扫描 `ArchivePasswordTestTool/**/*.cs`（排除 `Configuration/AppEnvironment.cs`）不得直接调用 `Environment.GetEnvironmentVariable(...)` 或硬编码 `APTT_*` 变量名。