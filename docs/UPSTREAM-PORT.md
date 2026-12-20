# 上游同步与版本策略（UPSTREAM-PORT）

本仓库是 `dawn-lc/ArchivePasswordTestTool` 的 fork（`libai4hao/ArchivePasswordTestTool`），自 2.7.0 起独立演进，不 `git merge` 上游历史，按层选择性移植上游能力与修复。

## 基线

| 项 | 值 |
|---|---|
| fork 基线 | `master` = `6d52fe1`（`2.7.0-Release` + 4 个文档提交，2026-12-11） |
| 本轮上游基线 | `dawn-lc/ArchivePasswordTestTool` `master` = `1c1be13`（`2.11.0-Release`，2026-12-10） |
| 共同分叉点 | `d2fdde0` |
| 本轮目标版本 | `2.12.0-Release` |

## 版本号与 tag 规则

1. **fork 版本号必须 ≥ 同期上游**，且保持三段纯数字 `x.y.z`（发布工作流的硬校验与 `Upgrade.IsNewerVersion` 都依赖三段数字）。
2. **不与上游共用同名 tag**。历史上 `2.5.0-Release`、`2.6.0-Release`、`2.6.1-Release`、`2.7.0-Release` 四个 tag 在两端指向不同提交，已保留 fork 指向不做改动；今后 fork 的 tag 必须高于同期上游（下一版 `2.12.0-Release`）。
3. 发布 tag 必须是 annotated tag（`git tag -a`）。

## 上游同步流程

```powershell
# 首次：远端禁用标签自动跟进，避免同名 tag 冲突
git remote add upstream https://github.com/dawn-lc/ArchivePasswordTestTool.git
git config remote.upstream.tagOpt --no-tags

# 每次同步：只拉分支头，不拉标签
git fetch upstream
git log --oneline refs/remotes/upstream/master -20
```

- `git fetch upstream` 之后只通过 `refs/remotes/upstream/master` 读取上游，严禁 `git merge`。
- 如需临时查看文件：`git show refs/remotes/upstream/master:<path>`，或 `git archive refs/remotes/upstream/master | tar -x -C <临时目录>`。
- 改动前先 `git fetch --prune origin && git pull --ff-only origin master`，确认工作区干净再开工。

## 已移植清单（2.12.0）

| 批次 | 内容 | 状态 |
|---|---|---|
| P0 | 远端/tag 治理与本文档 | 完成 |
| P1a | hashcat 导出层（8 模式）与解析补齐 | 进行中 |
| P1b | GitHub 网络层 + 安装器 + 定位/版本 + 准备 + 运行器 + `HashcatBackend` | 进行中 |
| P1c | 接入阶梯/参数/UI/自检 + 本地化 + 退役旧 `Acceleration` 会话 | 进行中 |
| P1d | 慢速耗时预估 | 进行中 |
| P2 | 上游 2.11 修复核销、测试依赖与 workflow actions 升级 | 进行中 |
| P3 | 文档、发布 2.12.0-Release | 进行中 |

## 上游 2.11 修复核销表

见本文件末尾「核销表」小节（实施 P2 时逐项标注「已有 / 已补 / 不适用」与对应测试）。

## 明确不移植

- 上游 `Services/` 的子目录大重构（`Archive/ Dictionary/ Online/ Update/` 布局）。
- 上游 CI 的 C# 化（`build/ci/CiTasks.cs`）；本仓库保留 `ci.yml` / `release.yml` / `build/verify-workflows.py`。
- 上游 4 GiB PoW 与在线共享协议改动：`Proof/*` 保持不变。
- 规则/内置库/日期/PIN/增量候选的 GPU 攻击（本版仅 wordlist 与 mask 走 hashcat）。