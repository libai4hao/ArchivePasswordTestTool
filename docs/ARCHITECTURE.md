# 架构依赖规则

项目保持单个可执行项目与单个测试项目，不拆分多项目、不引入 DI 容器；边界通过目录、命名空间与测试守卫。

## 允许的依赖方向

```text
CLI / Runner / BatchRunner（组合根与流程编排：StagePipeline 负责阶段状态机，CandidateExecutionService 负责单阶段执行）
        ↓
Core（纯策略与契约：阶段过滤、执行规划、失败分类）
        ↓
基础设施适配：Interop / Formats / Hashcat / Candidates / Proof / Services 工具
```

- `ArchivePasswordTestTool/Core`（命名空间 `ArchivePasswordTestTool.Core`）只允许放纯策略、DTO 与契约：
  - 不得引用 `Spectre.Console`（UI）、`System.Diagnostics`（进程）、`System.Net.Http`（网络）、`File`/`FileStream`/`Directory`（文件系统实现）。
  - 不得引用 `Runner`、`ArchiveContext`、`Sync`、`HashcatRunner`、`MultiProcess`、`Options` 等编排/基础设施类型。
  - 输入参数由调用方整理为显式值对象或委托，不在 Core 内读环境变量、控制台或磁盘。
- 基础设施模块（`Hashcat`、`MultiProcess`、`Upgrade`、`Online`/`Sync`、解压）依赖 Core 契约，不反向依赖 `Runner`。
- `Runner` 只做组合与状态持有，不再新增直接策略分支；阶段过滤/预算/迁移走 `Core/StagePipeline`，单阶段候选执行走 `Services/CandidateExecutionService`（复用 `Planner`），新策略优先进 Core 并附单测。

## 失败分类契约

- 异常到稳定分类的映射放在 `Core/FailureClassifier.cs`，只按异常类型判断，不解析本地化消息。
- `TestOutcome.FailureKind` 为内部机器可读字段；用户可见文本仍走 `TestOutcome.Error`，二者互不替代。
- 新增异常类型时同步更新分类器与 `FailureClassifierTests`。

## 守卫测试

- `ArchivePasswordTestTool.Tests/ArchitectureTests.cs`：
  - 反射检查 `Core` 命名空间类型的字段/属性/构造参数/方法签名不得出现禁止的基础设施类型。
  - 文本扫描 `ArchivePasswordTestTool/Core/*.cs` 不得使用禁止的 API/类型（注释已剔除）。