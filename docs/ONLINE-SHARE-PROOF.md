# 在线共享防伪：验证材料、id 与工作量证明

本文是**协议**说明（为什么这样设计、两侧必须逐字节一致的地方在哪）。行为细节与实测数字在
[`DEVELOPMENT.md`](DEVELOPMENT.md) 的「在线服务契约」「在线共享防伪」两节，代码以
`ArchivePasswordTestTool/Proof/` 为准。

> 现状：客户端已实现完整协议，服务端**尚未部署**（`ServiceEndpoints.DefaultOnlineServiceUrl` 是占位地址）。
> 参考实现 `tools/ProofServer` 2.12.3 起仅作为**本机回环地址**协议对照/联调工具（禁止公网部署），
> 公网服务端需要额外的鉴权、限流、审计、独立验密与事务存储，尚不在本仓交付范围内。

## 1. 要解决的问题

旧契约的索引键是**整文件 SHA-256**，两个毛病都很实在：

- 客户端要把几十 GB 的包整个读一遍才能查一次；
- 任何能写入该索引的人都能用一个错误密码覆盖别人的记录（旧参考服务端按 id 单记录覆盖，`ok`/`wrong` 都能盖掉原值）。

新契约把键换成**从归档结构里取出的验证材料算出的 id**，并要求提交方附带一份**内存硬工作量证明**。
于是：客户端只读归档头（≤1 MiB + 1056 B），**仅凭 id 不能投毒**——必须持有归档材料或能算出同一 id 才能提交；
每次提交都要付出 4 GiB 内存 × 数十秒的 PoW 成本。但这**不是**不可伪造的权威：持有归档材料的人仍可付出成本提交
任意候选密码（`ok` 或 `wrong`），服务端无法独立验证密码正确性。因此参考实现采用**候选 + 票数模型**：
每次提交只给 `(id, password)` 对应候选的 `okVotes` 或 `wrongVotes` 加一，**绝不覆盖或删除其他候选**；
查询只在 `okVotes ≥ 1` 的候选里按净票数（`ok − wrong`，其次 `okVotes`、`lastSeen`）取首位，负票不能把唯一有
`ok` 票的候选隐藏；每 id 最多保留 8 个候选（满后拒绝新候选）。PoW 通过只说明 `proofStatus = valid`，
候选的 `verification` 永远是 `unverified`，客户端拿到候选后必须经 7z.dll 本地完整解包确认。

## 2. 验证材料

材料 = `format`（u8）+ `header`（≤1 MiB）+ `sample`（≤1056 B）。**与密码无关**，所以能在
知道密码之前算出来，整个测试过程只算一次。

各格式取哪几段字节，见 `DEVELOPMENT.md` 的表格（`ProofMaterialReader` 逐条实现）。三条硬规则：

1. **读多少由结构决定**，不由文件大小决定；超限就放弃提交，**绝不截断**（截断会让两侧算出不同 id）。
2. **没有密文就不提交**：明文归档、空文件条目、未声明大小的加密条目一律返回 `null`。
3. **分卷按逻辑流读**：卷边界会把 `sample` 切断，只读首卷会得到另一个 id。

## 3. canonical 序列化

```
"aptt-proof\0"     11 B  ASCII，第 11 字节是值为 0 的字节
format              1 B  1=7z 2=rar4 3=rar5 4=zipcrypto 5=zipaes
len(header)         4 B  big-endian u32
header              n B
len(sample)         4 B  big-endian u32
sample              m B
```

只有这一处必须两侧逐字节一致：算错的表现是「100% 查不中」而不是报错，极难发现。
序列化写死在 `Proof/ProofCanonical.cs`，并由三个测试向量（`ProofMaterialTests`）逐字节锁住。

## 4. id

```
id = lowercase_hex(SHA-256(canonical))
```

64 个小写十六进制字符。**小写是协议的一部分**，大写会让同一归档得到字符串不同但语义相同的 id。

## 5. 线协议

