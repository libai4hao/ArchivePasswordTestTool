# 验证状态（单一真相源）

> 目的：把「静态可核对」「自动测试」「依赖外部环境」「历史人工」「尚未验证」分开，避免把历史人工记录（MANUAL）或 CI 跳过的用例（SKIP）当成自动通过（AUTO）。
> 本表每个迭代收尾只更新这一处；`BASELINE.md` / `PROJECT-OVERVIEW.md` 只保留版本节点摘要。
> 最近更新：2026-12-21（2.12.3，Correctness & Security Hardening）。

## 口径

| 列 | 含义 |
|---|---|
| STATIC | 源码/配置/文档可逐项核对（本次复核阅读对应实现与文档一致性；不是运行时证明） |
| AUTO | 自动化测试/构建在本机或 CI 实际跑过并通过（注明命令与日期，未跑不填） |
| ENV | 是否依赖本机外部环境（7-Zip CLI、真实显卡/hashcat、Windows NTFS、网络、MSVC 等） |
| MANUAL（日期+硬件） | 历史人工执行记录，注明日期与硬件；无法考证时明确写「待考」，不折算为 AUTO |
| PENDING | 尚未做、未重跑或明确不在本仓范围 |

## 当前状态表（2.12.3）

| 能力 | STATIC | AUTO | ENV | MANUAL（日期+硬件） | PENDING |
|---|---|---|---|---|---|
| CPU 测密 / 多进程 / 候选生成 | PASS（`Runner`/`CandidateExecutionService`/`MultiProcess` 路径已核对） | PASS：2026-12-21 本机 Release 主测试 1241 总数 / 1220 通过 / 21 跳过 / 0 失败（2m30s）；Debug 同口径（1241/1220/21/0，3m17s） | 需 7-Zip CLI 生成 `TestData`（本机 `D:\utools\7-Zip\7z.dll`；CI 有 `C:\Program Files\7-Zip\7z.exe`） | — | — |
| FastFilter（7z Copy / RAR4 / ZipCrypto） | PASS：H1 语义（`RequiredPrefixLength`、短载荷不建探针、`ExhaustedBySignature`、`Inconclusive`、账本 additive 字段、`-Resume` 映射）已核对 | PASS：`FastFilterTests` / `FastFilterEndToEndTests` / `SevenZipStoreProbeTests` / `Rar4FastFilterTests` 在 2026-12-21 Release+Debug 全量中通过；假阴性 zip 默认不确定、`-FallbackFullDecode` 找回、短内容跳过快筛均有用例 | — | 加速比记录（2026-12-21 本机 i5-13400F 16 逻辑核 Debug，2.12.x 早期实测）：7z 256MB 9.9×、RAR4 256MB 7.7×、ZipCrypto ≈1.1×（不是本次 2.12.3 重跑） | 真实 RAR4 `-ma4` 加密样本缺失（本机无 WinRAR；17 个真实 RAR4 均未加密） |
| 解压安全（staging / 重解析点） | PASS：`QueryReparsePoint` 三态、`FindReparsePointOnPath`/`EnsureDirectoryTree`/`CreateNewFile`/`MergeStaging` 的 `Unknown` 阻断已核对 | PASS：`ExtractionSecurityTests` / `ExtractionTests` / `MemberPathGuardTests` 在 2026-12-21 Release+Debug 全量中通过（含悬空 junction、三态区分、`Unknown` 各落点无副作用） | 需 Windows NTFS + 允许创建 junction/symlink 的本机权限 | — | 同权限并发写者在检查与移动之间替换目标：按 M15-1 决策**不在威胁模型内** |
| 归档头解析鲁棒性 | PASS：`HeaderParsingRobustnessTests` 覆盖范围与 7z/ZIP/RAR 越界修复已核对 | PASS：2026-12-21 全量通过（固定种子变异语料 + 溢出回归） | — | — | 外部 fuzz 框架/长时 fuzz 不引入 |
| 账本写入与节流（H7） | PASS：`LedgerWriter` 阈值 200/25/5s、`Flush()`、`BatchRunner`/`Scanner` 接线已核对 | PASS：`LedgerTests` 新增/既有用例（≤200 每目标落盘、>200 节流与时间间隔、`Flush`、inconclusive 计数/字段、fallback 映射）2026-12-21 全量通过 | 磁盘写入（临时目录） | — | —（节流后 M15-2 新基准已复测：100/1,000/10,000 目标 = 198 ms / 270 ms / 8.49 s，累计逻辑写入 6.26 MB / 26.39 MB / 2.47 GB，见 `docs/BENCHMARK.md`；10,000 目标节流前为 180.6 s / 61.35 GB） |
| 在线共享客户端（opt-in / 传输 / PoW 材料） | PASS：网络行为表与 `BatchRunner`/`Upgrade`/`OnlineService`/`HashcatInstaller` 路径逐条核对 | PASS：`OnlineServiceTests` / `OnlineTransportTests` / `RedactionEndToEndTests` / `ProofMaterialTests` / `Argon2dTests` 等在 2026-12-21 全量通过（测试用缩小 PoW 参数） | 真实网络/公网服务不参与自动测试 | 生产参数 PoW 单次：2026-12-21 本机 i5-13400F 16 逻辑核 Debug 约 33 s / 4 GiB 峰值（`HeavyFact` 记录 43 s；来源为 `DEVELOPMENT.md`/`BASELINE.md` 历史记录） | 公网部署形态（TLS/反向代理/鉴权/多实例）**不在本仓交付范围**；真实 RAR4 加密样本缺 |
| ProofServer 参考实现（H5/H6） | PASS：只允许回环地址、候选/票数模型、候选上限 8、流式 8 MiB/空闲 5s/总 15s、并发 32、限流 30/min、字段解码前限长已核对 | PASS：`tools/ProofServer.Tests` 27/27（2026-12-21 本机 Release 796 ms + Debug 全量） | `HttpListener` 回环（Windows 本机）；CI windows-latest 运行同一套测试 | 2.12.3 前参考实现 + 真实 exe 的「首次回传落库 → 二次查询命中」闭环（2026-12-21 本机 i5-13400F，约 33 s 回传 / 0.4 s 命中）；2.12.3 新实现仅 AUTO 覆盖，未重跑真 exe 闭环 | 公网能力（鉴权/审计/TLS/独立验密/事务存储）**明确不做**；跨机器真实网络并发压测未做 |
| GPU Hashcat 路由 / 8 模式导出 / 回退 | PASS：`ExecutionRouter`/`HashcatExporter`/`HashcatInvariantTests` 覆盖口径已核对 | PARTIAL：逻辑/导出/路由/回退用例离线通过；真机用例在 CI **SKIP**（主测试 21 个跳过 = HashcatCalibration 9 + MemoryHardPow 4 + HashcatRunner 3 + HashcatInstall 2 + M15Benchmark 2 + PowDemo 1） | 需真实 hashcat ≥ 8.1.0 + 显卡/OpenCL（`APTT_HASHCAT=<hashcat>\hashcat.exe`） | **MANUAL PASS（12/12）**：2026-12-21 本机复测 `HashcatCalibrationTests`(9)+`HashcatRunnerTests`(3)，hashcat v8.1.0，AMD Radeon RX 6650 XT（OpenCL 2.0，8 GiB，16 CU）；覆盖 7z、RAR4 头/存储、RAR5、ZipCrypto（stored/deflate/data descriptor/Zip64）、WinZip AES，耗时约 45 s 总计（仍不计入 AUTO；M0 首轮记录日期/硬件待考） | 无（下次更换显卡/hashcat 版本时按需复跑） |
| Hashcat 安装 / 下载 | PASS：`HashcatInstaller`/定位/摘要校验/同意流程已核对 | PARTIAL：定位/参数/状态解析离线用例通过；真实下载安装用例 CI **SKIP** | `APTT_HASHCAT_INSTALL=1` + 网络 | **MANUAL PASS**：历史记录「本轮已在本机通过」（`PROJECT-OVERVIEW.md`；日期与硬件**待考**） | 需要时在联网本机复跑并补日期/硬件 |
| 构建复现性（H4） | PASS：`global.json`（10.0.405 / latestFeature）、4 份 `packages.lock.json`、`RestorePackagesWithLockFile`、主程序 `RuntimeIdentifiers=win-x64`、workflow `global-json-file` + 缓存 lock、`dotnet restore --locked-mode` 已核对；本机两种 locked-mode restore 均通过 | PASS：2026-12-21 本机 Release 构建 0 警告 0 错误，`dotnet restore ArchivePasswordTestTool.sln --locked-mode` 通过（2.12.3 最终代码将再复跑一次 Release 测试）；Debug/Release 全量测试通过 | 需 NuGet 源（首次还原）与 windows-latest（CI） | — | GitHub Actions 固定 commit SHA + dependabot、Release SBOM/SHA256SUMS、EXE 代码签名（排后 backlog） |
| CI / Release / CLI 基线 / AOT / UPX | PASS：`.github/actions/build-verify` 已含 locked-mode restore、主测试 + `ProofServer.Tests`、CLI 基线校验、两种 publish 与冒烟；actions 均为 node24 系版本（checkout@v7 / setup-dotnet@v6 / cache@v6 / upload-artifact@v7） | PASS：CI（`master @ 8139744`，run 50832878044；`ac4d6dc`，run 50836302225 复核，2026-12-21）：主测试 1220 通过 / 21 跳过 / 0 失败（总数 1241），`ProofServer.Tests` 27/27，CLI 快照 6 场景 30 文件通过，单文件 13,766,780 B（v2.12.3 发布）与 AOT+UPX 5,135,360 B 均通过真实解密冒烟，日志无 Node.js 20 弃用警告。Release run 50837973678：成功，GitHub Release 已发布（见下）。本机：CLI 行为基线 `pwsh -File build\capture-m0-baseline.ps1 -Verify` **通过**（2026-12-21）；Release 构建 0 警告 0 错误 | GitHub Actions `windows-latest`；AOT 需 MSVC 链接器 | **MANUAL PASS（2.12.2 历史）**：2026-12-21 CI run 50809286466 / Release run 50809323061（windows-latest），1194 通过/21 跳过，CLI 快照 6 场景 30 文件通过，AOT+UPX 5,130,752 B，单文件与 AOT 冒烟通过，无 Node.js 20 警告 | 2.12.3 的 AOT 产物本机未重跑（由 CI 构建/冒烟）；2.12.3-Release 已发布（tag `2.12.3-Release` @ `8bba184`，Release run 50837973678，资产 5,135,360 B，SHA-256 `0613ef6e…c198eff`） |
| 联网行为文档（H3） | PASS：`README.md` 与 `docs/USER_GUIDE.md §11.1` 同一张网络行为表，覆盖更新检查（Release 默认启用、重定向仍检查、空 SNI 降级仅提示）、更新包下载条件、在线查询/回传、Hashcat 下载、构建期工具下载与关闭方式 | — | — | — | `--offline` 汇总开关未做（2.12.3 不改 CLI 面，按要求只补文档） |

