# M0 基线（2026-12-21）

> 对应重构评估报告中的 M0「冻结基线与构建环境」可选补充项：重型基准实测、golden fixtures 的 SHA-256 清单、主要 CLI 场景行为快照。
> 记录环境：Windows 11 · 16 逻辑核 / 32 GB 内存 · .NET SDK 10.0.405 / Runtime 10.0.16 · 代码基线 `master @ b254bc2`（含 M1 三项 P0 修复）。

## 1. 常规基线

> 验证证据口径（STATIC / AUTO / ENV / MANUAL / PENDING）以 [VERIFICATION.md](VERIFICATION.md) 为单一真相源；本节保留 2.12.2 及之前的历史归档记录。

| 项目 | 结果 |
| --- | --- |
| 本机全量测试（2.12.3，Release） | 主测试 1241 总数 / 1220 通过 / 21 跳过 / 0 失败；`tools/ProofServer.Tests` 27/27 通过（2026-12-21，本机，SDK 10.0.405） |
| 本机全量测试（2.12.3，Debug） | 主测试 1241 总数 / 1220 通过 / 21 跳过 / 0 失败；`tools/ProofServer.Tests` 27/27 通过（2026-12-21，本机） |
| 本机全量测试（2.12.2 历史，Debug） | 1215 总数 / 1194 通过 / 21 跳过 / 0 失败（M15 完成后的复测；M0–M10 时期为 1151/1132，M13 时期为 1179/1160，M14 时期为 1209/1190/19；M3–M15 累计：SevenZipHeaderReader golden/拆分 + 架构守卫扩展 + M7 执行层拆分/ExecutionRouterTests + M8 格式能力表/FormatCapabilitiesTests + M9 配置口径收敛/ConfigurationTests/环境变量读取守卫 + M10 可观测性字段与 Job Object/WorkerJobObjectTests + M11 工具清单 + M12 资源上限 + M13 归档头解析鲁棒性 + M14 分卷区间/fail-closed 身份/账本 schema/尝试数统一 + M15 解析器范围不变量/哈希进度/基准/在线测试服务端线程治理） |
| 本机全量测试（2.12.2 历史，Release） | 1215 总数 / 1194 通过 / 21 跳过 / 0 失败（同上） |
| Release 构建 | 0 警告 0 错误 |
| Native AOT publish + UPX | 5,077,504 字节，`-Check` 退出码 0（M0 首轮实测） |
| 远端 CI | 2.12.3：CI run `50832878044`、`50836302225` 与 Release run `50837973678` 全部通过；主测试 1220 通过 / 21 跳过 / 0 失败（总数 1241）+ `ProofServer.Tests` 27/27，CLI 快照 6 场景 30 文件通过，AOT+UPX 5,135,360 字节（v2.12.3）冒烟通过，无 Node.js 20 弃用警告；已发布 GitHub Release `2.12.3-Release`。2.12.2：run `50658048364`、`50660077378` 失败于历史 junk 前缀偶发用例；补诊断后 `50661074803`、`50661959006` 及 3 个临时分支并行运行共 5 次全部通过 |
| 真机 Hashcat | **MANUAL PASS（2.12.3 复测，2026-12-21）**：`APTT_HASHCAT` 12/12 通过（hashcat v8.1.0，AMD Radeon RX 6650 XT / OpenCL 2.0 / 8 GiB；`HashcatCalibrationTests` 9 + `HashcatRunnerTests` 3）。非 AUTO，CI 中 21 个相关用例为 SKIP；M0 首轮 12/12 人工记录日期与硬件待考 |
| 账本扩展性（2.12.3 节流后复测） | 本机 Release `APTT_HEAVY_TESTS=1`：100 / 1,000 / 10,000 目标 = 198 ms / 270 ms / 8.49 s，累计逻辑写入 6.26 MB / 26.39 MB / 2.47 GB（节流前 1,000 / 10,000 为 3.435 s / 180.6 s、614 MB / 61.35 GB）；详见 `BENCHMARK.md` |

测试分组（按文件/特性归类，便于按需挑选）：

