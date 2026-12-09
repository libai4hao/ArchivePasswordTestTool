# ArchivePasswordTestTool

利用 7-Zip（7z.dll）对加密压缩包进行密码测试的工具，从密码字典中批量尝试密码，支持多线程并行测试与快速测试（优先测试最小的加密文件以加快验证速度）。

> 文档入口：[使用手册](docs/USER_GUIDE.md) · [构建教程](docs/BUILD.md) · [开发文档](docs/DEVELOPMENT.md)

## 功能特性

- 支持格式：7z、Zip、RAR（RAR4 / RAR5）
- 支持分卷压缩包：`xxx.7z.001`、`xxx.zip.001`、`xxx.part1.rar`（测试时传入第一分卷）
- 支持自解压格式（SFX）：exe 封装的压缩包，自动在 PE stub 之后定位压缩数据
- 支持 header 加密压缩包（如 7z `-mhe=on`、RAR `-hp` 密码模式）
- **多个密码字典按顺序合并测试**：`-D` 可重复，前一个字典的密码优先测试，跨文件自动去重
- **批量处理**：`-F` 可重复，既可传多个压缩包，也可传文件夹（递归扫描，只收 7z/zip/rar/SFX/分卷首卷）
- **交互式下一轮**：无参数启动时，处理完成后可继续选择新的压缩包，沿用上一轮字典
- **可选 GPU 加速（AMD/OpenCL）**：header 加密 7z 与 WinZip AES ZIP 可交给同目录的 hashcat 计算；
  候选密码仍由 7z.dll 最终确认，`-NoGpu` 可强制回退 CPU
