# ArchivePasswordTestTool

利用 7-Zip（7z.dll）对加密压缩包进行密码测试的工具，从密码字典中批量尝试密码，支持多线程并行测试与快速测试（优先测试最小的加密文件以加快验证速度）。

> 文档入口：[使用手册](docs/USER_GUIDE.md) · [构建教程](docs/BUILD.md) · [开发文档](docs/DEVELOPMENT.md) · [在线共享协议](docs/ONLINE-SHARE-PROOF.md)
## 功能特性

- **破解后自动解压**：找到密码后默认就地解压到 `<压缩包目录>/<压缩包名>/`，无需再手动解包；目标目录非空时停手保护，`-NoExtract` 关闭、`-Overwrite` 覆盖同名文件、`-X` 更换目录
- 支持格式：7z、Zip、RAR（RAR4 / RAR5）
- 支持分卷压缩包：`xxx.7z.001`、`xxx.zip.001`、`xxx.part1.rar`（测试时传入第一分卷）
- 支持自解压格式（SFX）：exe 封装的压缩包，自动在 PE stub 之后定位压缩数据
- 支持 header 加密压缩包（如 7z `-mhe=on`、RAR `-hp` 密码模式）
- **夹带数据与截断不再误判**：归档前面拼了别的数据、或本身是 SFX 自解压也能直接测密（前 64MB 扫描定位真实起点），需要时用 `-SeparateArchive` 把归档本体单独拷出；7z / ZIP / RAR 被截断或尾卷缺失时明确报「归档不完整」并 exit 1（含前置杂数据与 SFX 的包），而不是跑完说「未找到密码」
- **多个密码字典按顺序合并测试**：`-D` 可重复，前一个字典的密码优先测试，跨文件自动去重
- **批量处理**：`-F` 可重复，既可传多个压缩包，也可传文件夹（递归扫描，只收 7z/zip/rar/SFX/分卷首卷）
- **交互式下一轮**：无参数启动时，处理完成后可继续选择新的压缩包，沿用上一轮字典
- **自动化友好**：`-Json <路径>` 输出结构化账本（逐包状态、探测快照、阶段明细、耗时，与 `[results].txt` 并存）；`-Resume` 按账本续跑（已找到的目标整包跳过、跑完的阶段不重跑）；`-StrictExitCodes` 把退出码细分为 0 全命中 / 1 部分 / 2 全未命中 / 3 错误；`-Check` 只检查运行环境、不测试任何包
- **无需字典也能猜**：`-p` 直给密码、`-Mask` 掩码、`-Range` 数字区间、`-Incremental` 增量爆破、`-Builtin` 内置常用库（common / common-zh / keyboard / all）
- **字典规则变换**：`-D dict.txt -Rules leet` 对词表逐词做 `lower/upper/capitalize/swapcase/leet/reverse` 变换；必须与 `-D` 同用（它变换的是词典，单独给出会直接报参数错误）
- **密码猜不中时自动升级（回退阶梯）**：字典跑完未命中时按 `quick / standard / deep` 档位依次尝试规则变体、内置库、日期、PIN、掩码与增量；未指定 `-Effort` 时按格式取默认档（ZipCrypto → standard；ZIP AES 字典 < 50 万行 → standard、≥ 50 万行 → quick；7z / RAR → quick），`-NoFallback` 可退回「只跑字典」
- **快速判错（7z Copy / RAR4 / ZipCrypto）**：对「错误密码必须解到文件尾才能被 CRC 否决」的形态，自己派生密钥、只解首块比对文件格式签名，把每候选的成本从「整个文件」降到「一次密钥派生 + 一块解密」；命中的候选再由 7-Zip 权威确认；签名否决整个字典时不再逐条完整解密，而是给出**不确定结论**（结果面板/汇总用黄色 `!` 标出「未找到（快筛按签名排除，未完整验证）」，账本 `inconclusive: true`、阶段状态 `exhaustedBySignature`）——扩展名与实际内容不符时可能漏判，`-FallbackFullDecode` 可强制复核，`APTT_NO_FAST_FILTER=1` 可整体关闭。7z 实测 256MB/301 条 9.9×（64MB 3.5×），RAR4 256MB 7.7×（64MB 2.1×），都随样本增大而上升；多文件 store 包（固实/非固实、明文头或 LZMA 编码头）同样适用，按子流顺序取具体文件；ZipCrypto 本仓约 1.1×（原因见开发文档的算式）
- **可选 GPU 加速（hashcat ≥ 8.1.0，AMD/OpenCL）**：内置 8 模式导出（7z / RAR4 / RAR5 / ZipCrypto / WinZip AES），
  `-Mask` 掩码直接在 GPU 内核里生成候选；
  候选密码仍由 7z.dll 最终确认；`-UseHashcat` 可显式启用（字典型阶段跳过快筛直接 GPU，无可用安装时允许自动下载），`-NoGpu` / `-NoHashcat` 可强制回退 CPU
