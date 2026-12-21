# hashcat 后端（2.12）

本文档说明 2.12.0 新 hashcat 后端的模块划分、关键契约与不变量。它是对上游 `dawn-lc/ArchivePasswordTestTool` 2.10/2.11 相关能力的选择性移植 + fork 自有编排，不合并上游历史；同步策略见 [UPSTREAM-PORT.md](UPSTREAM-PORT.md)。

## 1. 分层与文件

| 层 | 目录/文件 | 职责 |
|---|---|---|
| 导出 | `Hashcat/Export/*`、`Hashcat/HashcatExport.cs`、`Hashcat/HashcatMode.cs` | 从归档只读导出 hashcat 可直接消费的单行 hash（8 模式）；缺校验流/校验值/结构不可读时返回 `Unsupported` + 原因 |
| 解析补齐 | `Formats/SevenZipHeaderReader.Hashcat.cs`、`Formats/Crc32.cs`、`Interop/Native/DisplayAdapters.cs`、`Interop/ArchiveContext.cs`（`SignatureOffset`）、`Services/VolumeSet.cs`（`CollectPaths`） | 为导出提供 folder 级信息、CRC32、显卡探测、签名偏移与分卷列表 |
| 安装 | `Hashcat/Install/HashcatInstaller.cs`、`ArchiveExtractor.cs`、`HashcatInstallLocator.cs`；`Services/GitHubRelease.cs`、`GitHubAuth.cs`、`AssetDownloader.cs`、`RedirectPolicy.cs`、`HttpTransport.SendFollowingRedirects` | 从 GitHub release 下载（可选）并解压到缓存；`HashcatInstallLocator` 只读定位与版本/模式校验 |
| 准备 | `Hashcat/Prepare/HashcatPreparation.cs`、`HashcatDictionaryFile` | 写 hash 文件；准备单文件字典（编码归一）或掩码输入（`-a 3` + 自定义字符集） |
| 运行 | `Hashcat/Run/HashcatRunner.cs` | 进程参数组装、`--status-json` 解析、退出码语义（0 破解 / 1 穷尽 / 2-3 中止 / 4、255 及其他失败） |
| 编排 | `Hashcat/Run/HashcatBackend.cs`、`Hashcat/HashcatSession.cs` | 定位 → 条件下载 → 输入准备 → 运行 → 7z.dll 复核 → 结果模型；`HashcatSession.cs` 只保留结果模型 |
| 辅助 | `Hashcat/HashcatAdvisor.cs`、`HashcatDeviceProbe.cs`、`Services/CostEstimate.cs` | 显卡探测/建议；慢速完整解码耗时估算 |

已退役：`Acceleration/GpuPasswordTester.cs`、`HashcatLocator.cs`、`HashcatSession.cs`、`GpuToolLocator.cs`、`HashcatExtraction/ArchiveHashExtractor.cs`（不再需要 7z2hashcat）；`ZipAesHashReader.cs` 仍被阶梯默认档判定使用。

## 2. 关键契约

### 2.1 定位与版本

