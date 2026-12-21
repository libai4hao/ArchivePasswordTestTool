# 构建与打包教程

面向需要从源码构建、发布单文件 exe 并放入 GPU 工具的维护者。
日常使用见 [使用手册](USER_GUIDE.md)，架构与取舍见 [开发文档](DEVELOPMENT.md)。

## 1. 前置条件

| 项目 | 要求 |
|------|------|
| 操作系统 | Windows 10 / 11 x64（项目依赖 COM 互操作与 Win32 API） |
| .NET SDK | 由仓库根 `global.json` 固定：10.0.405（实测；`rollForward: latestFeature` 允许更高 10.0.x 功能带） |
| C++ 链接器 | 仅 Native AOT 需要：Visual Studio「使用 C++ 的桌面开发」+ Windows SDK |
| 7-Zip | 仅生成测试样本需要；程序运行自带内嵌 `7z.dll` |
| 网络（可选） | 首次构建自动下载 `7z.dll`、resvg、UPX；离线可用缓存或参数关闭 |

```text
dotnet --info
```

## 2. 快速构建

```text
dotnet build -c Release
```

产物：`ArchivePasswordTestTool\bin\Release\net10.0\ArchivePasswordTestTool.exe`。
这是普通 apphost，依赖本机 .NET 运行时；对外分发请用下面的发布形态。

## 3. 发布形态

### 3.1 Native AOT（对外发布，约 4.2 MB）

```text
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64-aot.pubxml -o dist\aot
```

- 必须显式写 csproj：`PublishProfile` 路径相对**项目目录**解析。
- 首次构建会按 `tools\manifest.json` 固定的版本下载并缓存 `tools\7zip\7z.dll`、`tools\resvg\resvg.exe`、`tools\upx\upx.exe`（版本与 SHA-256 摘要单一真相源，本地与 CI/Release 共用）。
- 产物只有一个 `dist\aot\ArchivePasswordTestTool.exe`，免安装 .NET。

### 3.2 单文件 + 裁剪（兼容形态）

```text
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64.pubxml -o dist\single
```

单文件形态不能用 UPX（bundle 布局会被破坏），体积约 13 MB。

### 3.3 AOT 常见错误：找不到 vswhere.exe

```text
vswhere.exe 不是内部或外部命令
error MSB3073: ... link.exe
```

ILCompiler 通过 `vswhere` 定位 MSVC。若 VS 安装器目录不在 PATH，先在当前终端补上再发布：

```text
set "PATH=%PATH%;C:\Program Files (x86)\Microsoft Visual Studio\Installer"
dotnet publish ... -p:PublishProfile=Properties\PublishProfiles\win-x64-aot.pubxml -o dist\aot
```

Git Bash 等价写法：

```bash
export PATH="/c/Program Files (x86)/Microsoft Visual Studio/Installer:$PATH"
```

仍失败时确认已安装「使用 C++ 的桌面开发」与 Windows SDK（`C:\Program Files (x86)\Windows Kits\10\Lib\...`）。

## 4. GPU 工具（可选，hashcat ≥ 8.1.0）

2.12 起 hashcat 后端内置 8 种模式导出器，**不再需要 7z2hashcat**；运行要求 **hashcat ≥ 8.1.0**。
三种获取方式：

1. 交互式运行默认自动路径时，若本机无可用 hashcat、检测到显卡且终端非重定向，会弹一次下载提议（默认 N）；同意后自动下载到 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\` 并校验模式。
2. 显式 `-UseHashcat`：允许自动下载并使用（缓存同上；`APTT_HASHCAT_CACHE` 可覆盖缓存根目录；`APTT_GITHUB_TOKEN`/`GITHUB_TOKEN` 可选）。
3. 手动摆放：把 hashcat 8.1.0+ 发行包放到程序目录或一级子目录（需含 `hashcat.exe`、`OpenCL\`、`modules\` 且 8 个模式模块齐全）：

```text
ArchivePasswordTestTool.exe
hashcat-8.1.0\
  hashcat.exe
  OpenCL\ modules\ bridges\ hashcat.hcstat2
