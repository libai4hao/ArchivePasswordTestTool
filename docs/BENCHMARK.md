# 独立基准 Harness（M5）

`build/benchmark.ps1` 是独立于 CI 的手动性能基准工具，默认以**低负载档**运行，用于在重构前后做同机对比。它不修改任何生产运行配置，只通过环境变量限制本次子进程：

- `APTT_GPU=0`：禁用 GPU/hashcat
- `APTT_PARALLELISM=1`：总并发上限 1（多进程 worker 与快筛并行度都受其截断）
- `APTT_EXTRACT=0`、`-NoExtract`：不解压
- `-NoQuery`、`-NoReport`：不访问网络
- 脚本结束（含异常）恢复所有被覆盖的环境变量

## 快速开始

前置：先构建 Release 并生成 TestData 夹具：

```powershell
dotnet build ArchivePasswordTestTool.sln -c Release
# 若尚无 TestData：首次跑 dotnet test 会生成夹具
pwsh -NoProfile -File build/benchmark.ps1 -OutFile docs/baseline/benchmark.json
```

默认参数：`-Runs 3 -Warmup 1 -CandidateCount 200 -Parallelism 1`，整轮约十几秒至几十秒，远低于满载压力。

常用覆盖：

```powershell
# 提高样本数并降低并行度（更稳但更慢）
pwsh -NoProfile -File build/benchmark.ps1 -Runs 5 -CandidateCount 200 -Parallelism 1

# 指定已构建的 Release 可执行文件与输出路径
pwsh -NoProfile -File build/benchmark.ps1 -Exe <path> -OutFile <json>
```

脚本兼容 PowerShell 5.1 与 7+，文件按仓库约定保存为 UTF-8 with BOM。

## 场景

| 场景 | 命令要点 | 说明 |
| --- | --- | --- |
| `hit_wordlist` | `-D DictOK.txt -F Secret.7z` + 禁用 GPU/在线/解压 | 首个密码命中：启动 + 打开归档 + 命中确认 |
| `miss_wordlist` | `-D Dict7.txt -F Secret.7z` + 同上 | 7 条小字典穷举未命中 |
| `miss_synthetic` | 临时生成 N 条词典（默认 200 条）穷举未命中 | 附带端到端候选吞吐估算（含启动开销） |
| `scan` | `-Scan -F Secret.7z` | 只读扫描归档信息 |

每个场景先预热 `Warmup` 次，再测 `Runs` 次；记录 `medianMs`、`p95Ms`、`minMs`、`maxMs` 与轮询得到的峰值工作集 `peakWorkingSetMB`。`miss_synthetic` 额外记录 `candidateCount` 与 `endToEndCandidatesPerSecond`。

## 结果解释与边界

- **非 CI 门禁**：耗时受机器后台负载影响，CI 不跑此脚本；回归判断以同机同参数前后对比为准。
- 吞吐是**端到端估算**（包含进程启动、归档打开），不是纯密码核验循环速度；要看纯吞吐差异可增大 `-CandidateCount`（上限 100000，单线程下耗时线性增长，注意别在办公机长时间跑）。
- 改动执行策略或算法后，先跑 `build/measure-perf-smoke.ps1` 确认烟测不退化，再用本 harness 做多轮对比。
- 实测参考见 `docs/baseline/benchmark.json`（2026-12-21，M5 引入时本机低负载档记录）。
## M15-2 扩展性基准（账本重写 / 流式哈希）

`M15BenchmarkTests` 是手动重型基准（默认跳过，需 `APTT_HEAVY_TESTS=1`），用于给「账本是否引入 journal」「归档身份/字典内容摘要哈希是否需要缓存或并行」提供实测依据；只输出数据，不设墙钟阈值，也不进 CI。

运行方式：

```powershell
$env:APTT_HEAVY_TESTS = '1'
$env:APTT_BENCH_LEDGER_N = '100,1000,10000'   # 仅账本基准；省略默认 100,1000
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Release --nologo --filter "FullyQualifiedName~M15BenchmarkTests" --logger "console;verbosity=detailed"
```

2026-12-21 本机实测（Windows 桌面，Release，.NET 10；单次运行，仅作量级参考）：

| 账本目标数 | 总耗时 | 平均每目标 | 累计逻辑写入 | 最终账本大小 | 累计分配 | 峰值工作集 |
| --- | --- | --- | --- | --- | --- | --- |
| 100 | 214 ms | 2.143 ms | 6.26 MB | 123 KB | 16.4 MB | 86.6 MB |
| 1,000 | 3.435 s | 3.435 ms | 614 MB | 1.23 MB | 1,556 MB | 104 MB |
| 10,000 | 180.6 s | 18.059 ms | 61.35 GB | 12.27 MB | 154,865 MB | 397.8 MB |