- 查找顺序：自动缓存（`APTT_HASHCAT_CACHE` 或 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat`）→ 程序目录及一级子目录。
- 门槛：**≥ 8.1.0**（`--status-json` 依赖），且 `OpenCL/`、`modules/` 与 8 个模式模块齐全。
- 失败返回 `HashcatLocateResult(Status, Error)`：`TooOld` / `Incomplete` / `MissingModes` / `ProbeFailed` / `NotInstalled`，`Error` 直接可见，不静默当没装。

### 2.2 下载许可

- 默认自动路径：已定位可用 → 不弹新提议；`NotInstalled` + 交互终端（输入/输出均非重定向且 `CI` 未设置）+ 硬件显卡 + 进程内未回答过 → 弹一次提议（默认 N）。重定向/CI 绝不下载。
- `-UseHashcat`：允许下载（缓存命中仍不下载）；`-NoGpu` / `-NoHashcat` 禁用且优先级最高；`APTT_GPU=0` 仅在未显式 `-UseHashcat` 时生效。

### 2.3 引擎顺序与资格

- 仅「原样字典（单个字典文件）」与「掩码」阶段走 hashcat；多字典合并与生成式阶段（规则/日期/内置库/增量等）走 CPU。
- 默认自动路径：字典型先快筛（快筛不适用或开了 `-FallbackFullDecode` 且达阈值时转 GPU，GPU 失败回退 CPU；信号型快筛整段否决且未开 `-FallbackFullDecode` 时直接收尾，保持 2.7.0/上游口径）；掩码阶段直接 GPU（达阈值）→ CPU 回退。
- `-UseHashcat`：字典型阶段（单个字典文件）跳过快筛直接 GPU，GPU 失败回退 CPU；绕过阈值。
- 阈值：默认值来自格式能力表 `Core/FormatCapabilities`（7z/RAR 25,000；ZIP 500,000），由 `Planner.GpuMinPasswordsFor` 经 `Configuration/ResourceLimits` 读取并允许 `APTT_GPU_MIN` 覆盖（环境变量读取经 `Configuration/AppEnvironment`）。资格判定集中在 `Core/ExecutionRouter.IsGpuStageEligible` / `DecideStage`；可导出的 hashcat 模式同样登记在能力表，并由 `FormatCapabilitiesTests` 校验与 `HashcatModeCatalog.Exportable` 一致。

### 2.4 超时与失败

- 命令行不传 `--runtime`。
- 阶段预算由 `CancellationTokenSource.CancelAfter(limits.TimeLimit)` 控制；仅 `Aborted && token.IsCancellationRequested` 映射为 `HashcatAttempt.TimedOut`，Runner 记 `Timeout` 且**不回退 CPU**。
- 退出码 4（显存/运行错误）在 `HashcatRunner` 归 `Failed`，`HashcatBackend.MapRunResult` 映射为 `HashcatAttempt.Failed`，Runner 打印原因并回退 CPU。
- hashcat 报破解但 7z.dll 复核失败 → `Failed`（`HashcatVerificationFailed`）并回退 CPU。

### 2.5 结果与账本

- 命中只由 7z.dll 复核决定；`HashcatSessionResult` 字段：`Attempt / Password / Error / PasswordCount / Tested`。
- 账本沿用 `engine="gpu"`；阶段名、退出码、解压默认行为与 `Proof/*` 不变。

### 2.6 掩码与自定义字符集

- `HashcatInputs`：`Attack = Dictionary | Mask`；掩码时 `Mask` 必填，`CustomCharsets[0..3]` 依次映射 hashcat `-1..-4`（非空才传）。
- 掩码阶段不写字典文件，进度按 `--status-json` 的 `progress[0]`。

## 3. 本地化

- 新增 19 个上游 Hashcat 资源键 + 17 个后端/Runner 消息键 + `SlowFullDecodeWarning`，全部 5 语言（en / zh-CN / ja / fr / ru）。
- `HashcatRunner` / `Session` / `Backend` / `Locator` 不再硬编码中文用户文案。
- 中文回退规则改为 `TwoLetterISOLanguageName == "zh" → zh-CN`，覆盖 `zh-MO`、`zh-Hans-HK` 等新标签。

## 4. 测试与不变量（F1–F8）

| 编号 | 不变量 | 守护测试 |
|---|---|---|
| F1 | 禁用/未获下载许可时零网络、零缓存创建 | `HashcatInvariantTests.F1_*`、`HashcatBackendTests.UnsupportedExportIsUnavailable` |
| F2 | 参数优先级：`-NoGpu`/`-NoHashcat` > `-UseHashcat` > `APTT_GPU=0` | `HashcatInvariantTests.F2_*`、`F1_NoHashcatFlagDisablesAndNoDownload` |
| F3 | 退出码 4 = Failed（非超时）；不再传 `--runtime` | `HashcatInvariantTests.F3_*`、`HashcatBackendTests.ExitCode4IsFailedNotTimedOut`、`DictionaryArgumentsUseAttack0AndDictionary` |
| F4 | 阶段超时用取消令牌 | `HashcatInvariantTests.F4_*`、`AbortedWithCallerCancellationIsTimedOut` |
| F5 | 先定位后下载，仅显式许可才调用安装器 | `HashcatInvariantTests.F5_*` |
| F6 | 旧版 hashcat 可见报错并回退 | `HashcatInvariantTests.F6_*`、`HashcatInstallLocatorTests.RejectsTooOldCachedInstallWithVisibleReason` |
| F7 | `-UseHashcat` 时字典阶段跳过快筛直接 GPU（失败回退 CPU） | `HashcatInvariantTests.F7_*` |
| F8 | 多字典合并即使带 `-UseHashcat` 也不走 GPU | `HashcatInvariantTests.F8_*`、`ExecutionRouter.IsGpuStageEligible` |

离线单测：`HashcatExportTests` / `Rar4HashExportTests` / `ZipHashExportTests` / `Rar4HeaderEncryptionTests` / `ZipPasswordEncodingTests` / `ZipCentralDirectoryTests` / `HashcatAdvisorTests` / `HashcatDictionaryTests` / `HashcatInstallTests`（部分受 `APTT_HASHCAT` 门控）/ `HashcatPreparationTests` / `HashcatRunnerParsingTests` / `HashcatBackendTests` / `HashcatInvariantTests`。
需要真实 hashcat ≥ 8.1.0 的标定：`HashcatRunnerTests`、`HashcatCalibrationTests`（`APTT_HASHCAT` 门控，CI 自动跳过）。