```text
查询  GET  {base}?id={id}
      200 {"password":"..."}    404 或空 password = 无记录

回传  POST {base}
      {"format":3,"header":"<base64>","sample":"<base64>",
       "password":"...","pow":"<base64>","result":"ok|wrong"}
      2xx {"id":"<服务端重算的 id>"}
```

- 服务端**不从请求里取 id**：它解码 `header`/`sample`，按第 3、4 节自己重算。
- 回传响应里的 `id` 是唯一能暴露「两端规范化实现漂移」的信号；客户端比对不一致会打印
  `OnlineIdMismatch` 告警（否则表现只是查不中，永远发现不了）。
- `result`：`ok` = 本地完整解包成功（客户端仅提交 `ok`，计入对应候选的 `okVotes`）；`wrong` = 负票（计入
  `wrongVotes`，只降低该候选排序，**不会覆盖或删除**已有的 `ok` 记录）；其他取值按 `wrong` 处理。
- 参考服务端的候选记录带 `verification: "unverified"` 与 `proofStatus: "valid"`：前者表示任何人都可以提交候选、
  服务端没有独立验密；后者只表示该票附带的 PoW 验证通过。**PoW 证明的是「付出了内存成本」，不是「密码正确」**。
- 两个功能都是尽力而为：非 2xx、超时、无法提取材料，都只提示并继续本地测密。

## 6. 工作量证明

生产参数（`PowParameters.Production`）：**2²² 块 × 1 KiB = 4 GiB**，4 lane 并行填充，抽查 64 处
（192 个非锚块 + 8 个锚点），1 遍。

```
seed  = "aptt-pow\0" ‖ id ‖ password
B     = Argon2d(seed, blocks = 2²², lanes = 4)        # 4 GiB 内存，填满才可能算对
y₀    = BLAKE2b-256(域 ‖ Merkle 根)
再按 y 链导出 64 个抽查下标，揭示 block[i] / 前驱 / 引用块，各带一条 Merkle 路径
proof = base64(16 B 根 ‖ 200 项 × (1 KiB 块 + 22 × 16 B 路径))   # 约 275 KB
```

两侧成本极不对称，这正是它的意义：

| | 客户端（诚实一次提交） | 服务端（每次提交） |
|---|---|---|
| 内存 | 4 GiB 峰值 | 常数（几 KiB） |
| 时间 | 本机 Debug 实测 **33 s** | 常数内存下重算抽查路径，毫秒级 |
| 频率 | 只在确实要提交密码时算一次 | 每次提交 |

因此**绝不能把这步放进测密循环**，也不能在用户没有配置服务时算它（占位地址下根本不会提交）。
客户端在计算前先打印 `OnlinePowComputing`：几十秒无输出会被当成卡死，这是本功能唯一一处长时间停顿。

**PoW ≠ 正确性**：PoW 只把「批量灌水/覆盖记录」的成本抬到每票 4 GiB × 数十秒，它既不绑定提交者身份，也不验证密码；
客户端查询命中后仍必须用自己的 7z.dll 完整解包确认（见 `Runner.TestOnline`），服务端返回的任何密码都不可直接采信。

## 7. 失败处理

| 情况 | 行为 |
|------|------|
| 无法提取材料 | 灰字提示 `OnlineMaterialUnavailable`，跳过共享，测密照常 |
| 服务未配置 | 灰字提示 `OnlineNotConfigured`，不发请求、不算 PoW |
| 查询无记录 | 灰字提示，继续本地字典 |
| 回传失败（网络/5xx） | 黄色提示，退出码与测密结果不变 |
| 内存不足（4 GiB 分配失败） | 被 `Sync` 捕获成黄色提示，不影响本地结果 |
| 服务端重算 id 不一致 | 黄色告警 `OnlineIdMismatch`，密码已提交但可能查不中 |
| 密码本来就来自服务端 | **不回传**（灰字提示）：那只是把服务端自己写的记录再写一遍，却要付一次 33 s / 4 GiB |