- **快速单元**：`ArgumentsTests`、`OptionsGenerationTests`、`CandidateSourceTests`、`DictionaryPlannerTests`、`LadderTests`、`ResumeTests`、`ResumeIdentityTests`、`MemoryHardPowTests`（非重型部分）等无外部夹具用例。
- **集成/归档 fixtures**：所有标注 `[Collection(TestDataCollection.Name)]` 的测试类，覆盖 `EndToEndTests`、`ArchiveTruncationTests`、`RarTruncationTests`、`ZipTruncationTests`、`FormatDetectionTests`、`FastFilterTests`、`ExtractionTests`、`ScanTests`、`ResumeEndToEndTests`、`OnlineServiceTests`、`RedactionEndToEndTests`、`ProofMaterialTests`、`SevenZipStoreProbeTests`、`SevenZipHeaderGoldenTests` 等。
- **Windows 特定**：`ExtractionSecurityTests`（junction/symlink 重解析点）、`CetCompatTests`、`InteropAotCompatibilityTests`、`SourceEncodingTests`、`LocalizationTests`、`ConsoleInitializationTests`。
- **Hashcat/GPU 真机**：带 `[RequiresFact(ExternalTool.Hashcat)]` 的 `HashcatRunnerTests`、`HashcatCalibrationTests`、`HashcatBackendTests` 等；需设置 `APTT_HASHCAT=1`。重型 PoW 基准带 `[HeavyFact]`，需设置 `APTT_HEAVY_TESTS=1`。
- **多进程与故障**：`MultiProcessFailureTests`、`MultiProcessBatchSizeTests`、`TransientRetryTests`、`FailureLogTests`、`UpgradeTests`、`OnlineTransportTests`。

## 2. 重型基准（`APTT_HEAVY_TESTS=1`）

执行命令：

```powershell
$env:APTT_HEAVY_TESTS = '1'
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Debug --no-build `
  --filter "FullyQualifiedName~MemoryHardPowTests|FullyQualifiedName~PowDemoTests" `
  --logger "console;verbosity=detailed"
```

本次结果：**22 总数 / 22 通过 / 0 跳过**，总耗时约 5 分 26 秒（其中 5 条 `[HeavyFact]` 由跳过变为实际执行）。单次实测值受机器负载影响，只作记录，不作墙钟断言。

| 用例 | 实测输出 |
| --- | --- |
| `MemoryHardPowTests.ProductionProfile` | blocks=4194304 memory=4096MiB workingSet=4223MiB lanes=4 solve=43055ms verifyCold=30.14ms verifyWarm=30.54ms proof=366956chars binary=275217B |
| `MemoryHardPowTests.LaneScaling` | lanes=1: 41811ms / 49MiB/s；lanes=2: 16675ms / 123MiB/s；lanes=4: 13509ms / 152MiB/s（固定 2048 MiB） |
| `MemoryHardPowTests.MemoryScaling` | 2^22（4096MiB）solve=25601ms；2^23（8192MiB）solve=57103ms |
| `MemoryHardPowTests.GrindCostPerAttempt` | p=124.90us s=37.91us reveal=64 blocks=4194304；预算 1s→f=88.7%/3633MiB，60s→82.8%/3392MiB，3600s→77.5%/3174MiB，86400s→73.6%/3016MiB |
| `PowDemoTests.Demonstrate` | 参数 4096MiB/4 lane/Merkle 高 22/抽查 64/证明 275,217B；诚实求解 36324ms；验证 27.53ms；篡改拒绝 18.49ms；攻击模拟 75%:5次(0.95x)、50%:74次(1.15x)、25%:3842次(0.91x)；外推 80% 内存≈68.9 秒、75%≈61.9 分钟、70%≈3 天 |

## 3. Golden fixtures SHA-256

