# 项目总览：设计 · 代码地图 · 进度

> 统计基准：2026-12-21，代码快照 `master @ 99e1fd8`（第 203 次提交），最新发布 `2.12.1-Release`，工作树干净。
> 更细的维护者说明见 [DEVELOPMENT.md](DEVELOPMENT.md)、[HASHCAT-BACKEND.md](HASHCAT-BACKEND.md)、[UPSTREAM-PORT.md](UPSTREAM-PORT.md)；使用方式见 [USER_GUIDE.md](USER_GUIDE.md)。

## 1. 项目设计

### 1.1 定位

Windows 控制台压缩包密码测试工具（net10.0，Native AOT + UPX 单文件发布，约 4.2 MB）：对 7z / ZIP / RAR 做**字典与候选生成式测密**，强调「先证伪、再回退、结果可审计」——快筛拒绝明显错误的候选，7z.dll 是密码命中的唯一权威，未命中时按阶梯回退到更强候选，并把过程写入结构化账本/日志。

### 1.2 核心架构

单一可执行项目 + 一个 xUnit 测试项目，传统水平分层，无 DI 容器/中间件/数据库：

```text
Program.Main
  └─ Cli/Instance（参数分流：工作进程 / GUI 委派 / 自更新替换）
       └─ Services/Runner.Run（单包测密 + 阶梯编排）
            ├─ Cli/Options + Services/Ladder + Planner   参数、阶段表、执行规划
            ├─ Interop/ArchiveContext                  7z.dll COM 打开归档、权威密码确认
            ├─ Formats/*                                7z / RAR4 / RAR5 / ZIP 头解析与 hash 导出布局
            ├─ FastFilter/*                             按格式选探针，预筛拒绝错误候选
            ├─ Candidates/*                             字典、掩码、规则、日期、增量、内置库等候选源
            ├─ Services/MultiProcess                    多进程 CPU 测密（主路径）
            ├─ Hashcat/*                                可选 GPU 后端（hashcat ≥ 8.1.0）
            ├─ Services/{Ledger,RunLog,Resume,Scanner,ExpectAnswers}  结果、日志、断点、扫描
            └─ Ui/*                                     Spectre.Console 输出与交互
```

### 1.3 关键设计原则 / 不变量

| 主题 | 约定 |
|---|---|
| 权威确认 | 任何候选（快筛命中、hashcat 破解、-Expect）都必须经 7z.dll `ArchiveContext.TestPassword` 实际验证 |
| 回退阶梯 | `Ladder` 构建阶段序列；预算按阶段/全局取小；剩余 < 30s 不启 GPU；`-NoFallback` 可关闭回退 |
| 引擎顺序 | 默认快筛优先；单个原样字典达阈值时 GPU，失败回退 CPU；`-UseHashcat` 字典型阶段跳过快筛直接 GPU（多字典合并不走 GPU）；掩码阶段整条交 `hashcat -a 3` |
| hashcat | 仅支持 ≥ 8.1.0；8 模式导出（11600/12500/23700/23800/13000/13600/17200/17210）；退出码 4/255/其他 = Failed 回退 CPU；仅调用方取消的 Aborted = Timeout 不回退 |
| 完整性 | 截断检测按签名偏移计算（支持前置杂数据/SFX）；只读判读对瞬时 IO 做 `TransientRetry`，格式探测失败必须抛给外层重试而不是吞成「不适用」 |
| 结果与运维 | `-Json` 账本、`-Log` TSV、`-Check` 自检、`-StrictExitCodes`、`-Scan` 只读扫描、`-Resume` 阶段级续跑 |
| 在线共享 | PoW（Argon2d + Blake2b，约 33s / 4GiB）防伪；显式 opt-in：`-OnlineLookup` 查询、`-ShareFoundPassword` 回传，默认关闭且未授权零外发，`-NoQuery`/`-NoReport` 仍可显式关闭；不跟随重定向、响应上限 64 KiB；`Proof/*` 协议保持不变 |
| 版本与上游 | 版本唯一真相源是 annotated git tag（`x.y.z-Release`）；fork 不 merge 上游，按层移植并记录在 `UPSTREAM-PORT.md` |
| 测试 | xUnit；测试项目 106 个 `.cs`（85 个 `*Tests.cs` + 基础设施，702 个 `[Fact]/[Theory]` 展开为 957 个用例）；共享夹具用 `TestDataCollection`；重型基准/真机 hashcat 用环境变量门控 |
| 多语言 | 改资源必须同步 en / zh-CN / ja / fr / ru 5 套 + 手写 `Resources.Designer.cs`；中文区域统一回退 zh-CN |

### 1.4 运行依赖

