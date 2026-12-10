# ProofServer：在线共享服务的参考实现

这是 [在线共享协议](../../docs/ONLINE-SHARE-PROOF.md) 的**最小服务端**：一个 id 对应一个密码，
提交时必须付出一份内存硬工作量证明。它的用途是让协议能被真正跑通、被对照，不是生产级服务。

## 跑起来

```text
dotnet run --project tools\ProofServer -c Release -- --url http://127.0.0.1:8080/ --store passwords.json
```

```text
监听 http://127.0.0.1:8080/，密码库 D:\...\passwords.json（已有 0 条）
Ctrl+C 结束
```

然后让客户端指向它：

```text
ArchivePasswordTestTool.exe -D dict.txt -F secret.7z -Api http://127.0.0.1:8080/
```

第一次运行：查不到记录 → 本地字典破出来 → 回传（先算 33 s 的工作量证明）→ 落库。
第二次运行同一个包（哪怕字典里没有正确密码）：查询命中，直接优先测试，**不再回传**。

## 它做/不做什么

做：

- `GET ?id=` → `200 {"password"}` / `404`
- `POST` → **从请求里的 `header`/`sample` 自己重算 id**（不信任请求里的任何 id），
  用常数内存验过 PoW 才写库，回 `{"id"}`
- 请求体上限 8 MiB、单请求异常只影响该请求、写库用「临时文件 + 原子替换」

不做（真实部署该补的）：

- 鉴权、限流、审计、TLS 终止
- 并发写队列（现在每次变更同步写盘，够参考用）
- 负票（`result=wrong`）的统计与降权
- 多实例/共享存储

## 为什么直接链接客户端源码

服务端需要 canonical 序列化、id 计算和 PoW 校验，这三件事**必须与客户端逐字节一致**。
`ProofServer.csproj` 用 `<Compile Include="..\..\ArchivePasswordTestTool\Proof\*.cs" />` 只链接
那 8 个文件，而不是引用整个 Exe 项目（那会把 7-Zip 互操作、COM、UI 全拖进来）。

这样两端永远是同一份实现——「各写一遍然后慢慢漂移」是本协议最怕的故障：
算错不会有报错，表现只是 100% 查不中。