最后一条是相对上游的行为差异：上游会在"查询命中并测试成功"后再回传一次，等于每次缓存命中都白付
一次工作量证明。本仓按 `foundStage == online` 跳过——同一个包第二次运行因此从 30+ 秒降到 0.4 秒（实测）。

## 8. 参考实现

[`tools/ProofServer`](../tools/ProofServer/README.md) 是本协议的**本机参考实现**：候选/票数模型 + JSON 落盘，
`GET ?id=` 查、`POST` 验过 PoW 才给自己的候选加票。它**直接链接**客户端 `Proof/` 的同一份源码
（canonical、id、PoW 校验），两端因此不可能漂移。

**2.12.3 起明确只允许本机回环地址**（`localhost` / `127.0.0.1` / `[::1]`，其他地址启动即退出码 2），
不做公网部署、不接 Kestrel、不做鉴权/TLS 终止/多实例存储；请求侧有流式字节上限 8 MiB、空闲/总时长超时
（5 s / 15 s）、并发上限 32、按 IP 每分 30 次限流、字段长度在 base64 解码前校验（header/sample/password/pow）、
候选每 id 上限 8 个；旧的单密码 `passwords.json` 启动时自动迁移为候选/票数格式。

```text
dotnet run --project tools\ProofServer -c Release -- --url http://127.0.0.1:8080/ --store passwords.json
ArchivePasswordTestTool.exe -D dict.txt -F secret.7z -Api http://127.0.0.1:8080/
```

本机曾实测这条闭环：第一次运行查不到 → 本地破出 → 回传（33 s）→ 落库；
第二次运行同一个包（字典里没有正确密码）→ 查询命中 → 0.4 s 破出、不回传。
2.12.3 的行为与资源限制由 `tools/ProofServer.Tests` 在 CI 守护。

`ServiceEndpoints.DefaultOnlineServiceUrl` 仍是占位地址——本仓不提供可公网部署的服务；本地联调请用 `-Api` 指向上述参考实现。

## 9. 已验证 / 未验证

已验证（本仓）：

- canonical 与 id 的三个文档向量逐字节一致；提取对同一归档幂等；分卷与拼接文件得到同一 id
- 7z（明文头 / 编码头 / `-mhe` / 固实与非固实）、RAR4（数据加密 / `-hp`）、RAR5（数据加密 / `-hp`）、
  ZIP（ZipCrypto / AES）各形态的材料提取
- 端到端：本地 fake 服务端从回传的材料重算 id 并验过生产参数 PoW，客户端查询用的 id 与之一致
- 端到端（真服务端）：`tools/ProofServer` + 真实 exe，首次回传落库、二次运行查询命中且不回传（2.12.3 前的参考实现记录；2.12.3 起参考实现的候选/票数、HTTP 防投毒、超限/超时/并发/限流由 `ProofServer.Tests` 自动验证）
- 生产参数单次证明本机 33 s 通过；`LaneScaling` / `MemoryScaling` / `GrindCostPerAttempt` 等基准未跑

未验证：

- 公网部署形态（TLS 终止、反向代理、账号鉴权、审计、多实例存储）——**明确不在参考实现范围内，禁止直接公网暴露**
- 真实 RAR4 `-ma4` 加密样本（手里 17 个真实 RAR4 都未加密，不产生材料）
- 真实设备/真实网络下的跨机器并发提交压测（参考实现仅有回环地址上的自动测试）

## 10. 兼容性

旧契约（`GET ?hash=` + `POST {"hash","password"}`）**已作废**：客户端与服务端必须成对升级。
两侧 id 不一致时不会有任何报错，只有 `OnlineIdMismatch` 告警和查不中，所以灰度期间必须
同时观察该告警。2.12.3 起参考服务端改为候选/票数存储格式（旧 `passwords.json` 启动时自动迁移），
查询响应仍只带 `{"password"}`、回传响应仍为 `{"id"}`，客户端线协议无需改动。