- **自带 7-Zip 引擎**：下载单个 exe 即可使用，无需预装 7-Zip（也可用系统已安装的版本或 `-lib` 指定）
- 自动查找系统中已安装的 7-Zip，也可手动指定 7z.dll 路径；三者全无时给出官方下载引导（可选一键打开浏览器）
- 界面语言按系统自动切换：English / 简体中文 / 日本語 / Français / Русский
- **窗口标题反映真实进度**：`ArchivePasswordTestTool v2.3.0 · 测试密码 42%`，切到别的窗口也能从任务栏看出跑到哪了；结束时停在「已找到密码 / 未找到密码」。从终端启动时，退出后会把标题还给 shell，不留痕迹
- 程序图标由 `build/AppIcon.svg` 在构建期用 [resvg](https://github.com/linebender/resvg) 栅格化成多分辨率透明 ICO（16/20/24/32/40/48/64/256），不随源码存放二进制图标；图标源是标准 SVG，可随意使用渐变、贝塞尔曲线、transform 等特性

## 使用方法

```text
ArchivePasswordTestTool.exe -D <字典文件> [-D <字典文件> ...] -F <压缩包或文件夹> [-F ...]
```

| 参数 | 说明 |
|------|------|
| `-D` | 密码字典文件路径，可重复；按出现顺序合并并去重；带参数启动时必填（无参数启动走交互引导），每行一个密码 |
| `-F` | 要测试的压缩包路径或文件夹，可重复；分卷包请传入第一个分卷 |
| `-lib` | 可选，指定 7z.dll 路径，默认自动查找已安装的 7-Zip |
| `-Api` | 可选，覆盖在线密码共享服务地址（默认 `OnlineService.DefaultServiceUrl`） |
| `-NoQuery` | 关闭"测试前按哈希请求在线共享密码"（默认开启） |
| `-NoReport` | 关闭"找到密码后自动回传"（默认开启） |
| `-NoGpu` | 禁用 GPU/hashcat 加速（等价于 `APTT_GPU=0`） |

传入文件夹时递归扫描：只处理扩展名在白名单（`.7z/.zip/.rar/.exe/.001`）且文件签名确认为压缩包的文件；
分卷只取 `.001`，跳过 `.002` 及以后、隐藏/系统文件与无法访问的目录。跳过数量会在开始前提示。

无任何参数直接启动（如双击 exe）时进入交互引导：可一次把多个密码本与压缩包/文件夹拖入窗口，
每个列表直接按 Enter（空输入）结束；拖放后控制台窗口自动回到前台，无需再手动点击窗口。
处理完成后会询问是否继续下一轮（沿用上一轮字典，只重新选择压缩包）。带参启动则完全按参数行事，
跑完直接退出（缺失必需参数报错退出）。
双击启动出现错误时（如未安装 7-Zip），窗口会等待按键确认后才关闭，并给出 7-Zip 下载页引导；从终端运行则直接退出不等待。

## GPU 加速（可选）

GPU 加速通过外部的 **hashcat 6.2.6+（OpenCL）** 完成，程序本身不内置密码学内核。
把 hashcat 的 Windows 发行包（至少包含 `hashcat.exe`、`OpenCL\`、`modules\`、`hashcat.hcstat2`）
放到**程序目录**：可以直接放在 exe 同目录，也可以整个解压成一级子目录（例如 `hashcat-8.0.0\`）。
使用 7z 加速时，再把 `7z2hashcat64-2.0.exe` 放到同一位置。程序只在程序目录及其一级子目录查找，
不搜索 PATH 或注册表。**版本口径：6.2.6 起可用，7z 大字典场景推荐 8.0.0 及以上**——程序会自动适配
8.0.0 的参数变化（移除 `--stdin`、`--quiet` 不再抑制状态屏）；hashcat 11600 在大字典下
编码零长度 salt 的 7z 哈希时可能崩溃或挂起（6.2.6 / 7.1.2 实测），
本工具使用 `--quiet` + `--potfile-disable` + `--status-timer` 并设置无进展看门狗，
失败时打印原因并回退 CPU。

| 项目 | 说明 |
|------|------|
| 支持格式 | **header 加密 7z**（`-mhe=on`，头部压缩方式 0/1/2/7 均可）、**WinZip AES ZIP**（AES-128/192/256） |
| 不支持 | 普通 7z（仅文件数据加密）、ZipCrypto ZIP、RAR4/RAR5、分卷 7z → 自动使用 CPU |
| 启用条件 | hashcat 可用 + GPU 设备可用 + 字典规模达到阈值（7z ≥ 25,000 行、ZIP AES ≥ 500,000 行，`APTT_GPU_MIN` 可统一覆盖） |
| 结果确认 | hashcat 给出的候选仍逐条交给 7z.dll 实际验证，不会直接采信 |
| 临时文件 | hash/outfile 位于独立临时目录，结束后删除；不使用 potfile |

```text
# 把 hashcat 解压到程序目录（或一级子目录）后直接运行，加速方式会显示在信息面板
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z

# 强制使用 CPU
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z -NoGpu

# 小字典也启用 GPU（调试/测试用；小字典通常比 CPU 更慢）
set APTT_GPU_MIN=0
```

首次启用时 hashcat 需要初始化 OpenCL 并编译内核，通常有 **10–15 秒**固定开销，因此小字典默认仍走 CPU；
字典低于阈值时程序会明确提示（而不是静默显示 CPU），需要强制启用可设 `APTT_GPU_MIN=0`。
hashcat、7z2hashcat 均不随本程序分发；请从官方渠道获取（hashcat.net / GitHub），
部分杀软会对压缩包破解工具误报，请自行确认来源。GPU 不可用、工具缺失或 hashcat 报错时，
程序会打印原因并自动回退 CPU，结果与 CPU 模式一致。

## 在线密码共享

数据模型：**一个压缩包哈希对应一个密码**。计算完压缩包哈希后会立即向在线服务查询该哈希的共享密码，
命中则优先测试；找到密码后自动回传供他人共享。两个功能默认开启、尽力而为
（网络失败只提示不阻断），可用 `-NoQuery` / `-NoReport` 分别关闭。

示例：

```text
ArchivePasswordTestTool.exe -D dict.txt -F secret.7z
ArchivePasswordTestTool.exe -D dict.txt -F split.7z.001
ArchivePasswordTestTool.exe -D dict.txt -F installer.exe -lib "C:\Program Files\7-Zip\7z.dll"

# 多个字典 + 多个压缩包/文件夹
ArchivePasswordTestTool.exe -D common.txt -D company.txt -F a.7z -F D:\archives -F b.zip
```

测试完成时间与结果会直接输出；正式版还会询问是否保存测试结果文件（`<压缩包名>[results].txt`）。
批量模式在开始前统一询问一次，之后逐包写出结果文件；批量结束输出汇总表。

字典编码自动识别：UTF-8、UTF-16（有 BOM）以及 GBK/ANSI（简中 Windows 记事本另存的默认编码）都能正确读取，无需手动转码。

## 环境变量

| 变量 | 说明 |
|------|------|
| `APTT_PARALLELISM` | 限制并行度（进程内线程数/工作进程数共用的总并发上限），设为 `1` 表示单线程执行 |
| `APTT_WORKERS` | 指定 7z 测密的工作进程数（默认 = 逻辑核心数，取值 1 时退回进程内线程模式） |
| `APTT_TRACE` | 设为 `1` 时将 COM 回调跟踪日志输出到 stderr，用于问题诊断 |
| `APTT_FORCE_EMBEDDED_7Z` | 设为 `1` 时跳过系统已安装的 7-Zip，强制用内置的 `7z.dll`（系统那份版本过旧/损坏时可用） |
| `APTT_GPU` | 设为 `0` 时禁用 GPU 加速（等同 `-NoGpu`）；其他值/未设置时自动探测 |
| `APTT_GPU_MIN` | 统一覆盖 GPU 启用的字典行数阈值（默认 7z `25000`、ZIP AES `500000`）；设为 `0` 可强制小字典也走 GPU |
| `APTT_NO_UPGRADE_CHECK` | 设为 `1` 时跳过启动时的后台更新检查（离线/内网环境用） |

更新检查在后台异步进行（每小时最多请求一次，同一版本只提示一次），仅当有新版本时才提示，不阻塞测密。发现新版本时会自动下载到程序目录，**下次启动自动完成替换并重启**，无需手动覆盖；下载失败（目录只读、断网等）只提示不重试阻塞，下个周期自动重试。自动替换只发生在「更新信息经标准 TLS 校验 + 资产带 sha256 摘要」时；若只能经规避嗅探的通道（无法验证来源）发现新版本，则只提示并给出发布页，由用户手动下载。配置（含检查时间戳与已提示版本）保存在 `%LOCALAPPDATA%\ArchivePasswordTestTool\config.json`，不会写入程序目录。

## 性能

测密会自动选择并行方式，无需配置：

- **7z + 大字典**：自动启动多个工作进程绕开 7z.dll 内部的密钥派生全局锁，吞吐随进程数接近线性
  （实测 20 进程约 1300 个/秒）
- **RAR / Zip**：进程内多线程即可线性扩展
- 工具允许多开，各实例独立测试互不干扰

原理、实测数据与已知取舍见[开发文档](docs/DEVELOPMENT.md#多进程测密仅-7z)。

## 运行要求

- Windows x64 与 .NET 10 运行时（单文件发布 / Native AOT 已内置）
- 兼容未打全累积更新的旧版 Windows 10 / 11（宿主不启用 CET 影子栈，避免 .NET 10 启动自检直接退出）
- **不要求预装 7-Zip**：程序自带 7-Zip 官方 `7z.dll`（构建时内嵌，首次运行解压到
  `%LOCALAPPDATA%\ArchivePasswordTestTool\native`）。若系统已安装 7-Zip，优先用系统那份；
  也可用 `-lib` 指定自己的 `7z.dll`
- 若程序目录存在 `ArchivePasswordTestToolGUI.exe`，启动命令行版时会自动拉起 GUI

## 构建与发布

完整的构建/打包/GPU 工具放置步骤见 [构建教程](docs/BUILD.md)。

```text
dotnet build -c Release

# Native AOT + UPX（约 4.2 MB）—— **对外发布用的就是这个**
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64-aot.pubxml

# 单文件 + 裁剪（约 13.3 MB，兼容形态，CI 仍会构建验证）
dotnet publish ArchivePasswordTestTool\ArchivePasswordTestTool.csproj -c Release `
  -p:PublishProfile=Properties\PublishProfiles\win-x64.pubxml
```

命令里显式写了 csproj：`-p:PublishProfile` 的路径是相对**项目目录**解析的，在仓库根不指定项目
就会发布整个解决方案，那个配置文件在测试项目里并不存在（会报 NETSDK1198 警告）。
测试项目已设 `IsPublishable=false`，所以即使从根目录发布也只会产出主程序。

两种形态都只产出一个 `ArchivePasswordTestTool.exe`，免安装 .NET、免装 7-Zip，自更新替换单文件。
**Release 只挂 AOT 那一个 exe**（体积与启动都更优；且 `Upgrade` 取「第一个 exe 资产」，
挂两个会让自更新在两种形态间不确定地切换）。
AOT 需本机装有 MSVC 链接器（Visual Studio「使用 C++ 的桌面开发」）。

**7z.dll 自动内嵌**：首次构建会从 7-Zip 官方 GitHub 发布点（`github.com/ip7z/7zip`，即
7-zip.org 下载页指向的仓库）取最新版，缓存到 `tools\7zip\` 并编进程序集。缺网也能构建
（只是不内嵌，运行时回退到「需自行安装 7-Zip」）。固定版本用 `-p:SevenZipVersion=26.05`，
关闭内嵌用 `-p:EnableEmbeddedSevenZip=false`；CI 与发布额外传 `-p:RequireEmbeddedSevenZip=true`
让「拿不到 dll」变成构建失败，而不是静默产出不自包含的包。

**UPX 默认开启**：把 UPX 发行包里的 `upx.exe` 放到 `tools\upx\` 即可（或用 `-p:UpxPath=...`），
之后每次 AOT 发布都会自动压缩；没放则打警告并跳过（产物约 11.3 MB 未压缩）。
`-p:EnableUpx=false` 可显式关闭。

**程序图标需要 resvg**：`build\AppIcon.svg` 由 [resvg](https://github.com/linebender/resvg)
渲染成各尺寸 PNG 再打包成 ICO。首次构建会自动下载 win-x64 版并缓存到 `tools\resvg\`
（约 4.3 MB 的单个静态可执行文件，无运行库依赖）。资产地址优先通过 `gh api` 读取发布里
**真实的资产列表**再按平台挑（上游改过命名，猜文件名不可靠）；装了 [GitHub CLI](https://cli.github.com/)
并已登录即自动走这条路，否则回退到「跟随 latest 重定向 + 候选文件名」，两者都能构建成功。
与 UPX / 7z.dll 不同，**resvg 缺失会让构建失败**——图标是产物的一部分，不能降级。
离线环境可手工把 `resvg.exe` 放进 `tools\resvg\`，或用 `-p:ResvgPath=...` 指定；
固定版本用 `-p:ResvgVersion=0.49.0`（带不带 `v` 前缀都行）。

构建选项、体积/启动实测数据与取舍见[开发文档](docs/DEVELOPMENT.md#构建与发布)。

## 开发

架构说明、测试、多语言资源约定、CI 与发布流程：
见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

```text
dotnet test
```

## 许可证

见 [LICENSE](LICENSE)。