- `7z.dll`：优先用户已安装 7-Zip（注册表/默认路径），其次 `-lib`，最后内嵌提取。
- hashcat（可选）：缓存 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\` 或程序目录/一级子目录；`APTT_HASHCAT_CACHE` 可覆盖；交互同意或 `-UseHashcat` 才允许从 GitHub 下载。
- 在线服务：默认地址为占位/可配，网络失败只提示不阻断。

## 2. 代码地图

目录统计（第一方 `.cs`，不含 `bin/obj`）：`Services 36`、`Hashcat 17`、`Candidates 17`、`Interop 13`、`Formats 10`、`Proof 9`、`FastFilter 7`、`Cli 5`、`Ui 4`、`Properties 3`、`Acceleration 2`；测试项目 106 个 `.cs`。

| 目录 | 主要文件 / 职责 |
|---|---|
| `Program.cs` | 入口：启动模式路由、版本号读取 |
| `Cli/` | `Options`（参数解析、优先级）、`Arguments`、`Instance`（进程分流）、`ExitCodes`、`ConfigFile`（`-Config`） |
| `Services/` | `Runner`（单包编排）、`Ladder`、`Planner`（阈值/规划）、`BatchRunner`、`Resume`、`Ledger`、`RunLog`、`Scanner`、`SelfCheck`、`ArchiveChecks`、`ArchiveTruncation`/`ZipTruncation`/`RarTruncation`、`ArchiveExtent`、`ArchiveEnumerator`、`ArchiveSelection`、`ExpectAnswers`、`FailureLog`、`MultiProcess`、`ParallelismLimit`、`PasswordDictionary`、`DictionaryEncoding`、`DictionaryPlanner`、`VolumeSet`、`SevenZip`、`TransientRetry`、`CostEstimate`、`GitHubRelease`/`GitHubAuth`/`AssetDownloader`/`RedirectPolicy`、`HttpTransport`、`Upgrade`、`OnlineService`、`Sync`、`ResultsWriter` |
| `Hashcat/` | 根：`HashcatMode`、`HashcatExport`、`HashcatSession`（结果模型）、`HashcatAdvisor`、`HashcatDeviceProbe`；`Export/`（`HashcatExporter` + 7z/RAR4/RAR5/ZIP 导出器）；`Install/`（`HashcatInstaller`、`HashcatInstallLocator`、`ArchiveExtractor`）；`Prepare/`（`HashcatPreparation`、`HashcatDictionaryFile`）；`Run/`（`HashcatRunner`、`HashcatBackend`、`HashcatDownloadConsent`） |
| `Candidates/` | 候选源契约与实现（Literal/Mask/NumericRange/Incremental/Rules/Date/Chain/Wordlist/Wordlists/BuiltinLibraries）、`MaskSpec`、游标（Materialized/Streaming）、内嵌词表资产 `Data/` |
| `FastFilter/` | `FastFilter`、`PasswordProbeFactory`、`ZipCryptoCipher`/`ZipCryptoProbe`、`SevenZipStoreProbe`、`Rar4StoreProbe` |
| `Formats/` | `SevenZipHeaderReader`（主入口/`.Streams.cs`/`.Files.cs`/`.Reader.cs`/`.Hashcat.cs` 五个 partial）、`LzmaDecoder`、`LogicalFileStream`、`ZipCentralDirectory`/`ZipEntryReader`、`Rar4HeaderReader`/`Rar5HeaderReader`、`Crc32`、`ContentSignature` |
| `Interop/` | `ArchiveContext`（7z.dll 打开/确认/元信息含 `SignatureOffset`、`FailurePathBytes`、`FailureRequiresFullDecode`）、`ArchiveFormatDetector`（签名扫描 + `DetectArchiveFormatChecked`）、COM 契约、`EmbeddedSevenZip`、`MemberPathGuard`、密钥派生、`Native/DisplayAdapters`、`CpuTopology` |
| `Proof/` | Argon2d、Blake2b、MemoryHardPow、MerkleCommitment、`PowSeed`、`ProofCanonical`、`ProofFormat`、`ProofMaterial`、`ProofMaterialReader` |
| `Acceleration/` | 仅保留 `HashExtraction/ZipAesHashReader.cs`（阶梯默认档判定）与 `HashExtraction/VolumeReader.cs`（截断检测） |
| `Ui/` | `Ui`、`Banner`、`ConsoleTitle`、`InteractivePrompts` |
| `Properties/` | 5 语言 `Resources*.resx`、`Resources.Designer.cs`、`EmbeddedResourceManager` |
| `ArchivePasswordTestTool.Tests/` | 单元/端到端/不变量/标定；`Infrastructure/TestDataFixture` 自动生成样本；`HashcatInvariantTests` 守护 F1–F8；真机用例受 `APTT_HASHCAT` 门控 |
| `build/`、`.github/workflows/` | 构建期任务（`BuildTasks.cs`、`AppIconTask.cs`）、`verify-workflows.py`、`ci.yml`、`release.yml` |

**核心调用链**

1. 参数：`Program` → `Options.Parse` → `Instance` → `Runner.Run`。
2. 单包：`ArchiveFormatDetector` → `ArchiveChecks`/截断检测 → `ArchiveContext` 打开 → `Ladder.Build` 得阶段表。
3. 每阶段：`FastFilter`（适用时）→ `Planner` 判断 GPU 资格 → `HashcatBackend.RunDictionary/RunMask` 或 `MultiProcess` CPU → 7z.dll 复核。
4. 结果：`Ledger`/`RunLog`/`ResultsWriter`/`FailureLog` 输出；`BatchRunner` 负责批量与 `-Resume` 阶段跳过。

## 3. 进度更新

### 3.1 当前状态

| 项 | 状态 |
|---|---|
| 最新发布 | `2.12.1-Release`（2026-12-20，https://github.com/libai4hao/ArchivePasswordTestTool/releases/tag/2.12.1-Release） |
| 代码快照 | `master @ 99e1fd8`，203 次提交，与 tag 对齐，工作树干净 |
| 上游关系 | 上游 `dawn-lc/ArchivePasswordTestTool` 2.11.0（`1c1be13`）参考已导出；不 merge 上游，按层移植并核销，详见 `UPSTREAM-PORT.md` |
| hashcat | 本机已安装 8.1.0 到 `<工具目录>\hashcat-8.1.0`，缓存目录用 junction 指向该处；`-Check` 识别为 cache 8.1.0 |

### 3.2 近期版本里程碑

| 版本 | 日期 | 主要变化 |
|---|---|---|
| 2.12.1 | 2026-12-20 | 多字典 + `-UseHashcat` 不再绕过 GPU 限制；截断检测瞬时占用异常外抛重试；文档口径统一 |
| 2.12.0 | 2026-12-20 | 引入 hashcat 后端（8 模式导出、安装/定位/≥8.1.0 门槛、`-UseHashcat`/`-NoHashcat`、掩码 `-a 3`、下载提议、回退语义）；慢速解码预警；退役旧 GPU 实现；上游 2.11 对齐；测试依赖与 actions 升级 |
| 2.7.0 | 2026-12-11 | `-Resume` 阶段级断点续跑 |
| 2.6.8–2.6.12 | 2026-12-10 ~ 12-11 | 多文件 store 快筛、SFX/前置杂数据截断检测、瞬时重试、`-Json`/`-StrictExitCodes`/`-Check`、输入治理与 `-Scan`、`-Mask` GPU（已被 2.12 取代） |

### 3.3 验证状态

- CI（`master @ 99e1fd8`，run 50647150914）：成功，测试 **938 通过 / 19 跳过 / 0 失败**；无 Node.js 20 弃用警告。
- Release 工作流（`2.12.1-Release`，run 50649118272）：成功，产物 `ArchivePasswordTestTool.exe`（5,077,504 字节），测试 938 / 19 / 0。
- 本机真机 hashcat（`APTT_HASHCAT=<工具目录>\hashcat-8.1.0\hashcat.exe`）：真机标定 + Runner + Install 用例通过；覆盖 7z、RAR4 头/存储、RAR5、ZipCrypto（stored/deflate/data descriptor/Zip64）、WinZip AES；`-Check` 识别 cache 8.1.0。
- 测试门控：重型基准 `APTT_HEAVY_TESTS=1`；真实 hashcat 用例 `APTT_HASHCAT`；真实下载安装用例 `APTT_HASHCAT_INSTALL=1`（本轮已在本机通过）。

### 3.4 已完成大项

- 2.12 hashcat 后端全链路（P0 仓库治理 → P1a 导出 → P1b 网络/安装/准备/运行/Backend → P1c Runner/Options/自检接入 → P1d 慢速预估 → P2 2.11 对齐 → P3 发布）。
- 文档体系：`HASHCAT-BACKEND.md`、`UPSTREAM-PORT.md`、README/USER_GUIDE/DEVELOPMENT/BUILD 同步。
- 缺陷修复：英文系统 cp1252 字典被误判 GBK；多字典 GPU 静默漏字典；格式探测瞬时失败被吞导致截断检测误判不适用。

### 3.5 待办 / 未验证

- 真机 hashcat 验收目前在本机完成；CI 仍无 hashcat，相关 19 个用例在 CI 跳过，需在有显卡/授权环境时按需复跑。
- 规则/内置库/日期/增量候选的 GPU 攻击本版未做，仅 wordlist 与 mask 走 hashcat。
- 在线服务默认地址仍为占位，生产部署地址与 PoW 端到端验收未在仓库内固化。
- 若后续继续跟进上游，按 `UPSTREAM-PORT.md` 的同步流程对比 `upstream/master`（当前参考为 2.11.0）。