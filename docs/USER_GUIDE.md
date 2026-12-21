# 使用手册

ArchivePasswordTestTool 用 7-Zip 引擎对加密压缩包做密码字典测试，
支持多字典、多压缩包/文件夹、交互式下一轮，以及可选的 hashcat GPU 加速(已适配AMD显卡)。
2.6.0 起新增：破解后自动解压、无需字典的候选生成（掩码/区间/增量/内置库）、字典规则变换（`-Rules`，需配 `-D`）、密码猜不中时的回退阶梯与失败清单。
构建与打包见 [构建教程](BUILD.md)，架构与取舍见 [开发文档](DEVELOPMENT.md)。

## 1. 快速开始

```text
ArchivePasswordTestTool.exe -D PasswordDictionary.txt -F secret.7z
```

- `-D` 密码字典（每行一个密码），可重复；带参数启动时必填（无参数启动走交互引导，可拖入多个）
- `-F` 压缩包或文件夹，可重复；分卷包传第一个分卷（`.001` / `.part1.rar`）

无参数双击启动会进入交互引导：可一次拖入多个字典与压缩包/文件夹，
每个列表直接按 Enter（空输入）结束；处理完后可继续下一轮。

## 2. 参数

| 参数 | 说明 | 默认 |
|------|------|------|
| `-D` | 密码字典文件**或目录**，可重复；按出现顺序合并并全局去重。目录递归收集 `*.txt`（按文件名排序）。给出 `-p`/`-Mask` 等候选生成参数时可省略（`-Rules` 除外，它必须配 `-D`） | 无 |
| `-F` | 压缩包或文件夹，可重复；文件夹递归扫描 `.7z/.zip/.rar/.exe/.001` | 无 |
| `-FileList <路径>` | 压缩包清单：一行一个路径，`#` 开头为注释，相对路径相对清单所在目录；条目不存在直接报错 | 无 |
| `-DictOrder <顺序>` | 字典顺序：`given`（默认）/ `name` / `size`（小字典先跑）/ `hitrate`（历史命中率降序） | `given` |
| `-Exclude <模式>` | 文件名排除（`*`/`?`，无通配符时按「包含」），分号分隔；只作用于文件夹扫描 | 无 |
| `-Ext <扩展名>` | 文件夹扫描白名单，如 `7z,zip`；分卷按基础扩展名判断 | 内置白名单 |
| `-Scan` | 只读扫描：输出格式/加密/header/成员数/分卷/体积，不测密码、不建字典、不解压 | 关闭 |
| `-Log <路径>` | 运行日志（TSV、逐包一行、跨运行追加） | 不写 |
| `-Config <路径>` | JSON 配置文件（见 [§15](#15-配置文件与运行日志)）；命令行参数优先 | 无 |
| `-lib` | 指定 `7z.dll` 路径 | 已安装 7-Zip → 程序目录/内嵌版 |
| `-Api` | 覆盖在线密码共享服务地址（仅接受 `http://` / `https://`；非 HTTPS 且非本机地址时会先提示明文传输风险） | 内置服务地址 |
| `-OnlineLookup` | 显式开启「测试前查询在线共享密码」（只外发材料 id） | 关闭 |
| `-ShareFoundPassword` | 显式开启「找到密码后回传」（外发验证材料与明文密码） | 关闭 |
| `-NoQuery` / `-NoReport` | 显式关闭对应在线功能，优先于开启开关（兼容旧用法） | — |
| `-RedactPasswords` | 落盘脱敏：结果文件、账本、运行日志、失败清单里的明文密码写 `<redacted>`（控制台仍显示） | 关闭 |
| `-NoGpu` | 禁用 GPU/hashcat 加速（优先级最高；等同 `-NoHashcat`） | 自动探测 |
| `-NoHashcat` | 禁用 hashcat 后端（与 `-NoGpu` 同义，优先级高于 `-UseHashcat`） | 关闭 |
| `-UseHashcat` | 显式要求 hashcat GPU 后端：字典型阶段跳过快筛直接 GPU（失败回退 CPU）；无可用安装时允许自动下载 hashcat；与 `APTT_GPU=0` 同时给出时以本参数为准；同时给 `-NoGpu`/`-NoHashcat` 时仍禁用 | 关闭 |
| `-Json <路径>` | 结构化账本（JSON）；≤200 个目标时每完成一个包整体重写，>200 个目标时每 25 个目标或每 5 秒落盘一次（结束时强制落盘） | 不写 |
| `-Resume` | 按账本续跑：已找到的目标整包跳过，已跑完的阶段不重跑（需配 `-Json`，见 [§15.5](#155--resume-断点续跑)） | 关闭 |
| `-Check` | 只检查运行环境（7z.dll / hashcat / CPU / 语言），不测试任何包、不写结果文件与账本；输出以 `[check]` 开头 | 无 |

解压、候选生成与回退阶梯的参数分别见 [§4 破解后自动解压](#4-破解后自动解压)、[§5 候选生成](#5-候选生成无需字典)、[§6 回退阶梯](#6-密码猜不中时会发生什么回退阶梯)、[§15 配置文件与运行日志](#15-配置文件与运行日志)。

显式传入的文件不做扩展名白名单过滤，也不受 `-Exclude`/`-Ext` 影响；文件夹展开时只收白名单扩展名并做签名确认。
非首卷（`.002` 及以后）会被跳过。

## 3. 支持格式

| 格式 | 支持 |
|------|------|
| 7z | ✅（含 header 加密 `-mhe=on`） |
| Zip | ✅（含 WinZip AES-128/192/256） |
| RAR4 / RAR5 | ✅（含 `-hp` header 加密） |
| 分卷 | ✅ `.7z.001` / `.zip.001` / `.part1.rar`，传第一卷 |
| SFX 自解压 | ✅（自动在 PE stub 后定位压缩数据） |
| 前置/尾随杂数据 | ✅（前面拼了别的内容也能测密：在文件前 64MB 内定位归档起点；尾随数据 7-Zip 本来就忽略） |

## 4. 破解后自动解压

找到密码后**默认就地解压**，无需再手动解包。单包、批量、交互式统一生效。

- 目标目录：`<压缩包目录>/<压缩包名>/`。压缩包名去掉末尾扩展名；分卷先剥序号后缀（`.000`–`.000000001`，即 2–9 位数字，或 `.partN.rar`）再去扩展名——剥序号与分卷识别共用同一份规则。
  例：`Secret.7z` → `Secret/`；`SecretSplit.7z.001` → `SecretSplit/`；`SecretSplit.7z.0001` → `SecretSplit/`；`SecretSfx.exe` → `SecretSfx/`。
- `-X <目录>` 可改解压根目录（各包仍在其下建 `<压缩包名>/` 子目录）。

| 参数 | 说明 | 默认 |
|------|------|------|
| `-NoExtract` | 只报密码、不写盘（等同 `APTT_EXTRACT=0`） | 解压开启 |
| `-X <目录>` | 指定解压根目录 | 压缩包所在目录 |
| `-Overwrite` | 目标非空时逐文件覆盖同名文件（**不清空目录**） | 非空即停手 |
| `-SeparateArchive` | 把归档部分单独拷成 `<名称>[clean]<扩展名>`（用于「文件 5MB、包内只有 2MB」这类夹带数据的情形）；分卷、终点不可知的格式、本来没有多余数据时明确跳过 | 关闭 |
| `-StrictMembers` | 成员路径非法时整包失败 | 跳过该成员继续 |
| `-ExtractMaxFiles <n>` | 解压文件数上限 | 200000 |
| `-ExtractMaxTotalMB <n>` | 解压总字节上限（MB） | 204800 |
| `-ExtractMaxFileMB <n>` | 单文件大小上限（MB） | 51200 |

两条保护提示（原文）：

- 目标目录非空：`目标目录非空，已跳过解压。可用 -Overwrite 覆盖同名文件，或用 -X 更换目录。`
- 磁盘空间不足：`磁盘空间不足，已跳过解压。`

成员路径护栏：拒绝绝对路径/盘符、`..` 段、ADS 冒号（`file:stream`）、保留设备名（CON/NUL/COM1…）与尾点/尾空格；链接/重解析点成员按非法成员处理（`-StrictMembers` 下整包失败）；非法成员默认跳过，`-StrictMembers` 改整包失败。

**安全落盘（staging）流程**：

1. 目标路径（含所有已存在的祖先层）逐层检查 junction/符号链接——发现重解析点直接拒绝（`已阻止解压：目标路径上存在重解析点…`），不创建任何目录；保存目录在 junction 下同样被拦。属性查询采用 **fail-closed**：除「文件/路径不存在」外的任何错误（无权限、网络路径不可达等）都按「无法确认是否安全」处理并拒绝解压，而不是当作普通目录放行。
2. 真实解压先落到目标同级的新建唯一目录 `.<压缩包名>.aptt-staging-<随机>`：文件以 `CREATE_NEW + FILE_FLAG_OPEN_REPARSE_POINT` 打开（绝不覆盖、不跟随链接），打开后按句柄复核真实落盘路径必须仍在 staging 内；每个成员结束后立刻关闭句柄；文件数、单文件大小、总字节（声明大小与实际写出字节双重检查）、路径深度（默认 64）与路径长度（默认 1024）超限即整包失败。
3. 全部成员成功后才合并进目标目录：合并前再次复核目标路径无重解析点，已存在的重解析点文件/目录一律拒绝覆盖；`-Overwrite` 只覆盖普通文件并保留目录里的无关文件。
4. 任何一步失败都会清理 staging（目标目录保持原样；仅 `-Overwrite` 合并阶段中途失败时已合并的文件无法回滚，错误会明确上报）。

**解压失败不影响退出码**——退出码仍按「是否找到密码」判定（见 §6 的 `-Expect` 例外）。

## 5. 候选生成（无需字典）

不依赖 `-D` 也能现场产生候选密码；多个来源按给出顺序依次测试，且优先于内置阶梯。

| 参数 | 说明 | 默认 |
|------|------|------|
| `-p <密码>` | 直接给定密码，可重复 | 无 |
| `-Mask <掩码>` | hashcat 风格掩码（见下） | 无 |
| `-Charset1..4 <字符>` | 掩码自定义字符集，对应 `?1`–`?4` | 无 |
| `-Range <起> <止> [宽度] [步长]` | 数字区间，如 `-Range 0 9999 4` → 0000–9999 | 步长 1 |
| `-Incremental <最大长度>` | 增量爆破（起始长度..最大长度，最大 12） | 无 |
| `-Charset <字符>` | 增量爆破字符集（顺序即产出顺序） | `0123456789abcdefghijklmnopqrstuvwxyz`（0-9 后接 a-z） |
| `-MinLen <n>` | 增量爆破起始长度 | 1 |
| `-Builtin <库名>` | 内置常用库，可重复；`all` 依次跑三库 | 无 |

`-Rules` 不在此表：它变换的是 `-D` 词表，必须与 `-D` 同用——单独给出会在参数阶段报错（`-Rules 是词表规则变换，必须同时用 -D 指定词表。`）。它也不作用于 `-p`/`-Mask` 的字面候选。

掩码占位符：`?l` 小写(26) `?u` 大写(26) `?d` 数字(10) `?h` 十六进制小写(16) `?H` 十六进制大写(16) `?s` 符号(33) `?a` 全可打印(95) `?b` 全字节(255)；`?1`–`?4` 引用 `-Charset1..4`；`??` 表示字面问号。其余字符按字面量。

规则（`-Rules <规则>`，可重复；对齐 archpass，单字符变换而非变体展开）：

| 规则 | 效果 | 例 |
|------|------|----|
| `lower` / `upper` | 全小写 / 全大写 | `AbC` → `abc` / `ABC` |
| `capitalize` | 首字母大写、其余小写 | `hELLO` → `Hello` |
| `swapcase` | 大小写互换 | `AbC` → `aBc` |
| `leet` | a→4 e→3 i→1 o→0 s→5 t→7（含大写） | `Pass` → `P455` |
| `reverse` | 反转 | `abc` → `cba` |

内置库：`common`(170 条) / `common-zh`(171 条) / `keyboard`(87 条)，整行去重、跳过 `#` 注释；`-Builtin all` 依次跑三库。

```text
# 掩码：首字母大写 + 4 位小写 + 2 位数字
ArchivePasswordTestTool.exe -Mask "?u?l?l?l?l?d?d" -F secret.7z

# 4 位 PIN
ArchivePasswordTestTool.exe -Range 0 9999 4 -F secret.zip

# 字典 + leet 变换
ArchivePasswordTestTool.exe -D dict.txt -Rules leet -F secret.7z

# 只用内置库（无字典）
ArchivePasswordTestTool.exe -Builtin common -Builtin keyboard -F secret.7z
```

## 6. 密码猜不中时会发生什么（回退阶梯）

字典/显式候选跑完仍未命中时，按档位自动升级尝试更多来源（对齐 archpass 策略），而不是直接报「未找到」。

### 什么时候该显式升档

未指定 `-Effort` 时按格式取默认档：

| 格式 | 默认档 | 理由 |
|------|--------|------|
| ZipCrypto ZIP | `standard` | 无 KDF、验证快，可负担更多阶段 |
| ZIP AES（字典 < 50 万行） | `standard` | 同上 |
| ZIP AES（字典 ≥ 50 万行） | `quick` | 大字典已耗时，避免再叠加 |
| 7z / RAR | `quick` | KDF 慢，逐条验证成本高 |

判断建议：

- 密码可能是**生日/纪念日** → 至少 `standard`（含 1970–2035 日期阶段）。
- 密码可能是**纯数字 PIN** → `standard` 已含 4/6 位 PIN；更长数字用 `-Range` 或 `deep`。
- 密码可能是**单词+数字**组合 → `deep`（含 `?u?l?l?l?l?d?d` 掩码）。
- 只想验证自己的字典、不想自动升级 → `-NoFallback`。
- 时间敏感 → `-Budget <秒>` 设全局预算，耗尽即停。

### 阶段表

| 档位 | 阶段（依次） | 最坏耗时量级（不含字典阶段） |
|------|--------------|------------------------------|
| `quick` | common → common-zh → keyboard | 约 3 分钟 |
| `standard` | quick + dates → pin-4 → mask-llll → pin-6 | 约 10 分钟 |
| `deep` | standard + mask-dddddd → mask-word-dd → incremental-4 | 约 45 分钟 |

字典存在时，阶梯最前还有 `wordlist`（原词，600s）与 `wordlist-rules`（默认 lower/upper/capitalize/leet 四规则、**不重测原词**，600s；给了 `-Rules` 时按给定规则、`include_original` 仍为 false）。显式候选（`-p`/`-Mask`/`-Range`/`-Incremental`/`-Builtin`）永远最先。

| 参数 | 说明 | 默认 |
|------|------|------|
| `-Effort <档>` | `quick` / `standard` / `deep`（等同 `APTT_EFFORT`） | 按格式取档 |
| `-NoFallback` | 只跑字典与显式候选，不升级 | 关闭 |
| `-Budget <秒>` | 全局时间预算，耗尽即停（记超时） | 无 |
| `-Expect <密码>` | 校验找到的密码是否等于期望值 | 无 |
| `-ExpectFile <路径>` | 答案文件：每行 `<压缩包文件名> <密码>`（空格/制表符分隔），按本包文件名忽略大小写取匹配行；`-Expect` 优先；文件不存在或**一行可用的都没有**（全空行/缺分隔符/空密码）启动即报错；文件有行但没有本包条目时照常跑完并提示「未做校验」 | 无 |
| `-FailureLog <路径>` | 失败清单 JSONL 路径 | `<压缩包目录>/aptt-failures.jsonl` |
| `-NoFailureLog` | 不写失败清单 | 写入 |
| `-StrictExitCodes` | 退出码细分：0 全命中 / 1 部分 / 2 全未命中（含全部跳过）/ 3 参数、运行或校验错误 | 关闭（0 = 跑完，含未找到） |

### 超时与退出码

- 每阶段有时间上限；超时记 `Timeout` 并继续下一阶段。GPU 阶段剩余预算 < 30 秒不启用。hashcat 不再传 `--runtime`：阶段限时由程序自己的 `CancellationToken` 到点取消并终止进程，记 `Timeout`，**不重跑**；hashcat 退出码 4（常见原因：显存不足）按运行失败处理并回退 CPU。
- 退出码口径不变：找到密码 → 0；未找到（含超时耗尽）→ 0；格式不识别/缺参/归档不完整 → 1；
  在交互确认处按 Ctrl+C 中断 → 130。
- **`-Expect`/`-ExpectFile` 例外**：找到的密码与期望不一致时记 `PasswordMismatch` 并置退出码 **1**（仍会报出实际找到的密码）。
- **`-StrictExitCodes`（可选）**：`0` 全部命中 / `1` 部分命中 / `2` 全部未命中（含全部跳过）/ `3` 参数、运行或期望校验错误。未加密的包计为 `skipped`，不参与命中统计。默认模式的语义**不变**——计划任务用它判断「任务是否执行完毕」，不能静默改。
- **`-Json <路径>`**：账本 ≤200 个目标时每完成一个包整体重写一次（中断最多丢当前包）；>200 个目标时自动节流为每 25 个目标或每 5 秒落盘一次，批次结束/正常退出时强制落盘（异常中断最多丢最后不足 25 个目标，重跑幂等）；`targets[].status` 取 `found / not-found / skipped / password-mismatch / error`，`counts` 按同一口径汇总，另含 `probe`（格式/加密/header/成员数/分卷/体积）与 `stages` 阶段明细。`-Resume` 用的两个字段见 [§15.5](#155--resume-断点续跑)。`-RedactPasswords` 时账本中的命中密码写 `<redacted>`（`-Resume` 整包跳过时控制台也显示占位符）。可选可观测性字段（M10）：顶层 `runId` 标识本次会话；阶段级 `workerFailures` / `requeuedBatches` / `requeuedPasswords` 仅在非零时写出，旧账本或正常阶段不出现这些键；`-Log` 头部有 `runId=`，异常计数非零时行尾追加 `workerFailures=` / `requeuedPasswords=` 键值列（前 8 列不变）。多进程 worker 已挂 Windows Job Object，主进程异常退出时会一并清理，不残留孤儿进程。

### 失败清单

未找到/超时/校验不一致/解压失败/包错误的包会追加一条 JSONL 到 `<压缩包目录>/aptt-failures.jsonl`（目录不可写时退到系统临时目录）。字段含 `time/name/path/kind/status/attempts/stage/elapsed/size/reason/password`。

> **明文密码提示**：`password` 字段在「找到但校验不一致/解压失败」时含明文密码，请妥善保管该文件，勿随包分享。`-NoFailureLog` 可关闭；`-RedactPasswords` 可把结果文件、账本、运行日志与失败清单里的明文密码统一替换为 `<redacted>`（控制台仍显示密码）。

## 7. 处理速度与限制

### 速度取决于格式，不取决于「优化程度」

每条候选都要用 7z.dll 真实验证，而 7z 的密钥派生（KDF）每次约 **10ms**，这个成本由压缩包自身的
加密参数写死。所以吞吐 ≈ 并行能力 ÷ 单密码成本，实测（16 逻辑核，数据加密 7z，2000 条全错字典）：

| 路径 | 端到端吞吐 | 说明 |
|------|-----------|------|
| 单线程（`APTT_PARALLELISM=1`） | 102 个/秒 | KDF 本身上限 |
| 多进程（默认，16 worker） | 698 个/秒 | ≈6.8×，受超线程与内存带宽限制 |
| GPU（仅 header 加密 7z / AES ZIP） | 约 3,900 个/秒 | 引自实测：1445 万行约 61 分钟 |

**关于「快 100 倍」**：KDF 主导的场景做不到——瓶颈是 KDF × 核数，不是代码效率；GPU 的端到端实测也是
几十倍量级（内核候选率更高，但那不是端到端——每个候选仍要过 7z.dll 确认）。
唯一例外是「每个候选都要解全量」的 **Store 编码大文件**（不压缩 + 未加密文件名）：此时只解首块比对
文件内容签名即可判错，且不跳过任何候选。本仓实测 7z 256 MB 9.9×（64 MB 3.5×）、RAR4 256 MB 7.7×
（64 MB 2.1×），比值随文件增大而上升；ZipCrypto 这一档只有约 1.1×，RAR5 不在快筛范围内
（数字与适用边界见开发文档「快速判错」）。除了这条，「CPU 上快 100 倍」仍意味着少测候选或没做真实验证。

**快筛后「未找到」有确定与不确定两种**：快筛按文件签名排除整个字典时，结果面板/汇总用黄色 `!` 标出「未找到（快筛按签名排除，未完整验证）」，账本中对应阶段状态为 `exhaustedBySignature`、目标带 `inconclusive: true`；这**不是**「字典一定没有正确密码」——若归档的扩展名与实际内容不符（例如文本冒名 `.mp4`），可能漏判。可加 `-FallbackFullDecode` 强制完整复核，或设 `APTT_NO_FAST_FILTER=1` 关闭快筛。

### 明确的限制

- **必须逐条真实验证**：不经 7z.dll 确认的候选不会被当作结果。GPU 的 ZIP AES 校验值有 1/65536 假阳性，
  程序会继续找直到确认。
- **同一密码可能被测不止一次**：去重只在「合并字典时」和「单个阶段内」成立。跨阶段（字典词与内置库重叠）、
  在线密码与字典重叠、GPU 失败回退重跑、工作进程崩溃整批重投，都会导致重复尝试。
  这是「宁可重测、不可漏测」的取舍；`已测试` 是尝试数，不是去重后数量。
- **单阶段有时间上限**：quick/standard/deep 各阶段分别限时（见 §6），到点记超时并继续下一阶段；
  `-Budget` 是全局上限。GPU 阶段剩余预算不足 30 秒时不会启用。
- **GPU 只覆盖两种格式**：header 加密 7z 与 WinZip AES ZIP；普通 7z、ZipCrypto、RAR、分卷 7z 走 CPU。
- **CPU 上界 ≈ 核数 × 单核速率**：`APTT_WORKERS` 调超过物理核数不会更快；笔记本长时间满载会降频。
- **线程模式的默认并行度 = 物理核数**，不是逻辑核数：全量解密是内存与 AES 吞吐密集型，按超线程数开线程会
  超订、实测反而更慢（8 核 16 线程机器上 8 线程 9.6–11.2 个/秒，15 线程只有 6.4–7.3）。被任务管理器
  「设置相关性」限制过的进程按实际可用的逻辑核再收一次；`APTT_PARALLELISM` 只能往下压。
- **退出码不是「找到/没找到」**：未找到与超时都是 0；包错误或 `-Expect` 不一致才是 1（见 §6）。

### 想更快时的正确做法

1. 先确认已在多进程/GPU 路径（面板信息区会显示模式，GPU 需字典达标或 `APTT_GPU_MIN` 覆盖）。
2. 缩小字典、把最可能的密码放前面（顺序即优先级，命中即停）。
3. 用 `-NoFallback` 避免在确定无望时还升档跑大阶段；或用 `-Effort quick` 只做轻量回退。
4. 生成式候选（`-Mask`/`-Range`/`-Incremental`）按最可能的形态直接构造，比堆字典更省时间。
5. 时间敏感用 `-Budget` 设定上限，避免无界等待。

## 8. GPU 加速（hashcat 后端）

2.12 起 GPU 加速改用 fork 自有的 hashcat 后端（内置 8 种模式导出器，不再依赖 7z2hashcat）。
需要外部 **hashcat ≥ 8.1.0**（`--status-json` 依赖）；程序本身不内置密码学内核。

### 获取与查找顺序

1. **自动缓存**：`%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat\<x.y.z>\`（可用 `APTT_HASHCAT_CACHE` 覆盖根目录）；
2. **旧手动目录**：程序目录本身及其一级子目录中的 `hashcat.exe`（需具备 `modules/` 与 `OpenCL/`，且 8 个模式模块齐全）；
3. 两者都没有时：

- `-UseHashcat`：允许自动从 GitHub 下载最新 release 并校验模式（可用 `APTT_GITHUB_TOKEN` / `GITHUB_TOKEN` 提高限额）；
- 默认自动路径：仅在**交互终端 + 检测到硬件显卡 + 本次运行尚未询问过**时弹一次下载提议（默认 **N**）；重定向输入/输出与 CI 绝不下载；已定位到可用 hashcat 时**不弹**提议；
- 手动摆放的旧版本（6.x/7.x/8.0）或模式不全：**明确打印原因**后回退 CPU，不静默当成「没有 GPU」。

### 支持范围（8 种 hashcat 模式）

| 格式 | hashcat 模式 | 说明 |
|------|-------------|------|
| header 加密 7z（`-mhe=on`） | `-m 11600` | 数据加密 7z（未加密头）需有可验证 folder；无校验流时回退 CPU |
| RAR4（`-hp` 头部加密） | `-m 12500` | 头加密流 |
| RAR4（仅数据加密，未压缩） | `-m 23700` | 存储条目；默认快筛优先，`-UseHashcat` 跳过快筛直接 GPU |
| RAR4（仅数据加密，压缩） | `-m 23800` | 压缩条目；默认快筛优先，`-UseHashcat` 跳过快筛直接 GPU |
| RAR5 | `-m 13000` | 需要 PswCheck 校验值；缺失时回退 CPU |
| WinZip AES ZIP | `-m 13600` | AES-128/192/256 |
| ZipCrypto ZIP | `-m 17200` / `-m 17210` | 压缩 / 存储两变体；默认快筛优先，`-UseHashcat` 跳过快筛直接 GPU |
| ZIP / RAR / 7z 分卷 | 同对应格式 | 按整卷序列读取（首个连续前缀 / RAR `.partN`） |

### 启用条件与阈值

- 仅「原样字典（单个字典文件）」与「掩码」阶段走 hashcat；规则/日期/内置库/增量等生成式阶段仍走 CPU；
- 默认阈值：**7z/RAR ≥ 25,000 行**、**ZIP ≥ 500,000 行**（`APTT_GPU_MIN` 可统一覆盖，`0` = 强制小字典也走 GPU）；
- `-UseHashcat` 显式要求时绕过阈值，且字典型阶段**跳过快筛直接走 GPU**（GPU 失败回退 CPU）；默认自动路径保持**快筛优先**（快筛未命中且未加 `-FallbackFullDecode` 时直接收尾）；多字典合并（`-D` 多个来源）不走 GPU；
- 掩码阶段按 keyspace 与同一阈值比较，且透传 `-Charset1..4` → hashcat `-1/-2/-3/-4`；
- 字典低于阈值时整包只提示一次；剩余预算 < 30 秒不启用 GPU。

### 结果确认与回退

- hashcat 给出的候选一律交 **7z.dll 实际复核**，复核失败按运行失败回退 CPU；
- 不可用/失败/退出码 4 均打印可见原因并回退 CPU；仅阶段限时（程序自己的取消令牌到点）记 `Timeout` 不回退；
- `-NoGpu` / `-NoHashcat` / `APTT_GPU=0` 可强制 CPU（优先级：`-NoGpu`/`-NoHashcat` > `-UseHashcat` > `APTT_GPU=0`）；
- 账本仍写 `engine="gpu"`，阶段名、退出码、解压默认行为与 `Proof/*` 不变。

### 掩码（`-Mask`）走 GPU

掩码阶段整条交给 `hashcat -a 3`，hashcat 在 GPU 内部生成候选：

```text
# 8 位纯数字，GPU 内部生成候选
ArchivePasswordTestTool.exe -Mask "?d?d?d?d?d?d?d?d" -NoFallback -F secret-header.7z

# 自定义字符集对应 ?1..?4（透传为 hashcat -1..-4）
ArchivePasswordTestTool.exe -Mask "?u?l?l?l?l?d?d?1" -Charset1 "!" -NoFallback -F secret-header.7z
```

- 只有 `-Mask` 与内建掩码阶段（`mask-llll`、`mask-dddddd`、`mask-word-dd`）会走这条路；
  `-Range` / `-Incremental` / 字典派生阶段仍是 CPU 展开（它们不是固定掩码）。
- 生效前提与字典一致：格式有对应导出器（上述 8 模式）+ hashcat ≥ 8.1.0 可用 + 键空间达到阈值；
  `-UseHashcat` 可绕过阈值，`APTT_GPU_MIN=0` 可强制小键空间也走 GPU（调试用）。
- 进度来自 hashcat 的 `--status-json`（需要 ≥ 8.1.0）：账本 `attempts` 是**已生成候选数**，
  不是「已用 7z.dll 确认的条数」——后者只在命中时复核一条。正常跑完且未命中时 `attempts` 记为整个键空间。
- `?b` 的语义有一处已知差异：本程序按 1–255 展开，hashcat 按 0–255 生成。多出的那条
  （字节 0）会被 hashcat 判错，不影响结果，只让 `attempts` 略有出入。

### 示例

```text
# 直接使用（面板会显示加速方式）
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z

# 强制 CPU
ArchivePasswordTestTool.exe -D dict.txt -F secret-header.7z -NoGpu

# 小字典也启用 GPU（小字典通常更慢，仅调试/验证用）
set APTT_GPU_MIN=0
ArchivePasswordTestTool.exe -D small.txt -F secret-header.7z
```

> 必须使用 hashcat 8.1.0 及以上（`--status-json` 与 8 模式模块校验依赖）。2.12 起低于 8.1.0 会提示版本过旧并回退 CPU。
> 运行参数使用 `--status-timer 2`、`--status-json`、`--restore-disable`、`--logfile-disable` 与独立临时 potfile，
> 不写 hashcat 安装目录，也不污染用户主目录。

## 9. 多字典与批量

```text
# 多个字典按顺序合并、跨文件去重
ArchivePasswordTestTool.exe -D common.txt -D company.txt -F a.7z

# 多个压缩包 / 文件夹
ArchivePasswordTestTool.exe -D dict.txt -F a.7z -F D:\archives -F b.zip
```

- 文件夹递归扫描，只收白名单扩展名并确认签名；
- 分卷只取首卷（`.000` / `.001` / `.part1.rar`）；跳过隐藏/系统文件与无法访问的目录；
- 开始前统一询问一次是否保存结果，每包写 `<压缩包名>[results].txt`；
- 批量结束输出汇总表；只要有一个包失败，退出码为 1。

## 10. 交互模式

无参数启动（例如双击 exe）：

1. 按提示拖入一个或多个密码字典，空行 Enter 结束；
2. 拖入压缩包或文件夹，空行 Enter 结束；
3. 处理完成后询问是否继续下一轮（沿用上一轮字典，只重新选择压缩包）；
4. 直接 Enter 结束会话。

双击启动出现错误时（如未安装 7-Zip 且内嵌 dll 不可用），窗口会等待按键确认；
从终端启动则直接退出。

## 11. 在线密码共享

默认关闭（显式 opt-in）：在线功能只在给出对应开关时才发起网络请求，未给开关时**零外发**（只配 `-Api` 也一样）：

- `-OnlineLookup`：从压缩包结构里算出验证材料 id 后向服务查询共享密码（命中则优先测试）；只外发材料 id；
- `-ShareFoundPassword`：找到密码后回传（外发验证材料与明文密码；回传前要算一次内存硬工作量证明，约 33 s / 4 GiB 内存，本机实测；只在确实要提交时才发生）。

任务开始前对显式开启的功能提示一次连接地址与出网数据。两个功能均尽力而为，网络失败只提示、不阻断。
`-NoQuery` / `-NoReport` 仍可分别显式关闭且优先于开启开关；未配置服务地址（仍是占位地址）时自动跳过。
`-Api` 只接受 http(s) 地址，非法地址直接拒绝并提示；客户端不跟随重定向，响应体上限 64 KiB。

> **旧版迁移**：旧版默认开启查询与回传；升级后请按需显式加 `-OnlineLookup` / `-ShareFoundPassword`。

### 11.1 网络行为与隐私

**在线共享默认关闭 ≠ 程序完全不联网：更新检查是唯一默认启用的联网行为。** 全部出网点如下：

| 网络行为 | 默认状态 | 触发条件 | 外发/下载内容 | 完全关闭方式 |
|---|---|---|---|---|
| GitHub 更新检查 | **Release 启用**，1 小时最多一次 | 批任务启动时后台发起；**重定向输入（脚本/CI/管道）也会发起** | 常规 HTTPS 请求仓库 release 元数据，无账号数据 | `APTT_NO_UPGRADE_CHECK=1` |
| 更新包下载 / 自动替换 | 按条件 | 仅 Release 正式版 + 交互终端（输入未重定向）+ 标准 TLS 认证成功 + 资产带 sha256 并通过校验；本次运行结束后替换并重启一次 | 从 GitHub 下载新 exe 到 `%LOCALAPPDATA%\ArchivePasswordTestTool\` | `APTT_NO_UPGRADE_CHECK=1`（或重定向输入 / 开发版 0.0.0） |
| 空 SNI 降级检查 | 仅标准 TLS 失败时 | 降级通道只用于提示「发现新版本」，**不会下载或自动替换** | 同上（版本元数据） | `APTT_NO_UPGRADE_CHECK=1` |
| 在线密码查询 | **关闭** | 仅显式 `-OnlineLookup` 且 `-Api` 非占位地址 | 验证材料 id（由 ≤1 MiB 头 + ≤1056 B 样本算出）与 id 查询串 | 去掉开关或 `-NoQuery` |
| 找到密码回传 | **关闭** | 仅显式 `-ShareFoundPassword`，且本地找到、不是来自在线缓存 | 验证材料（header/sample 的 base64）+ **明文密码** + PoW + result | 去掉开关或 `-NoReport` |
| Hashcat 下载 | 按使用触发 | 交互终端同意下载提议，或显式 `-UseHashcat` 且缓存缺失 | 从 GitHub 下载 hashcat 发行包 | 不做交互同意、不加 `-UseHashcat`、预置缓存或 `-NoGpu` |
| 构建期工具下载 | 仅构建时 | 7z.dll / UPX / resvg 本地缺失 | 构建机从 GitHub 下载并按 `tools/manifest.json` 校验 SHA-256 | 离线预置 `tools/` |

- `APTT_NO_UPGRADE_CHECK=1` 只关更新检查（含下载/替换），不关 hashcat 下载与在线共享；在线共享用 `-NoQuery -NoReport`（或去掉开关）关闭。
- 更新检查状态（上次检查时间戳、已提示版本）保存在 `%LOCALAPPDATA%\ArchivePasswordTestTool\config.json`，不写程序目录。
- 在线共享的完整协议、PoW 成本与信任边界见 [ONLINE-SHARE-PROOF.md](ONLINE-SHARE-PROOF.md)；`-RedactPasswords` 控制落盘密码是否脱敏。

## 12. 环境变量

| 变量 | 说明 |
|------|------|
| `APTT_PARALLELISM` | 并行度上限（线程/工作进程共用）；`1` = 单线程 |
| `APTT_WORKERS` | 7z 测密的工作进程数（默认 = 逻辑核心数；`1` 退回线程模式）；超过 `APTT_PARALLELISM` 时按上限截断 |
| `APTT_TRACE` | `1` 时输出 COM 回调跟踪日志到 stderr |
| `APTT_FORCE_EMBEDDED_7Z` | `1` 时跳过系统 7-Zip，强制用内嵌 `7z.dll` |
| `APTT_GPU` | `0` 禁用 GPU（等同 `-NoGpu`；显式 `-UseHashcat` 可覆盖） |
| `APTT_GPU_MIN` | 统一覆盖 GPU 字典/键空间阈值；`0` 强制小字典也走 GPU |
| `APTT_HASHCAT_CACHE` | 覆盖 hashcat 自动安装缓存根目录（默认 `%LOCALAPPDATA%\ArchivePasswordTestTool\hashcat`） |
| `APTT_GITHUB_TOKEN` / `GITHUB_TOKEN` | 自动下载 hashcat 时使用的 GitHub 令牌（提高 API 限额，可选） |
| `APTT_EFFORT` | 回退阶梯档位 `quick`/`standard`/`deep`（`-Effort` 优先）；缺省按格式取默认档 |
| `APTT_NO_FAST_FILTER` | `1` 时关闭快速判错，全部候选走完整解密（排查误判用） |
| `APTT_EXTRACT` | `0` 关闭破解后自动解压（等同 `-NoExtract`） |
| `APTT_NO_UPGRADE_CHECK` | `1` 跳过启动时后台更新检查 |

## 13. 常见问题

| 现象 | 处理 |
|------|------|
| 面板一直显示 CPU | ① hashcat ≥ 8.1.0 是否在缓存目录或程序目录（一级子目录）；② 8 个模式模块与 `OpenCL\` 是否齐全；③ 字典/键空间是否达到阈值（看提示，或 `APTT_GPU_MIN=0` / `-UseHashcat`） |
| 提示 hashcat 版本过旧/缺少模式 | 升级到 8.1.0+ 完整发行包，或用 `-UseHashcat` 自动下载缓存 |
| 提示「无法导出」 | 该归档没有可供 hashcat 校验的加密流/校验值（如 RAR5 缺 PswCheck、7z 无 CRC），按设计回退 CPU |
| GPU 跑一会回退 CPU | 看输出原因；退出码 4（显存不足）/复核失败按设计回退 CPU，仅阶段限时记 Timeout 不回退 |
| 小字典 GPU 更慢 | 正常：hashcat 固定启动开销 8–15 秒；大字典才划算 |
| 找不到密码但字典里明明有 | 字典编码自动识别 UTF-8/UTF-16/GBK；确认密码行没有额外空格；分卷请传第一卷 |
| 提示「分卷不完整，缺少：xxx」 | 分卷序列中间缺文件（如 part2 被移走/删除）。补齐该卷再跑；缺卷时无法判定密码对错，程序直接以退出码 1 报错 |
| 提示「归档不完整（疑似被截断）」 | 7z 的明文起始头算出的总长与实际字节数不符：文件被截断或分卷尾卷缺失。归档前面拼了杂数据或 SFX 自解压时按扫描到的起点计算，同样能报出来。核对文件大小/补齐分卷；此时任何密码都会被判错，程序直接以退出码 1 报错 |
| 提示「ZIP 归档不完整：缺少中央目录结束记录」 | ZIP 尾部被截掉（EOCD 丢失），常见于下载中断。重新下载/补全文件；此时任何密码都会被判错，程序直接以退出码 1 报错 |
| 提示「RAR 归档不完整（疑似被截断）」 | RAR 块链在末尾断开：文件被截断或尾卷缺失（SFX/夹带数据按扫描到的起点走块链）。重新下载/补全文件；此时任何密码都会被判错，程序直接以退出码 1 报错 |
| 没有安装 7-Zip | 程序自带内嵌 `7z.dll`；也可 `-lib` 指定自己的 dll |

## 14. 结果文件

需要保存时生成 `<压缩包名>[results].txt`，包含压缩包信息、测试结果与密码行
（未加密 / 找到 / 未找到三态）。批量模式开始前统一询问一次。

后缀是直接追加在原文件名之后（不是替换扩展名），例如：

```text
D:\test\Secret.7z          →  D:\test\Secret.7z[results].txt
D:\test\Secret.zip.001     →  D:\test\Secret.zip.001[results].txt
```

这样同一目录下多个同名压缩包（不同扩展名/分卷）的结果文件不会互相覆盖，
也不会把 `.txt` 顶替掉原本的扩展名而看不出对应哪个包。

结果文件只追加行、不改既有行序：找到密码时附解压行（`已解压 N 个文件到 …`）；走回退阶梯时附阶段轨迹（逐阶段名称/状态/尝试数/耗时）；`-Expect` 校验不一致时附校验行。批量汇总表新增「阶段」列。另见 §6 的失败清单 `aptt-failures.jsonl`（与结果文件分开，只记失败/异常包）。

## 15. 配置文件与运行日志

### 15.1 `-Config` 配置文件

只认显式路径（不自动发现当前目录的 aptt.json）；路径类字段相对**配置文件所在目录**解析；
含未知键直接报错——拼错一个键名若被静默忽略，用户会以为策略生效了，实际跑的还是默认值。
允许 `//` 注释与尾逗号。

```json
{
  "dict": ["dicts", "D:/wordlists/common.txt"],
  "dictOrder": "hitrate",
  "exclude": ["*Header*", "*.bak"],
  "ext": "7z,zip",
  "fileList": "batch/list.txt",
  "log": "logs/run.tsv",
  "json": "logs/ledger.json",
  "failureLog": "logs/failures.jsonl",
  "effort": "standard",
  "strictExitCodes": true
}
```

| 键 | 等价参数 | 说明 |
|----|----------|------|
| `dict` | `-D` | 字符串数组；文件或目录 |
| `dictOrder` | `-DictOrder` | `given` / `name` / `size` / `hitrate` |
| `exclude` | `-Exclude` | 字符串数组，多个模式逐条生效 |
| `ext` | `-Ext` | 逗号或分号分隔 |
| `fileList` | `-FileList` | 清单文件路径 |
| `log` | `-Log` | 运行日志路径 |
| `json` | `-Json` | 账本路径 |
| `failureLog` | `-FailureLog` | 失败清单路径 |
| `effort` | `-Effort` | `quick` / `standard` / `deep` |
| `strictExitCodes` | `-StrictExitCodes` | 布尔 |
| `dictHistory` | — | 命中率历史文件，默认 `%LOCALAPPDATA%\ArchivePasswordTestTool\dict-history.json` |

命令行显式给出的值永远压过配置；一次性的候选参数（`-p`/`-Mask`/`-Range`/`-Incremental`/`-Builtin`）
刻意不进配置——把一次性候选写进文件，很快就会出现「配置里躺着三个月前的密码」。

### 15.2 `-DictOrder hitrate` 与命中率历史

`hitrate` 按历史命中率降序排字典，未知命中率排最后（同率按文件名）。数据来自
`dict-history.json`：每份参与过的字典记一次 `runs`，密码命中 `wordlist` 阶段时回溯该密码
实际出现在哪份字典里，只给那份记 `hits`。所以命中率 = `hits / runs`，多跑几次会逐渐收敛。

**只有选择 `hitrate` 时才读写这个文件**，其余顺序完全不碰；删掉它等于清空历史（排序退化为按文件名）。

### 15.3 `-Log` 运行日志

UTF-8、无 BOM、制表符分隔、**跨运行追加**（不覆盖历史）：

```text
# ArchivePasswordTestTool	2.7.0	2026-12-11T10:00:00Z	archives=120	strictExitCodes=True	effort=standard	scan=False
2026-12-11T10:00:03Z	found	Secret.7z	1	0.011	wordlist	Correct123!	
2026-12-11T10:00:05Z	not-found	Other.zip	2500000	812.400	wordlist		
# done	2026-12-11T10:13:20Z	found=1	notFound=1	skipped=0	mismatch=0	error=0	scanned=0
```

字段：时间 / 状态（与账本同一口径）/ 文件名 / 尝试数 / 耗时（秒）/ 阶段 / 密码 / 原因。
密码默认明文记录（与结果文件、失败清单一致，加 `-RedactPasswords` 后为 `<redacted>`），注意保管。写失败只在首次提示，不中断测密。

列数是固定 8 段（脚本按列取值，不随版本增减）：`-Resume` 跳过的目标也照常记一行，
其中「尝试数」是**该目标的累计值**（含上一轮），因此这类行与「这一轮真跑过」在日志里无法区分——
需要区分就查账本的 `targets[].resumed`。

### 15.4 `-Scan` 只读扫描

`-Scan` 只打开归档头做探测，不建字典、不测密码、不解压、不写失败清单；输出以 `[scan]` 开头，
留在主屏（不进备用屏），可直接管道 grep。配合 `-Json` 时账本 `status=scanned`、`counts.scanned` 计数；
配合 `-Log` 时同样逐包记一行。`-StrictExitCodes` 下扫描错误返回 `3`，否则恒为 `0`。

```text
ArchivePasswordTestTool.exe -Scan -F D:\inbox -Ext 7z,zip -Json scan.json
```

### 15.5 `-Resume` 断点续跑

长批次被打断（Ctrl+C、断电、机器重启）后，重跑整批等于把已经跑完的几十亿次尝试再做一遍。
`-Resume` 让工具按上一次的账本接着跑：

```text
ArchivePasswordTestTool.exe -D D:\dicts -F D:\inbox -Json run.json
# 中断后……
ArchivePasswordTestTool.exe -D D:\dicts -F D:\inbox -Json run.json -Resume
```

跳过规则（全部由账本里的内容级指纹决定，不看命令行是否「看起来一样」）：

| 账本里上一轮的状态 | `-Resume` 的行为 |
|------|------|
| `found`，且归档身份一致 | 整包跳过：不测密、不写 `<名称>[results].txt`、不计入命中率；账本里该目标标 `resumed: true`，密码与阶段轨迹原样带回 |
| `found`，但归档身份不一致（同路径换了内容/分卷变动） | 旧结论不复用，按新目标重新测密，并提示归档与账本不一致 |
| `not-found`，且任务清单、归档身份、阶段输入指纹全部一致 | 已 `Exhausted` 的阶段跳过，只跑没跑完的；被跳过的阶段会补回账本，**尝试数累加**（所以「已测试」是含上一轮的总量） |
| `not-found`，但字典内容/候选参数/阶段目录变了 | 阶段全部重跑（阶段跳过失效），仍会跳过身份一致的已 `found` 目标 |
| `timeout` / `error` | 阶段全部重跑：超时是被预算截断，错误可能崩在某个阶段中间 |
| 旧版账本（无 `schemaVersion: 2`） | 仅作历史记录参考：不跳过任何目标或阶段，全部重跑并写成新格式 |
| 账本不存在 / 无法解析 | 降级为新批次正常跑完，并在开头提示原因 |

`-Resume` 必须配 `-Json`（续跑的依据就是账本），缺了在参数阶段直接报错。续跑校验分三层，任一层缺失或不一致一律重跑（fail-closed）：

1. **归档身份 `targetIdentity`**：整文件的内容 SHA-256；分卷归档是「卷文件名 + 长度 + 卷内容」按顺序的摘要，`volumes` 同步记录卷清单。替换文件、替换任意一卷、缺卷都会失配。
2. **任务清单 `manifest`**：阶段目录版本 `stageCatalogVersion`、候选计划指纹 `candidatePlanFingerprint`（掩码/字符集/数字范围/增量参数/规则/内置库/effort/阶梯开关等）、字典内容摘要 `dictionarySetFingerprint`（流式读取每份字典内容后的 SHA-256，同长度同时间戳只改内容也能识别）。
3. **阶段输入 `stages[].stageId` + `inputFingerprint`**：只认 `Exhausted` 且带稳定阶段 ID 与输入指纹的记录，逐阶段与本轮生成的阶段比对，一致的才跳过。

旧的 `dictionaryFingerprint`（路径+长度+写入时刻）仅保留为兼容/展示字段，不再作为跳过依据。

粒度只到**目标 × 阶段**，不做逐密码偏移：候选生成不完全可复现（增量源依赖运行时参数、日期源依赖当前年份），
逐候选续跑要额外维护一套游标状态，而阶段级的代价只是「该阶段重跑一次」。

> **换包重测**：直接覆盖同名归档后带 `-Resume` 重跑即可——身份不一致会自动重测，无需换 `-Json` 路径。

续跑那一轮的结果卡片里「已测试」是**本次**实际尝试数（可能为 0，全部阶段都被跳过了）；
账本里的 `targets[].attempts` 才是该目标的**累计**尝试数（含上一轮）。两个数不一致是正常的。

两个组合要注意：`-Resume` 与 `-Scan` 一起给时续跑不生效（扫描不测密，也没有阶段可跳过）；
整包跳过的目标**不会重新解压**——上一次没开 `-Extract` 而这次想解压，需要去掉 `-Resume` 重跑该包；
`-Expect`/`-ExpectFile` 也不会对整包跳过的目标重新校验（它的密码上一轮就已经定性为命中）。
