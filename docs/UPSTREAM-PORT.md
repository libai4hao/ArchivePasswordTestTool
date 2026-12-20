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
| P1a | hashcat 导出层（8 模式）与解析补齐 | 完成 |
| P1b | GitHub 网络层 + 安装器 + 定位/版本 + 准备 + 运行器 + `HashcatBackend` | 完成 |
| P1c | 接入阶梯/参数/UI/自检 + 本地化 + 退役旧 `Acceleration` 会话 | 完成 |
| P1d | 慢速耗时预估（`CostEstimate` + `FailurePathBytes/FailureRequiresFullDecode` 预警） | 完成 |
| P2 | 上游 2.11 修复核销、测试依赖与 workflow actions 升级 | 完成 |
| P3 | 文档、发布 2.12.0-Release | 完成 |

## 上游 2.11 修复核销表

| 上游 2.11 修复/能力 | 本仓库状态 | 证据/测试 |
|---|---|---|
| hashcat 8 模式导出（7z/RAR4/RAR5/ZipCrypto/WinZipAES/分卷） | 已补 | `Hashcat/Export/*`；`HashcatExportTests` / `Rar4HashExportTests` / `ZipHashExportTests` / `Rar4HeaderEncryptionTests` / `ZipPasswordEncodingTests` |
| hashcat 自动下载安装（GitHub release + 校验模式） | 已补（仅显式许可/交互同意） | `Hashcat/Install/*`、`Services/GitHub*.cs`、`AssetDownloader`、`RedirectPolicy`；`GitHubAccessTests`、`HashcatInstallTests`（受 `APTT_HASHCAT` 门控） |
| hashcat 版本定位与 8 模式完整性校验 | 已补（fork 增强：≥8.1.0 门槛 + 可见报错） | `HashcatInstallLocator`；`HashcatInstallLocatorTests`、`HashcatInvariantTests.F6` |
| hashcat 掩码 `-a 3` + 自定义字符集 | 已补（fork 增强：透传 `-Charset1..4`） | `HashcatPreparation.TryPrepareMask`、`HashcatRunner.BuildArguments`；`HashcatBackendTests.MaskArgumentsUseAttack3AndCustomCharsets` |
| Advisor 显卡探测与交互提议 | 已补（fork 增强：已装可用不弹、重定向/CI 不下载、仅无安装时一次默认 N） | `HashcatAdvisor` / `HashcatDeviceProbe` / `HashcatAdvisorTests`、`HashcatInvariantTests.F1/F5/F7` |
| 慢速完整解码耗时预警 | 已补 | `Services/CostEstimate.cs`、`ArchiveInfo.FailurePathBytes/FailureRequiresFullDecode`、`Ui.WarnSlowFullDecodeIfNeeded`；`CostEstimateTests` |
| 多条目加密判定 / 摘要旁车 / `APTT_WORKERS` 截断 / 格式检测缓存 / 瞬时占用重试 / UI 50ms 节流 | fork 早已有对等实现 | fork 既有 `EndToEndTests`、`InvariantTests`、`ArchiveTruncationTests` 等（全量测试通过） |
| 截断/分卷回归用例 | 已补分卷流 4 例；RAR/ZIP/7z 截断由 fork 既有 `ArchiveTruncationTests`、`RarTruncationTests`、`ZipTruncationTests` 覆盖 | `MultiVolumeStreamTests`、`ArchiveTruncationTests`、`RarTruncationTests`、`ZipTruncationTests` |
| 测试依赖升级（Test.Sdk 18.13.0 / xunit 2.9.3 / runner 4.0.2） | 已补 | `ArchivePasswordTestTool.Tests.csproj` |
| workflow actions 升级（node24，无 Node20 警告） | 已补 | `ci.yml`/`release.yml`：`checkout@v7`、`setup-dotnet@v6`、`cache@v6`、`upload-artifact@v7` |
| 繁中回退规则（zh 前缀 → zh-CN） | 已补 | `Properties/EmbeddedResourceManager.cs`；`HashcatInvariantTests.ChineseLocaleVariantsFallBackToZhCn` |
| 上游独有 Hashcat 资源键 19 个 + 硬编码中文消息 | 已补（另新增 17 个后端消息键 + SlowFullDecodeWarning，5 语言） | 5 份 `Resources*.resx` + `Resources.Designer.cs`；`LocalizationTests` |

## 明确不移植

- 上游 `Services/` 的子目录大重构（`Archive/ Dictionary/ Online/ Update/` 布局）。
- 上游 CI 的 C# 化（`build/ci/CiTasks.cs`）；本仓库保留 `ci.yml` / `release.yml` / `build/verify-workflows.py`。
- 上游 4 GiB PoW 与在线共享协议改动：`Proof/*` 保持不变。
- 规则/内置库/日期/PIN/增量候选的 GPU 攻击（本版仅 wordlist 与 mask 走 hashcat）。