256 MiB 文件的哈希吞吐：

| 路径 | 耗时 | 吞吐 |
| --- | --- | --- |
| `ResumeManifest.HashFileContent`（原始流式 SHA-256） | 174 ms | 1466.5 MiB/s |
| `ArchiveIdentity.TryCompute`（含长度/分卷信息与身份摘要） | 187 ms | 1362.6 MiB/s |
| `ResumePlan.ContentFingerprint`（字典/文件集合内容指纹） | 182 ms | 1403.5 MiB/s |

**2.12.3 节流后复测**（2026-12-21 本机 Release，`APTT_HEAVY_TESTS=1`、`APTT_BENCH_LEDGER_N=100,1000,10000`；`M15BenchmarkTests` 已按生产接线传 `expectedTargets` 并在末尾 `Flush()`；`writes` = 实际观察到文件被重写的次数，`bytesWritten` 只累计真实重写的文件长度）：

| 账本目标数 | 是否节流 | 实际写入次数 | 总耗时 | 平均每次写入 | 累计逻辑写入 | 最终账本大小 | 累计分配 | 峰值工作集 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 100 | 否（≤200） | 99 | 198 ms | 2.009 ms | 6.26 MB（6,261,179 B） | 123,295 B | 16.5 MB | 89.8 MB |
| 1,000 | 是（每 25 条/5 s） | 41 | 270 ms | 6.604 ms | 26.39 MB（26,387,638 B） | 1,226,746 B | 67.6 MB | 99.2 MB |
| 10,000 | 是（每 25 条/5 s） | 401 | 8.49 s | 21.174 ms | 2.47 GB（2,472,342,276 B） | 12,270,797 B | 6,304.1 MB | 390.2 MB |

对比节流前：1,000 目标 3.435 s → 270 ms（写入 1,000 → 41 次）；10,000 目标 180.6 s → 8.49 s（约 21×，写入 10,000 → 401 次，累计逻辑写入 61.35 GB → 2.47 GB）。100 目标未启用节流，耗时与写入量基本不变。节流后仍保持 \(O(N^2)\) 写入量级，但常数降到约 1/25；10,000 目标 6.3 GB 的分配主要来自每次重写仍需序列化当前全部目标的 JSON 快照。

本轮 256 MiB 哈希吞吐复测：原始流式 SHA-256 170 ms / 1500.6 MiB/s；`ArchiveIdentity.TryCompute` 186 ms / 1376.0 MiB/s；`ResumePlan.ContentFingerprint` 183 ms / 1398.7 MiB/s（与上表同量级）。

结论（M15-2 决策 + 2.12.3 复测）：

- **账本仍暂不重写为 JSONL journal**。100/1,000 目标的耗时与写入量可接受；10,000 目标在节流前呈近似 \(O(N^2)\) 退化（61.35 GB 累计逻辑写入、约 3 分钟），2.12.3 自动节流后同规模降到 8.49 s / 2.47 GB，已落回可接受量级。保持现有 JSON 快照格式以维持可读性、原子替换语义与账本兼容测试，不预先引入双写/回放复杂度。
- **2.12.3 起按目标数自动节流**（`LedgerWriter`）：`expectedTargets ≤ 200` 时保持「每完成一个目标整体重写一次」不变；`> 200` 时改为每 25 个目标或距上次落盘 ≥ 5 秒落盘一次，并在批次正常结束/扫描结束时 `Flush()`。代价是**异常中断最多丢最后不足 25 个目标的账本进度**（已写入的结果文件/日志不受影响，`-Resume` 重跑幂等）。`expectedTargets` 由 `BatchRunner` 以 `enumeration.Archives.Count` 传入，其他直接构造 `LedgerWriter` 的调用方保持旧语义。2.12.3 节流后 10,000 目标的实测为 8.49 s / 2.47 GB（见上表）。
- **触发再评估的阈值**：即使节流后，单批目标数常态超过 ~1,000 仍建议再评估；若 >5,000 目标成为常态或用户仍反馈保存慢/磁盘写入明显，则引入 JSONL journal + 周期性快照，并以新基准做前后对比。届时应保证旧快照账本可读、回放幂等（同一目标/阶段重复记录以最后一条为准）。
- **哈希无需缓存或并行化**：顺序流式 SHA-256 已达 ~1.4 GiB/s，1 GiB 归档约 0.7 秒，相对测密耗时可忽略；并行分块哈希会引入额外协调和顺序分卷语义风险，不值得。M15-3 只补交互终端进度显示，重定向输出保持不变。