- 清单：`docs/baseline/golden-fixtures.sha256.txt`（48 项，`TestData` 顶层夹具文件 + `MultiPayload/*`，排除运行时生成的 `aptt-failures.jsonl`）。
- 采集脚本：`build/capture-m0-baseline.ps1`；每次运行先校验 `TestData/Secret.7z` 存在，再计算 SHA-256。
- **稳定性边界**：`TestData` 不入库，由 `TestDataFixture` 现场生成。7z/ZIP/SFX 夹具由 7z CLI 带随机盐生成，`NotAnArchive.exe`/SFX stub 取自本机 `notepad.exe`，`Payload.bin` 与 `MultiPayload` 使用 `Random.Shared`，因此**重建 TestData 后哈希会变化**；RAR 样本的盐/IV 固定，但内容依赖随机 `Payload.bin`。所以该清单是当前快照的参考记录，适合排查夹具差异，不作为跨机器/跨重建的硬门禁。7z 头解析器的严格 golden 回归已另行采用仓库内自包含的小型 corpus（见下），不依赖该随机夹具清单。
- **解析器 golden corpus**：`docs/baseline/sevenzip-header-golden.json` 自包含 7 份由 7-Zip 26.05 生成的小型归档（plain、store、header 加密、multi solid/nonsolid/plain、4096 字节前缀的 SFX），内嵌 base64 字节并固定其签名偏移、proof 头长度/SHA-256、sample 区间，以及 store 样本的 `SevenZipStoreLayout` 全字段（含固定 AES 属性）；字节在仓库内固定，不依赖现场重建的 TestData（其盐/IV 与 payload 随机），由 `SevenZipHeaderGoldenTests` 在每次测试时逐字段校验。
- **解析器异常输入鲁棒性（M13/M15-4）**：`HeaderParsingRobustnessTests` 用固定种子 SplitMix64 对上述 7z golden corpus、内存构造的最小 ZIP、随机/截断字节与 RAR4/RAR5 头做确定性变异，断言 4 种格式解析入口只返回失败/空结果；M15-4 起每个解析结果都校验偏移/长度在输入流内且不超过解析上限，显式覆盖 RAR5 第 10 字节 vint 溢出与 ZIP 中央目录越界 packedSize，修复了 7z PackPos/打包大小累加溢出、RAR5 头/extra/数据区越界、ZIP 本地头偏移与大小越界等缺陷；不引入外部 fuzz 框架、不使用时间/机器相关的随机种子。
- **M15-2 扩展性基准**：`M15BenchmarkTests`（`APTT_HEAVY_TESTS=1`，不进 CI）实测账本整写 100/1,000/10,000 目标与 256 MiB 流式哈希吞吐；数据与「暂不引入 JSONL journal / 不做哈希缓存」的决策见 `docs/BENCHMARK.md`「M15-2 扩展性基准」，默认运行多出 2 个跳过用例。

## 4. CLI 行为快照

快照位于 `docs/baseline/cli/<scenario>/`，共 6 个主要场景；所有运行统一设置 `APTT_NO_UPGRADE_CHECK=1`、`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`（英文）、`NO_COLOR=1`，并带 `-NoQuery`、`-NoFallback`，与在线服务/内置字典/更新检查解耦。

| 场景 | 参数（工作目录内夹具） | 退出码 | 关键产物 |
| --- | --- | --- | --- |
| `check` | `-Check` | 0 | `stdout.txt`（环境自检） |
| `hit_wordlist` | `-D DictOK.txt -F Secret.7z -NoGpu -NoQuery -NoFallback -NoExtract -NoReport` | 0 | 命中结果卡片，密码 `Correct123!` |
| `miss_wordlist` | `-D Dict7.txt -F Secret.7z -NoGpu -NoQuery -NoFallback -NoExtract -NoReport` | 0 | 未命中结果卡片 + `aptt-failures.jsonl` |
| `truncated_archive` | `-D DictOK.txt -F broken.7z -NoGpu -NoQuery -NoFallback -NoExtract -NoReport`（截掉 1000 字节） | 1 | 截断报错：expected 51378 / found 50378 + `aptt-failures.jsonl` |
| `ledger_extract` | `-D DictOK.txt -F Secret.7z -Json ledger.json -Log run.log -X out -NoGpu -NoQuery -NoFallback -NoReport` | 0 | `ledger.json`（schemaVersion=2）、`run.log`、`out/Secret/Payload.bin`（目录产物） |
| `scan` | `-Scan -F Secret.7z -NoQuery -Json scan.json -Log scan.log` | 0 | `scan.json`、`scan.log` |

归一化规则（脚本内置，自动校验覆盖 6 个场景共 30 个快照文件）：