- **自带 7-Zip 引擎**：下载单个 exe 即可使用，无需预装 7-Zip（也可用系统已安装的版本或 `-lib` 指定）
- 自动查找系统中已安装的 7-Zip，也可手动指定 7z.dll 路径；三者全无时给出官方下载引导（可选一键打开浏览器）
- 界面语言按系统自动切换：English / 简体中文 / 日本語 / Français / Русский
- **窗口标题反映真实进度**：`ArchivePasswordTestTool v2.7.0 · 测试密码 42%`（版本号取自程序集），切到别的窗口也能从任务栏看出跑到哪了；结束时停在「已找到密码 / 未找到密码」。从终端启动时，退出后会把标题还给 shell，不留痕迹
- **控制台显示适配**：启动时把代码页切到 UTF-8，并按实测字宽自动切换等宽字体（Consolas 等），避免中文 Windows 默认字体下 `± · ×` 被画成两格导致的面板折行与进度条错位；程序退出时把字体与代码页还原成启动前的样子
- 程序图标由 `build/AppIcon.svg` 在构建期用 [resvg](https://github.com/linebender/resvg) 栅格化成多分辨率透明 ICO（16/20/24/32/40/48/64/256），不随源码存放二进制图标；图标源是标准 SVG，可随意使用渐变、贝塞尔曲线、transform 等特性

## 使用方法

```text
ArchivePasswordTestTool.exe -D <字典文件或目录> [-D ...] -F <压缩包或文件夹> [-F ...]
ArchivePasswordTestTool.exe -D <字典> -FileList <清单.txt>
```

| 参数 | 说明 | 默认 |
|------|------|------|
| `-D` | 密码字典文件**或目录**，可重复；按出现顺序合并并去重，每行一个密码。目录递归收集 `*.txt`（按文件名排序）。给出 `-p`/`-Mask` 等候选生成参数时可省略（`-Rules` 除外，它必须有 `-D`） | 无 |
| `-F` | 要测试的压缩包路径或文件夹，可重复；分卷包请传入第一个分卷 | 无 |
| `-FileList` | 压缩包清单文件：一行一个路径，`#` 开头为注释，相对路径相对清单所在目录解析；可与 `-F` 同时使用 | 无 |
| `-lib` | 指定 7z.dll 路径 | 自动查找已安装 7-Zip → 内嵌版 |
| `-Api` | 覆盖在线密码共享服务地址（仅接受 `http://` / `https://`） | `ServiceEndpoints.DefaultOnlineServiceUrl` |
| `-OnlineLookup` | 显式开启「测试前查询在线共享密码」（只发送材料 id，不发送密码与归档内容） | 关闭 |
| `-ShareFoundPassword` | 显式开启「找到密码后回传」（会发送验证材料与**明文密码**；附带内存硬 PoW，约 33 s / 4 GiB） | 关闭 |
| `-NoQuery` / `-NoReport` | 显式关闭对应在线功能，优先于上面的开启开关（保留旧用法兼容） | — |
| `-RedactPasswords` | 落盘脱敏：结果文件、账本、运行日志、失败清单里的明文密码一律写 `<redacted>`（控制台仍显示密码） | 关闭（保持旧版明文落盘） |
| `-NoGpu` / `-NoHashcat` | 禁用 GPU/hashcat 加速（优先级高于 `-UseHashcat`） | 自动探测 |
| `-UseHashcat` | 显式启用 hashcat：字典型阶段跳过快筛直接 GPU（失败回退 CPU）；无可用安装时允许自动下载 | 关闭 |

传入文件夹时递归扫描：只处理扩展名在白名单（`.7z/.zip/.rar/.exe/.001`）且文件签名确认为压缩包的文件；
分卷只取首卷（`.000` / `.001`，或 `.part1.rar`），跳过其余分卷、隐藏/系统文件与无法访问的目录。跳过数量会在开始前提示。
`-Ext`（如 `-Ext 7z,zip`）替换这份白名单，`-Exclude`（如 `-Exclude *bak*`）按文件名排除；两者**只作用于文件夹扫描**，
用 `-F` / `-FileList` 点名的文件始终照跑——否则规则写错时用户只会看到「什么都没做」。

无任何参数直接启动（如双击 exe）时进入交互引导：可一次把多个密码本与压缩包/文件夹拖入窗口，
每个列表直接按 Enter（空输入）结束；拖放后控制台窗口自动回到前台，无需再手动点击窗口。
处理完成后会询问是否继续下一轮（沿用上一轮字典，只重新选择压缩包）。带参启动则完全按参数行事，
跑完直接退出（缺失必需参数报错退出）。
双击启动出现错误时（如未安装 7-Zip），窗口会等待按键确认后才关闭，并给出 7-Zip 下载页引导；从终端运行则直接退出不等待。

## 破解后自动解压

找到密码后**默认就地解压**到 `<压缩包目录>/<压缩包名>/`（分卷/SFX 自动剥序号与扩展名，如 `SecretSplit.7z.001` → `SecretSplit/`），单包、批量、交互式统一生效。

| 参数 | 说明 | 默认 |
|------|------|------|
| `-NoExtract` | 只报密码、不写盘（等价于 `APTT_EXTRACT=0`） | 解压开启 |
| `-X <目录>` | 指定解压根目录（各包仍在其下建 `<压缩包名>/` 子目录） | 压缩包所在目录 |
| `-Overwrite` | 目标目录非空时逐文件覆盖同名文件（不清空目录） | 非空即停手 |
| `-StrictMembers` | 成员路径非法时整包失败（默认跳过该成员继续） | 跳过非法成员 |
| `-ExtractMaxFiles <n>` | 解压文件数上限（超限整包失败并清理 staging） | 200000 |
| `-ExtractMaxTotalMB <n>` | 解压总字节上限（MB） | 204800（200 GiB） |
| `-ExtractMaxFileMB <n>` | 单文件大小上限（MB） | 51200（50 GiB） |
| `-SeparateArchive` | 把归档部分单独拷成 `<名称>[clean]<扩展名>`（「文件 5MB、包内只有 2MB」这类夹带数据）；分卷、终点不可知的格式、本来没有多余数据时明确跳过 | 关闭 |
| `-FallbackFullDecode` | 快筛按签名否决整个字典后，仍把字典完整解一遍（默认给出「未找到（快筛按签名排除，未完整验证）」的不确定结论；此开关防「扩展名与实际内容不符」造成的漏判，代价是整个字典的解密时间） | 关闭 |

护栏：拒绝绝对路径/盘符、`..` 段、ADS 冒号、保留设备名与尾点/尾空格；**解压先落到同级唯一 staging 目录**（新建不覆盖、逐层检查 junction/符号链接、句柄级复核落盘路径、拒绝链接成员、文件数/单文件/总字节/深度/路径长度上限），全部成功后再合并进目标目录，失败清理 staging 且目标目录保持原样；目标路径（含祖先）存在重解析点直接拒绝（属性查询除「不存在」外一律 fail-closed 视为不安全并拒绝，不当作普通目录放行）；磁盘空间不足时跳过解压。**解压失败不影响退出码**（仍按是否找到密码判定）。详见[使用手册](docs/USER_GUIDE.md#4-破解后自动解压)。

## 候选生成（无需字典）

不依赖 `-D` 也能现场产生候选密码，多个来源按给出顺序依次测试：

| 参数 | 说明 | 默认 |
|------|------|------|
| `-p <密码>` | 直接给定密码，可重复 | 无 |
| `-Mask <掩码>` | hashcat 风格掩码：`?l` 小写 `?u` 大写 `?d` 数字 `?h`/`?H` 十六进制 `?s` 符号 `?a` 全可打印(95) `?b` 全字节(255)，`?1`–`?4` 引用自定义字符集，`??` 字面问号 | 无 |
| `-Charset1..4 <字符>` | 掩码自定义字符集（对应 `?1`–`?4`） | 无 |
| `-Range <起> <止> [宽度] [步长]` | 数字区间，如 `-Range 0 9999 4` 生成 0000–9999 | 步长 1 |
| `-Incremental <最大长度>` | 增量爆破（1..最大长度，最大 12） | 无 |
| `-Charset <字符>` | 增量爆破字符集（顺序即产出顺序） | `0123456789abcdefghijklmnopqrstuvwxyz`（0-9 后接 a-z） |
| `-MinLen <n>` | 增量爆破起始长度 | 1 |
| `-Builtin <库名>` | 内置常用库，可重复：`common`(170) / `common-zh`(171) / `keyboard`(87)；`all` 依次跑三库 | 无 |

`-Rules` 不在此表：它变换的是 `-D` 词表，必须与 `-D` 同用（规则名 `lower/upper/capitalize/swapcase/leet/reverse`，见[回退阶梯](#回退阶梯密码猜不中时)）。

```text
# 掩码：首字母大写 + 4 位小写 + 2 位数字
ArchivePasswordTestTool.exe -Mask "?u?l?l?l?l?d?d" -F secret.7z

# 4 位 PIN
ArchivePasswordTestTool.exe -Range 0 9999 4 -F secret.zip

# 字典 + leet 变换（Pass → P455）；-Rules 必须配 -D
ArchivePasswordTestTool.exe -D dict.txt -Rules leet -F secret.7z
```

## 回退阶梯（密码猜不中时）

字典/显式候选跑完仍未命中时，按档位自动升级尝试更多来源（对齐 archpass 策略）：

| 档位 | 追加阶段 | 最坏耗时量级（不含字典阶段） |
|------|----------|------------------------------|
| `quick` | 内置库 common / common-zh / keyboard | 约 3 分钟 |
| `standard` | quick + 日期(1970–2035) / 4 位 PIN / `?l?l?l?l` / 6 位 PIN | 约 10 分钟 |
| `deep` | standard + 6 位数字掩码 / 词+2 位数字掩码 / 4 位增量(36 字符) | 约 45 分钟 |

字典存在时，阶梯最前还有 `wordlist`（原词）与 `wordlist-rules`（默认 lower/upper/capitalize/leet 四规则、**不重测原词**；给了 `-Rules` 则按给定规则）两阶段。

| 参数 | 说明 | 默认 |
|------|------|------|
| `-Effort <档>` | `quick` / `standard` / `deep`（等价于 `APTT_EFFORT`） | 按格式取档 |
| `-NoFallback` | 只跑字典与显式候选，不升级内置阶梯 | 关闭 |
| `-Budget <秒>` | 全局时间预算，耗尽即停（记超时） | 无 |
| `-Expect <密码>` | 校验找到的密码是否等于期望值，不一致置退出码 1 | 无 |
| `-ExpectFile <路径>` | 答案文件：每行 `<压缩包文件名> <密码>`，空格/制表符分隔，按本包文件名（忽略大小写）取匹配行；`-Expect` 优先；文件不存在或没有一个可用行时启动即报错；没有本包条目时跑完并提示未校验 | 无 |
| `-FailureLog <路径>` | 失败清单 JSONL 路径 | `<压缩包目录>/aptt-failures.jsonl` |
| `-NoFailureLog` | 不写失败清单 | 写入 |

**默认档按格式取**：ZipCrypto ZIP 与 ZIP AES（字典 < 50 万行）为 `standard`，ZIP AES（≥ 50 万行）与 7z / RAR 为 `quick`。各阶段有时间上限，超时记 `Timeout` 并继续下一阶段；GPU 阶段剩余预算 < 30 秒不启用。失败清单、账本与运行日志默认含明文密码字段，注意保管；加 `-RedactPasswords` 后一律写 `<redacted>`（控制台仍显示）。详见[使用手册](docs/USER_GUIDE.md#6-密码猜不中时会发生什么回退阶梯)。

## 自动化：账本、退出码、自检

| 参数 | 说明 | 默认 |
|------|------|------|
| `-Json <路径>` | 结构化账本（JSON）：任务元数据 + 逐包 `status` / 探测（格式、加密、header、成员数、分卷、体积）/ 阶段明细（含实际执行器 `engine`）/ 尝试数 / 耗时 / 解压结果。≤200 个目标时每完成一个包整体重写一次（中断最多丢当前包）；>200 个目标时按节流写入（每 25 个目标或每 5 秒落盘，结束时强制落盘）；与 `<名称>[results].txt` 并存 | 不写 |
| `-StrictExitCodes` | 退出码细分：`0` 全部命中 / `1` 部分命中 / `2` 全部未命中（含全部跳过）/ `3` 参数、运行或期望校验错误 | 关闭（`0` = 正常跑完，含未找到） |
| `-Check` | 只检查运行环境：版本、7z.dll（已安装 / `-lib` / 内嵌）、hashcat（路径、版本、cache/manual 或不可用原因）、CPU 并行上限、界面语言；不测试任何包、不写结果文件与账本。输出以 `[check]` 开头，便于 grep | 无 |
| `-Scan` | 只读扫描：逐包输出格式/加密/header/成员数/分卷/体积，不测任何密码、不建字典、不解压。可配合 `-Json`（`status=scanned`）与 `-Log`；`-StrictExitCodes` 下扫描错误为 3 | 关闭 |
| `-Resume` | 按 `-Json` 账本（Manifest v2）续跑：已 `found` 且**归档身份一致**（整文件或整个分卷集合的内容 SHA-256）的目标整包跳过（不写结果文件、不计命中率）；`not-found` 且任务清单（阶段目录版本、候选计划指纹、字典内容摘要）、归档身份、阶段输入指纹全部一致时，已 `Exhausted` 的阶段不再重跑（`Timeout`/`Error` 一律重跑）。旧版账本（无 schemaVersion 2）只作历史记录，不跳过任何目标或阶段；账本缺失/损坏则降级为新批次并提示。必须配 `-Json` | 关闭 |

账本 `targets[].status` 取值：`found` / `not-found` / `skipped`（未加密）/ `password-mismatch` / `error` / `scanned`（`-Scan`）；`counts` 按同一口径汇总。未加密的包计为 `skipped`，**不算**「未命中」。

续跑相关字段（Manifest v2）：顶层 `schemaVersion: 2` 与 `manifest`（`stageCatalogVersion`、`candidatePlanFingerprint`、`dictionarySetFingerprint`）；`targets[].targetIdentity`（整文件/分卷集合内容摘要）与 `volumes`（分卷清单：名 + 长度）；`stages[].stageId`（稳定阶段 ID）与 `inputFingerprint`（阶段输入指纹）；`targets[].resumed`（该目标本轮是按账本跳过的，仅在为 `true` 时写出）。旧的 `dictionaryFingerprint`（路径+长度+写入时刻短指纹）保留为兼容/展示字段，不再参与续跑判定。可观测性可选字段（M10）：顶层 `runId`（本次会话任务关联 ID）、阶段级 `workerFailures` / `requeuedBatches` / `requeuedPasswords`（仅非零时写出，旧账本不受影响）；`-Log` 头部同样追加 `runId=`，异常计数非零时行尾追加键值列（前 8 列不变）。

**断点只到「目标 × 阶段」**：不做逐密码偏移。候选生成不完全可复现（增量源依赖运行时参数、日期源依赖当前年份），逐候选续跑要额外落一套游标状态，收益不抵复杂度；阶段级的漏做面只是「该阶段重跑一次」。

**退出码为什么不默认改**：`0` = 正常跑完（含未找到）是既有语义，计划任务与脚本用它判断「任务是否执行完毕」；静默改成非 0 会让别人的分支悄悄变化。要「一个数」的调用方加 `-StrictExitCodes`，要精确原因就读账本或失败清单。

## 批量运维：字典顺序、配置与日志

| 参数 | 说明 | 默认 |
|------|------|------|
| `-DictOrder <顺序>` | 字典顺序：`given`（命令行与目录内自然顺序）/ `name`（文件名）/ `size`（体积升序，小字典先跑）/ `hitrate`（历史命中率降序） | `given` |
| `-Exclude <模式>` | 文件名排除，支持 `*`/`?`，不含通配符时按「包含」匹配；分号分隔多模式。只作用于文件夹扫描 | 无 |
| `-Ext <扩展名>` | 文件夹扫描的扩展名白名单，如 `7z,zip`；分卷按基础扩展名判断（`-Ext 7z` 仍认 `a.7z.001`） | 内置白名单 |
| `-Log <路径>` | 运行日志：UTF-8 TSV、逐包一行、跨运行**追加**，含状态/尝试数/耗时/阶段/密码 | 不写 |
| `-Config <路径>` | JSON 配置文件，给下列常用开关设默认值；命令行显式给出的永远优先 | 无 |

`-DictOrder hitrate` 需要历史数据：该模式会在 `%LOCALAPPDATA%\ArchivePasswordTestTool\dict-history.json`
记录每份字典的 `runs` / `hits`（命中归属按「密码实际出现在哪份字典」回溯，只在命中时读文件）。
**只有选择 `hitrate` 时才读写这份文件**，其他顺序完全不碰——避免默认情况下留下行为痕迹。

配置文件只认显式路径，不自动发现；路径类字段相对配置文件所在目录解析；含未知键会直接报错（拼错键名静默忽略
会让人误以为策略生效了）。允许 `//` 注释与尾逗号：

```json
{
  // 这批包的固定跑法
  "dict": ["dicts", "D:/wordlists/common.txt"],
  "dictOrder": "hitrate",
  "exclude": ["*Header*", "*.bak"],
  "ext": "7z,zip",
  "log": "logs/run.tsv",
  "json": "logs/ledger.json",
  "effort": "standard",
  "strictExitCodes": true
}
```

可用的键：`dict`、`dictOrder`、`exclude`、`ext`、`fileList`、`log`、`json`、`effort`、`strictExitCodes`、
`failureLog`、`dictHistory`（历史文件路径，默认如上）。一次性的候选参数（`-p`/`-Mask`/`-Range`）与一次性运行决策
（`-Scan`/`-Resume`/`-Check`）刻意不进配置——写进配置只会让「这次只想扫一遍」变成忘了删的默认行为。

## GPU 加速（可选）

GPU 加速通过外部 **hashcat ≥ 8.1.0** 完成，程序本身不内置密码学内核，也**不再需要 7z2hashcat**（2.12 起内置 8 模式导出器）。

三种使用方式：

1. 交互式运行且本机没有可用 hashcat 时，若检测到硬件显卡会弹一次下载提议（默认 N），同意后自动下载并缓存到 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\`；
2. 显式 `-UseHashcat`：无可用 hashcat 时允许自动下载（缓存同上；`APTT_HASHCAT_CACHE` 可覆盖根目录；`APTT_GITHUB_TOKEN`/`GITHUB_TOKEN` 可选），且字典型阶段 **跳过快筛直接 GPU**（失败回退 CPU）；
3. 手动把 hashcat 8.1.0+ 完整发行包（含 `hashcat.exe`、`OpenCL\`、`modules\`）放到程序目录或一级子目录；旧版 6.x/7.x/8.0 或模式不全时会明确提示并回退 CPU。
   重定向输入/输出与 CI 绝不下载。

| 项目 | 说明 |
|------|------|
| 支持格式（8 模式） | 7z（header 加密 11600；数据加密视可验证 folder）、RAR4（头部加密 12500 / 数据加密未压缩 23700 / 数据加密压缩 23800）、RAR5（13000）、WinZip AES ZIP（13600）、ZipCrypto ZIP（17200/17210）；分卷按整卷序列读取 |
| 引擎顺序 | 仅单个原样字典文件与掩码阶段走 hashcat；默认自动路径快筛优先（达阈值时 GPU，失败回退 CPU；快筛整段否决且未加 `-FallbackFullDecode` 时直接收尾）；`-UseHashcat` 时字典型阶段跳过快筛直接 GPU，失败回退 CPU |
| 启用条件 | hashcat ≥ 8.1.0 可用 + 字典/键空间达到阈值（7z/RAR ≥ 25,000、ZIP ≥ 500,000 行，`APTT_GPU_MIN` 可覆盖；`-UseHashcat` 可绕过阈值） |
| 掩码 | `-Mask` 阶段整条交给 `hashcat -a 3`，透传 `-Charset1..4` → `-1..-4`，候选在 GPU 内部生成 |
| 结果确认 | hashcat 给出的候选仍逐条交给 7z.dll 实际验证，复核失败回退 CPU |
| 超时与退出码 | 不传 `--runtime`；阶段限时由程序取消令牌控制（到点记 Timeout，不回退）；hashcat 退出码 4（显存不足等）按失败回退 CPU |
| 临时文件 | hash/outfile 位于独立临时目录，结束后删除；使用独立临时 potfile，不污染主目录 |

```text
# 手动放置 hashcat 8.1.0+ 后直接运行，加速方式会显示在信息面板
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z

# 显式使用 hashcat（无可用安装时自动下载；字典型阶段跳过快筛直接 GPU）
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z -UseHashcat

# 强制使用 CPU
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z -NoGpu
```

hashcat 不随本程序分发；请从官方渠道获取（hashcat.net / GitHub），部分杀软会对压缩包破解工具误报，请自行确认来源。GPU 不可用、版本过旧、导出不支持或运行报错时，程序会打印原因并自动回退 CPU，结果与 CPU 模式一致。详见 [使用手册 §8](docs/USER_GUIDE.md#8-gpu-加速hashcat-后端)。
## 在线密码共享

数据模型：**一份验证材料对应一个密码**。程序从压缩包头与一小段密文（≤1 MiB）算出材料 id。
在线功能全部是**显式 opt-in**（默认关闭，任务开始前会提示一次连接地址与出网数据）：

- `-OnlineLookup`：查询该 id 的共享密码，命中则优先测试（只外发材料 id）；
- `-ShareFoundPassword`：找到密码后回传（外发验证材料与**明文密码**；附带内存硬工作量证明，本机实测约 33 s / 4 GiB 内存，只在确实要提交时算一次）供他人共享。

两个功能均尽力而为（网络失败只提示不阻断）。**未给开关时零外发请求**，只配 `-Api` 也一样；`-NoQuery` / `-NoReport` 仍可显式关闭且优先于开启开关。非 http(s) 的 `-Api` 地址直接拒绝；在线客户端不跟随重定向、响应体上限 64 KiB。

> **从旧版迁移**：旧版默认开启查询与回传；升级后请按需显式加 `-OnlineLookup` / `-ShareFoundPassword`。落盘脱敏请加 `-RedactPasswords`。

与旧版不同，请求里**没有整包哈希**——不必把几十 GB 的包读一遍，服务端也从材料自己重算 id。
**仅凭 id 不能投毒**，但持有归档材料的人仍可付出 PoW 成本提交任意候选：参考服务端因此采用「候选 + ok/wrong 票数模型」——每次提交只给自己的候选加票，不覆盖或删除其他候选，查询按净票数取首位；PoW 只证明提交成本，**不代表密码正确**，客户端拿到任何候选都必须经 7z.dll 本地完整解包确认。参考实现（`tools/ProofServer`）**仅限本机回环地址使用，禁止公网部署**。协议见 [docs/ONLINE-SHARE-PROOF.md](docs/ONLINE-SHARE-PROOF.md)。

## 网络行为与隐私

**在线共享默认关闭 ≠ 程序完全不联网：更新检查是唯一默认启用的联网行为。** 全部出网点见下表（详细说明见[使用手册 §11.1](docs/USER_GUIDE.md#111-网络行为与隐私)）：

| 网络行为 | 默认状态 | 触发条件 | 外发/下载内容 | 完全关闭方式 |
|---|---|---|---|---|
| GitHub 更新检查 | **Release 启用**，1 小时最多一次 | 批任务启动后台发起；重定向输入（脚本/CI/管道）也会发起 | 常规 HTTPS 请求仓库 release 元数据，无账号数据 | `APTT_NO_UPGRADE_CHECK=1` |
| 更新包下载 / 自动替换 | 按条件 | 仅 Release 正式版 + 交互终端 + 标准 TLS 认证成功 + 资产 sha256 校验通过 | 从 GitHub 下载新 exe，结束后替换并重启一次 | `APTT_NO_UPGRADE_CHECK=1`（或重定向输入 / 开发版） |
| 空 SNI 降级检查 | 仅标准 TLS 失败时 | 仅用于提示「发现新版本」，不下载、不自动替换 | 版本元数据 | `APTT_NO_UPGRADE_CHECK=1` |
| 在线密码查询 | **关闭** | 仅 `-OnlineLookup` 且配置了非占位 `-Api` | 验证材料 id / 查询串（不含密码与归档内容） | 去掉开关或 `-NoQuery` |
| 找到密码回传 | **关闭** | 仅 `-ShareFoundPassword` 且找到且非来自在线缓存 | 验证材料 + **明文密码** + PoW + result | 去掉开关或 `-NoReport` |
| Hashcat 下载 | 按使用触发 | 交互同意下载提议，或 `-UseHashcat` 且缓存缺失 | 从 GitHub 下载 hashcat | 不同意 / 不加 `-UseHashcat` / 预置缓存 / `-NoGpu` |
| 构建期工具下载 | 仅构建时 | 7z.dll / UPX / resvg 缺失 | 构建机下载并按 `tools/manifest.json` 校验摘要 | 离线预置 `tools/` |

`APTT_NO_UPGRADE_CHECK=1` 只关更新检查，不关 hashcat 下载与在线共享；更新状态保存在 `%LOCALAPPDATA%\ArchivePasswordTestTool\config.json`。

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
| `APTT_WORKERS` | 指定 7z 测密的工作进程数（默认 = 逻辑核心数，取值 1 时退回进程内线程模式）；超过 `APTT_PARALLELISM` 时按上限截断 |
| `APTT_TRACE` | 设为 `1` 时将 COM 回调跟踪日志输出到 stderr，用于问题诊断 |
| `APTT_FORCE_EMBEDDED_7Z` | 设为 `1` 时跳过系统已安装的 7-Zip，强制用内置的 `7z.dll`（系统那份版本过旧/损坏时可用） |
| `APTT_GPU` | 设为 `0` 时禁用 GPU 加速（等同 `-NoGpu`；显式 `-UseHashcat` 可覆盖）；其他值/未设置时自动探测 |
| `APTT_HASHCAT_CACHE` | 覆盖 hashcat 自动安装缓存根目录（默认 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat`） |
| `APTT_GITHUB_TOKEN` / `GITHUB_TOKEN` | 自动下载 hashcat 时使用的 GitHub 令牌（提高 API 限额，可选） |
| `APTT_GPU_MIN` | 统一覆盖 GPU 启用的字典行数阈值（默认 7z `25000`、ZIP AES `500000`）；设为 `0` 可强制小字典也走 GPU |
| `APTT_EFFORT` | 回退阶梯档位 `quick`/`standard`/`deep`（`-Effort` 优先）；缺省按格式取默认档 |
| `APTT_EXTRACT` | 设为 `0` 关闭破解后自动解压（等同 `-NoExtract`） |
| `APTT_NO_UPGRADE_CHECK` | 设为 `1` 时跳过启动时的后台更新检查（离线/内网环境用） |
| `APTT_NO_FAST_FILTER` | 设为 `1` 时关闭快速判错，全部密码走完整解密（怀疑误判时用于对照） |

更新检查在后台异步进行（每小时最多请求一次，同一版本只提示一次），仅当有新版本时才提示，不阻塞测密。发现新版本后**在后台就把包下好**（与测密并行，不会拖到最后才当着你的面下载）；本次运行结束、结果输出完之后自动替换并**重启一次**，新进程只报「已更新到 x.y.z」，不会重跑刚才的测密。按 Ctrl+C 中断时亦然（有已下好的更新就直接换掉退出）。下载失败（目录只读、断网等）只提示不阻断退出，下个周期自动重试。自动替换只发生在「更新信息经标准 TLS 校验 + 资产带 sha256 摘要」时；若只能经规避嗅探的通道（无法验证来源）发现新版本，则只提示并给出发布页，由用户手动下载。重定向/脚本场景（输入或输出被接管）仍会发起更新检查 API 请求，但不下载、不重启，只保证本次的输出与退出码（需完全离线请设 `APTT_NO_UPGRADE_CHECK=1`）。配置（含检查时间戳与已提示版本）保存在 `%LOCALAPPDATA%\ArchivePasswordTestTool\config.json`，不会写入程序目录。

## 性能

测密会自动选择并行方式，无需配置：

- **7z + 大字典**：自动启动多个工作进程绕开 7z.dll 内部的密钥派生全局锁，吞吐随进程数接近线性
- **RAR / Zip**：进程内多线程即可线性扩展
- 工具允许多开，各实例独立测试互不干扰
- **阶梯按格式取默认档**：7z/RAR 默认 `quick`、ZipCrypto/ZIP AES 默认 `standard`，字典未命中时自动升级；各阶段有时间上限，不会无限跑

实测端到端吞吐（16 逻辑核、AOT、数据加密 7z、2000 条全错字典）：

| 路径 | 吞吐 | 相对单线程 |
|------|------|-----------|
| 单线程 | 102 个/秒 | 1× |
| 多进程（16 worker，默认） | 698 个/秒 | ≈6.8× |
| GPU（仅 header 7z / AES ZIP） | 约 3,900 个/秒 | ≈38× |

**速度上限由格式的密钥派生成本决定，不是「优化一下就能快 100 倍」**：每个密码约 10ms 的 KDF 由压缩包
加密参数写死，且每条候选都必须经 7z.dll 真实验证。CPU 路径上界 ≈ 核数 × 单核速率；GPU 只对有廉价
验证 oracle 的格式生效。唯一例外是 **Store 编码的大文件**（不压缩 + 未加密文件名）：错误密码要解全量
才能被否决，只解首块比对内容签名即可判错（见上「快速判错」一条：本仓实测 7z 256 MB 9.9×、RAR4 7.7×，
样本越大比值越高）。
去重也只在单阶段内成立——跨阶段、回退重跑、崩溃重投都会重复尝试（宁可重测，
不可漏测）。完整数据、可复现命令与不变量清单见
[开发文档](docs/DEVELOPMENT.md#性能边界与隐式不变量)，面向使用者的限制说明见
[使用手册](docs/USER_GUIDE.md#7-处理速度与限制)。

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

**7z.dll 自动内嵌**：首次构建按仓库根 `tools/manifest.json` 固定的版本（当前 7-Zip `26.05`，并校验 SHA-256）从 7-Zip 官方 GitHub 发布点（`github.com/ip7z/7zip`，即 7-zip.org 下载页指向的仓库）取安装包，缓存到 `tools\7zip\` 并编进程序集。缺网也能构建（只是不内嵌，运行时回退到「需自行安装 7-Zip」）。`-p:SevenZipVersion=...` 可覆盖版本（传 `latest` 才跟随上游）；关闭内嵌用 `-p:EnableEmbeddedSevenZip=false`；CI 与发布额外传 `-p:RequireEmbeddedSevenZip=true` 让「拿不到 dll」变成构建失败，而不是静默产出不自包含的包。

**UPX 默认开启**：按 `tools/manifest.json` 固定的版本（当前 `5.2.1`，并校验 SHA-256）自动下载 `upx.exe` 到 `tools\upx\`（也可手工放入或用 `-p:UpxPath=...`），之后每次 AOT 发布都会自动压缩；下载失败/缺失则打警告并跳过（产物约 11.3 MB 未压缩）。`-p:EnableUpx=false` 可显式关闭，`-p:UpxVersion=...` 可覆盖版本。

**程序图标需要 resvg**：`build\AppIcon.svg` 由 [resvg](https://github.com/linebender/resvg)
渲染成各尺寸 PNG 再打包成 ICO。首次构建会按 `tools/manifest.json` 固定的版本（当前 `0.49.0`，并校验 SHA-256）下载 win-x64 版并缓存到 `tools\resvg\`
（约 4.3 MB 的单个静态可执行文件，无运行库依赖）。资产地址优先通过 `gh api` 读取发布里
**真实的资产列表**再按平台挑（上游改过命名，猜文件名不可靠）；装了 [GitHub CLI](https://cli.github.com/)
并已登录即自动走这条路，否则按固定版本回退到「release 重定向 + 候选文件名」，两者都能构建成功。
与 UPX / 7z.dll 不同，**resvg 缺失会让构建失败**——图标是产物的一部分，不能降级。
离线环境可手工把 `resvg.exe` 放进 `tools\resvg\`，或用 `-p:ResvgPath=...` 指定；
`-p:ResvgVersion=...` 可覆盖版本（带不带 `v` 前缀都行）。本地构建与 CI/Release 共用同一份工具清单。

构建选项、体积/启动实测数据与取舍见[开发文档](docs/DEVELOPMENT.md#构建与发布)。

## 开发

架构说明、测试、多语言资源约定、CI 与发布流程：
见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)；项目设计、代码地图与进度的汇总见 [docs/PROJECT-OVERVIEW.md](docs/PROJECT-OVERVIEW.md)。

```text
dotnet test
```

## 许可证

见 [LICENSE](LICENSE)。
