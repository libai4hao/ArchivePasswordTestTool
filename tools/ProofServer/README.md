# ProofServer：在线共享协议的**本机**参考实现

这是 [在线共享协议](../../docs/ONLINE-SHARE-PROOF.md) 的最小服务端，用于本机联调协议与回归测试。
**它只允许监听本机回环地址（`localhost` / `127.0.0.1` / `[::1]`），不是可公网部署的服务**：
没有鉴权、账号体系、TLS 终止、独立验密、审计与事务存储，禁止通过反向代理等任何方式暴露到公网。
公网服务不在本仓交付范围内。

## 跑起来

```text
dotnet run --project tools\ProofServer -c Release -- --url http://127.0.0.1:8080/ --store passwords.json
```

```text
监听 http://127.0.0.1:8080/，密码库 D:\...\passwords.json（已有 0 条）
Ctrl+C 结束
```

- `--url` 默认 `http://127.0.0.1:8080/`，只接受回环主机名；传 `http://0.0.0.0:8080/` 或局域网 IP 会直接报错并以退出码 2 结束。
- `--store` 默认当前目录 `passwords.json`；旧版单密码 JSON 启动时自动迁移为候选/票数格式（并立即回写新格式）。

然后让客户端指向它：

```text
ArchivePasswordTestTool.exe -D dict.txt -F secret.7z -Api http://127.0.0.1:8080/ -OnlineLookup -ShareFoundPassword
```

第一次运行：查不到记录 → 本地字典破出来 → 回传（先算约 33 s 的生产参数工作量证明）→ 落库。
第二次运行同一个包（哪怕字典里没有正确密码）：查询命中，直接优先测试并仍由 7z.dll 本地确认，**不再回传**。

## 数据模型：候选 + 票数（防覆盖）

旧参考服务端一个 id 只存一个密码，任何一次提交都能把它盖掉。现在每个 id 保存最多 **8 个候选**：

```text
id → { candidates: [ { password, okVotes, wrongVotes,
                       verification: "unverified", proofStatus: "valid",
                       firstSeen, lastSeen } ] }
```

- `POST` 只给 `(id, password)` 对应候选的 `okVotes` 或 `wrongVotes` 加一，**绝不覆盖/删除其他候选**；
  候选达到 8 个后拒绝新候选（已有候选仍可加票）。
- 查询只返回 `okVotes ≥ 1` 的候选中净票数（`ok − wrong`）最高者，其次 `okVotes`、`lastSeen`；
  仅负票（`wrong`）的候选永远不会被返回；负票只降低排序，不会把唯一有 `ok` 票的候选隐藏。
- `verification` 永远是 `unverified`：服务端不能独立验证密码是否正确；`proofStatus = valid` 只表示该票的
  PoW 校验通过——**PoW 证明提交成本，不证明密码正确**。客户端命中后必须本地完整解包确认。
- 写入采用「临时文件 + 原子替换」；存储文件损坏时启动直接失败（不静默清空）。

## HTTP 行为与资源限制

- `GET ?id=` → `200 {"password":"..."}` / `404`；`POST` → 从请求里的 `header`/`sample` **自己重算 id**
  （不信任请求里的任何 id），验过 PoW 后写库，回 `{"id":"..."}`。
- 每连接一个线程池任务异步处理：慢 `POST` 不阻塞并发 `GET`。
- 请求体流式读取（`RequestBodyReader`）：超过 **8 MiB** 立即停止（`Content-Length` 超限不读正文直接 `413`，
  无长度的 chunked 请求边读边计数、中途超限同样 `413`）；空闲 **5 s** / 总时长 **15 s** 超时后强制断开连接并释放槽位。
- 并发上限 **32**（满回 `503`）；同一来源 IP 每分钟最多 **30** 次 `POST`（超回 `429` + `Retry-After: 60`）。
- 字段长度在 base64 解码**前**检查（超限 `400`）：`header` ≤ (1 MiB+2)/3×4 字符、`sample` ≤ 1056 字节对应 base64、
  `password` ≤ 4096 字符、`pow` ≤ 512 KiB；`format` 必须是已定义的协议枚举值。

## 不做（真实公网服务该补的）

- 任何公网部署能力：TLS 终止、反向代理信任、多实例/共享存储、数据库事务
- 账号鉴权、提交者身份、撤销/封禁、审计日志（当前只在控制台记录 id 前缀/票数/拒绝原因，不记明文密码全文）
- 独立验密（服务端按格式复算密码正确性）
- 来源 IP 之外的限流维度（例如按 id 限流）

## 测试

`tools/ProofServer.Tests`（已加入 `ArchivePasswordTestTool.sln`，CI 以 Release 运行）覆盖 27 项：
密码库防覆盖/负票/净票排序/迁移/损坏/候选上限，HTTP 层防投毒、非法 PoW、未知格式、坏 JSON、
`Content-Length` 与 chunked 超限、超长字段、慢 `POST` 并发不阻塞、超时释放槽位、并发 `503`、限流 `429`、
非回环地址拒绝，以及 `RequestBodyReader` 的限内读取/超限/超时/取消。

## 为什么直接链接客户端源码

服务端需要 canonical 序列化、id 计算和 PoW 校验，这三件事**必须与客户端逐字节一致**。
`ProofServer.csproj` 用 `<Compile Include="..\..\ArchivePasswordTestTool\Proof\*.cs" />` 只链接
那 8 个文件，而不是引用整个 Exe 项目（那会把 7-Zip 互操作、COM、UI 全拖进来）。

这样两端永远是同一份实现——「各写一遍然后慢慢漂移」是本协议最怕的故障：
算错不会有报错，表现只是 100% 查不中。