## 2.12.3 收尾记录

- 本机 Release（2026-12-21）：`dotnet build ArchivePasswordTestTool.sln -c Release --no-restore` → 0 警告 0 错误；主测试 **1241 总数 / 1220 通过 / 21 跳过 / 0 失败**（2m30s）；`tools/ProofServer.Tests` **27/27 通过**（796 ms）。
- 本机 Debug（2026-12-21）：主测试 **1241 总数 / 1220 通过 / 21 跳过 / 0 失败**；`tools/ProofServer.Tests` **27/27 通过**。
- 环境：Windows 台式机（用户会话环境），.NET SDK 10.0.405；本机有 hashcat 8.1.0 与 AMD Radeon RX 6650 XT（8 GiB，OpenCL 2.0），真机相关用例仍只作 MANUAL、不进 CI；CI 中 21 个跳过项构成见上表。
- CLI 行为基线（2026-12-21 本机）：`pwsh -NoProfile -File build\capture-m0-baseline.ps1 -Verify` → **通过**（6 个场景、30 个快照文件与参考一致）。
- GitHub Actions CI（run 50832878044，commit `8139744`，2026-12-21）：**成功**（6m55s）；主测试 1220 通过 / 21 跳过 / 0 失败（Total 1241），`ProofServer.Tests` 27/27，CLI 快照通过，单文件 13,766,762 B / AOT+UPX 5,135,360 B（v0.0.0）冒烟通过，日志无 `Node.js 20` 弃用警告。
- 真机 Hashcat 标定（2026-12-21 本机，MANUAL，不进 CI）：设置 `APTT_HASHCAT` 指向本机 hashcat 8.1.0 的 `hashcat.exe` 后运行 `--filter "FullyQualifiedName~HashcatCalibrationTests|FullyQualifiedName~HashcatRunnerTests"` → **12/12 通过**（`RunReportsAbortedWhenCancelled` 20 s，其余 1–3 s；AMD Radeon RX 6650 XT，OpenCL 2.0，8 GiB）。
- 账本扩展性基准（2026-12-21 本机 Release，`APTT_HEAVY_TESTS=1`，`M15BenchmarkTests` 已改为按生产接线传 `expectedTargets` 并末尾 `Flush()`）：100 / 1,000 / 10,000 目标 = **198 ms / 270 ms / 8.49 s**，实际写入 99 / 41 / 401 次，累计逻辑写入 6.26 MB / 26.39 MB / 2.47 GB；256 MiB 哈希吞吐 1500.6 / 1376.0 / 1398.7 MiB/s。节流前 1,000 / 10,000 目标为 3.435 s / 180.6 s、累计写入 614 MB / 61.35 GB。
- GitHub Actions CI（commit `ac4d6dc`，run 50836302225，2026-12-21）：**成功**；主测试 1220 通过 / 21 跳过 / 0 失败（Total 1241），`ProofServer.Tests` 27/27，CLI 快照通过，单文件与 AOT+UPX 冒烟通过，日志无 `Node.js 20` 弃用警告。（前一次 `8139744` / run 50832878044 同为成功。）
- GitHub Actions Release（tag `2.12.3-Release` @ `8bba184`，run 50837973678，2026-12-21）：**成功**（5m39s），GitHub Release 已发布（Latest）：资产 `ArchivePasswordTestTool.exe` 5,135,360 字节（Native AOT + UPX，注入版本 2.12.3，SHA-256 `0613ef6e3c1c7b8eae54b237963c6b7fcdeea71d741cd39d8a7cd0c08c198eff`）；主测试 1220 通过 / 21 跳过 / 0 失败（Total 1241），`ProofServer.Tests` 27/27，CLI 快照通过，单文件（13,766,780 B）与 AOT（5,135,360 B）两种发布形态冒烟通过，日志无 `Node.js 20` 弃用警告。