```

程序只查自动缓存根目录、程序目录及其一级子目录，不搜索 PATH/注册表；旧版 6.x/7.x/8.0 会在 `-Check` 与运行时明确报「版本过旧」后回退 CPU。
用 `-Check` 可确认程序是否认到 hashcat 与版本。
## 5. 测试

```text
dotnet test ArchivePasswordTestTool.Tests\ArchivePasswordTestTool.Tests.csproj -c Debug
dotnet test tools\ProofServer.Tests\ProofServer.Tests.csproj -c Debug
```

依赖已由 `packages.lock.json` 锁定：首次还原或改了 csproj 后执行 `dotnet restore ArchivePasswordTestTool.sln --force-evaluate` 更新锁文件并提交；CI 用 `--locked-mode` 校验锁文件不漂移（本地也可加 `--locked-mode` 自查）。

- 样本由 `TestDataFixture` 幂等生成到 `TestData/`（不入库）；需要 7-Zip CLI 生成样本。
- RAR 用例不再需要 WinRAR：样本由 `Infrastructure/Rar5ArchiveWriter` 纯托管合成（固定盐/IV，字节可复现），CI 上同样执行。
- GPU 标定用例受 `APTT_HASHCAT` 门控（指向 hashcat ≥ 8.1.0 的 exe），CI 无 hashcat 时自动跳过；其余 hashcat 逻辑/导出/定位/参数测试离线运行。
- 当前基线（2.12.3，2026-12-21 本机 Release）：主测试 **1241 总数 / 1220 通过 / 21 跳过 / 0 失败**（2m30s），`tools/ProofServer.Tests` **27/27 通过**。历史沿革：2.12.2 为 1215 总数 / 1194 通过 / 21 跳过（M1 后 + 格式探测尾部越界修复 + M1.5 架构/失败分类契约 + M2 StagePipeline/CandidateExecutionService 拆分 + M3 协议/模块边界 + M4 选项优先级表 + SevenZipHeaderReader golden corpus/拆分 + 架构守卫扩展（Core `Ui.`、基础设施反向依赖、Cli 业务类型）+ M7 执行层拆分（Core/ExecutionRouter + Services/Execution/*，ExecutionRouterTests 30 例）+ M8 格式能力表（Core/FormatCapabilities 收敛格式能力分支，FormatCapabilitiesTests 5 例）+ M9 配置口径收敛（Configuration/AppEnvironment + ServiceEndpoints，ArchitectureTests 环境变量读取守卫 + ConfigurationTests 3 例）+ M10 可观测性与进程树（账本/RunLog 可选 runId 与 worker 异常计数、WorkerJobObject，WorkerJobObjectTests + 账本/日志/统计 7 例）+ M11 构建工具清单（tools/manifest.json 作为版本/SHA-256 单一真相源，workflow/action 去重，ToolsManifestTests 3 例）+ M12 资源上限口径收敛（Configuration/ResourceLimits 统一并发/GPU 预算策略，ResourceLimitsTests 20 例）+ M13 归档头解析鲁棒性（HeaderParsingRobustnessTests 5 例 + 修复 7z nextHeaderOffset/Size 加法溢出，Formats 解析器异常输入只返回失败）+ M14 正确性硬化（分卷缺失区间化与展示上限、TryCollectPaths fail-closed 身份、账本 schema 校验、GPU/CPU/快筛物理尝试数统一，共 +30 例）+ M15；2.12.3 新增 FastFilter 不确定结论语义与短载荷探针门槛、SafeExtraction 三态 fail-closed、账本 >200 目标节流、ProofServer 候选/票数模型与资源限制、`global.json`/`packages.lock.json`/CI locked-mode，主测试 +26 例（1241 总数）；2.12.3 ProofServer.Tests 为独立项目 27 例；Debug 与 Release 均同数字；2.12.1 发布基线为 938 通过 / 19 跳过，配置 `APTT_HASHCAT` 后为 952 通过 / 5 跳过，2.12.0-Release：hashcat 8 模式导出与后端、安装定位/版本门槛、CostEstimate 慢速预警、分卷流、2.11 核销；原 792/5 于 2026-12-11），含 7z/ZIP/RAR 三形态截断检测、前置杂数据与 SFX 的截断判定、ZIP64 结束记录越界、瞬时占用重试语义（`TransientRetry`）、`-SeparateArchive`、自更新退出时机与「发布页地址只采信认证通道 https `html_url`」、`-Json` 账本 / `-StrictExitCodes` / `-Check`、`-DictOrder`（含命中率历史）/ `-D` 目录 / `-Exclude`/`-Ext`/`-FileList` / `-Config` / `-Log` / `-Scan` / `-Resume` 断点续跑（含端到端两次真跑）、7z Copy / RAR4 / ZipCrypto 三档快筛（含多文件 store、部分加密不建探针、RAR4 大样本加速比）、GPU 掩码（`-Mask` 走 `-a 3`，CPU 与 GPU 两条路径都有用例）、PoW 算法层与材料提取、在线共享新契约、M15 解析器范围不变量与 4 个新增普通用例（含哈希进度 3 例与 ZIP 中央目录越界 1 例）+ 2 个新增重型基准；跳过的重型基准/真机用例分别用 `APTT_HEAVY_TESTS=1` / `APTT_HASHCAT=1` 手动跑。验证证据口径见 [`docs/VERIFICATION.md`](VERIFICATION.md)。
- 重型基准实测、golden fixtures SHA-256 清单与主要 CLI 场景行为快照见 [`docs/BASELINE.md`](BASELINE.md)；采集脚本为 `build/capture-m0-baseline.ps1`。

## 6. 发布检查清单

1. `dotnet test` 全绿。
2. AOT 产物存在且只有一个 exe：
   ```text
   dir dist\aot
   ```
3. 冒烟：用已知样本跑一次
   ```text
   dist\aot\ArchivePasswordTestTool.exe -D TestData\DictOK.txt -F TestData\SecretHeader.7z
   ```
4. GPU 冒烟（放入工具后）：
   ```text
   set APTT_GPU_MIN=0
   dist\aot\ArchivePasswordTestTool.exe -D TestData\DictOK.txt -F TestData\SecretHeader.7z
   ```
   面板应显示 `GPU · <显卡> · hashcat <版本>`，并找到密码。
5. 确认发布包只包含一个 exe（自更新按「第一个 exe 资产」选择）；GPU 工具不随包分发。

## 7. 常见问题

| 现象 | 原因 / 处理 |
|------|-------------|
| AOT 发布报 vswhere/link 错误 | 见 3.3；确认 MSVC + Windows SDK |
| `dotnet publish` 提示 NETSDK1198 | 未指定 csproj，`PublishProfile` 在测试项目不存在 |
| 产物没有图标 / 构建失败 | resvg 未缓存且无法下载，或下载内容未通过 `tools/manifest.json` 摘要校验；离线时把 `resvg.exe` 放到 `tools\resvg\` |
| 没有 UPX 压缩 | `tools\upx\upx.exe` 缺失或下载失败；重新联网构建（按清单固定版本 5.2.1 获取），或忽略（产物约 11 MB） |
| GPU 面板显示 CPU | 检查工具目录/版本/字典阈值；见 [使用手册](USER_GUIDE.md#8-gpu-加速) |
| GPU 跑一会回退 CPU | 看程序输出的原因；hashcat 版本过旧（需 ≥ 8.1.0）、模式不全或工具缺失 |