- 工作目录替换为 `<WORK>`、仓库根替换为 `<REPO>`、其余绝对路径替换为 `<PATH>`；
- ISO 时间戳替换为 `<TIMESTAMP>`、耗时替换为 `<ELAPSED>` / `<SECONDS>`、速度替换为 `<N> passwords/s`；
- 账本中的 `targetIdentity` 与旧版 `dictionaryFingerprint` 替换为占位符（分别依赖随机夹具内容与路径/写入时刻）；候选计划指纹、字典内容摘要与阶段输入指纹保留原值，用于观察行为变化；
- `-Check` 报告中的 hashcat 安装详情替换为 `<ENV>`、CPU 核数/并行上限替换为 `<N>`，避免跨机器环境差异造成误报；
- 连续空格折叠为单空格、表格横线折叠，避免路径长度不同导致边框宽度漂移；文本产物的 `artifacts.txt` 记录归一化后的字节数；
- 重定向输出固定 160 列宽，快照比较时剥离 ANSI 控制码并统一换行为 LF（参考文件由 `.gitattributes` 固定 LF），避免 CI 终端宽度、样式与 Windows 检出换行差异造成误报。

自动校验（CI 已接入，位于 `Test` 之后）：

```powershell
pwsh -NoProfile -File build\capture-m0-baseline.ps1 -Verify
```

校验模式把本次采集写到临时目录，与 `docs/baseline/cli` 逐文件比对，任一文件缺失/多出/内容不一致即非零退出并打印差异。

刷新方式：

```powershell
dotnet build ArchivePasswordTestTool.sln -c Release
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~FormatDetectionTests"
pwsh -File build\capture-m0-baseline.ps1
pwsh -NoProfile -File build\capture-m0-baseline.ps1 -Verify
git diff -- docs/baseline
```

> 快照是 CI 行为契约门禁；若确属预期的行为变更（如 P0 安全策略调整），应与代码改动一起审阅并提交基线更新。golden fixtures 哈希仍只作参考快照，不参与门禁。

## 5. 轻量性能烟测

- 脚本：`build/measure-perf-smoke.ps1`（Release 构建 + 已生成 TestData；每个场景预热 1 次，测量 5 次，取中位数与峰值工作集最大采样值）。
- 当前参考记录：`docs/baseline/perf-smoke.json`（2026-12-21，16 逻辑核）：

| 场景 | 中位耗时 | 峰值工作集 |
| --- | ---: | ---: |
| `hit_wordlist` | 283.8 ms | 43.2 MB |
| `miss_wordlist` | 322.0 ms | 45.0 MB |
| `scan` | 182.7 ms | 36.3 MB |

- 这是非 CI 门禁的参考基线，耗时受机器负载影响；用于 M2–M4 结构性重构前后对比，明显退化时再排查。刷新命令：

```powershell
dotnet build ArchivePasswordTestTool.sln -c Release
pwsh -NoProfile -File build\measure-perf-smoke.ps1 -OutFile docs\baseline\perf-smoke.json
```

## 6. 独立低负载基准（M5）

- 脚本与说明：`build/benchmark.ps1`、`docs/BENCHMARK.md`（手动运行，非 CI 门禁；默认 `APTT_PARALLELISM=1` + `APTT_GPU=0`，低负载）。
- 当前参考记录：`docs/baseline/benchmark.json`（2026-12-21，16 逻辑核，`Runs=3`、`Warmup=1`、`CandidateCount=200`）：

| 场景 | 中位耗时 | P95 | 峰值工作集 |
| --- | ---: | ---: | ---: |
| `hit_wordlist` | 256.8 ms | 257.7 ms | 41.6 MB |
| `miss_wordlist` | 303.7 ms | 310.6 ms | 43.0 MB |
| `miss_synthetic`（200 条） | 2558.1 ms | 2565.8 ms | 46.9 MB |
| `scan` | 169.2 ms | 170.1 ms | 35.9 MB |

- 刷新命令：

```powershell
dotnet build ArchivePasswordTestTool.sln -c Release
pwsh -NoProfile -File build\benchmark.ps1 -OutFile docs\baseline\benchmark.json
```