## 刷新命令

```powershell
dotnet restore ArchivePasswordTestTool.sln --locked-mode
dotnet build ArchivePasswordTestTool.sln -c Debug --no-restore
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Debug --no-build
dotnet test tools\ProofServer.Tests\ProofServer.Tests.csproj -c Debug --no-build

dotnet build ArchivePasswordTestTool.sln -c Release --no-restore
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Release --no-build
dotnet test tools\ProofServer.Tests\ProofServer.Tests.csproj -c Release --no-build

pwsh -NoProfile -File build\capture-m0-baseline.ps1 -Verify
```

手动/重型（不进 CI）：

```powershell
# 真机 hashcat（需 APTT_HASHCAT 指向 hashcat ≥ 8.1.0 的 exe；执行后把日期+硬件补到上表 MANUAL 列）
$env:APTT_HASHCAT = '<工具目录>\hashcat-8.1.0\hashcat.exe'
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~Hashcat"

# 重型 PoW / 账本扩展性基准（必须 APTT_HEAVY_TESTS=1，低负载档运行）
$env:APTT_HEAVY_TESTS = '1'
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~M15BenchmarkTests|FullyQualifiedName~MemoryHardPowTests|FullyQualifiedName~PowDemoTests" --logger "console;verbosity=detailed"
```