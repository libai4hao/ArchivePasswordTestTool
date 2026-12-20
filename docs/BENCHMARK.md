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