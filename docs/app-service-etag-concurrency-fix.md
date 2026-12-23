# App Service 隔离 ETag 与竞态安全修复说明

本文记录 `fix/etag-cas-safety` 分支相对基线提交 `4dbb49b` 的修复，供主线维护者评审、合并和后续演进时参考。

对应提交：

- `4d709b2` `chore: pin cryptography dependency`
- `d9a4fd7` `fix: harden non-atomic isolation reconciliation`

## 为什么要改

这次修复同时处理两个相关问题：ETag 表示不兼容，以及把 Azure App Service `If-Match` 当成可靠 CAS（Compare-And-Swap）所形成的竞态风险。

### 1. ETag 既可能带引号，也可能不带引号

App Service ARM 响应中的 ETag 可能出现在强类型响应头，也可能只存在于原始响应头；其值可能是裸值，也可能已经带双引号。旧处理如果直接拼接引号，会产生重复引号；如果只读取强类型属性，又可能把实际存在的 ETag 误判为空。

错误的 ETag 会导致以下问题：

- 预览无法生成，或生成的条件请求值不正确；
- 预览摘要没有绑定真实基线；
- Worker 无法可靠判断预览后资源是否发生变化；
- 裸值、已引号值、弱 ETag 和多值 ETag 的行为不一致。

### 2. Azure App Service 没有提供本流程可依赖的服务端 CAS

Azure China 的真实验证表明：对 `Microsoft.Web/sites` 发送错误的 `If-Match`，请求仍可能返回 HTTP 200 并修改 ETag。因此，客户端可以继续发送 `If-Match` 作为兼容信息，但不能把它视为 Azure 已经原子拒绝了并发写。

如果仍按“条件 PATCH 一定具备 CAS”设计，就存在以下风险：

- 预览之后、PATCH 之前，其他主体修改资源，旧计划仍继续执行；
- PATCH 返回错误或连接中断后，自动重试可能重复写入；
- Worker 崩溃时，无法区分“尚未开始写”和“写请求已经发出但结果未知”；
- 升级前批准的旧任务没有接受新的非原子风险语义，却可能在升级后继续执行；
- 同一资源上的多个任务可能交错，导致账本状态和 Azure 实际状态不一致。

## 设计结论

本修复没有伪造一个并不存在的原子 CAS，而是明确采用保守的非原子协调模型：

- 默认 `Isolation__ConcurrencyMode=disabled`，必须显式启用 `single-writer-reconcile` 才允许生成可执行计划；
- 依赖外部治理保证同一托管身份是唯一写入者；
- 用 ETag、基线哈希和计划摘要绑定预览时看到的状态；
- PATCH 前连续读取两次，只有两次结果一致才继续；
- PATCH 后以 ARM 回读结果为准；
- 写结果未知时不自动重试，而是进入 `ManualRequired`；
- 从 `Running` 进入 `Verifying` 后不再自动重领，避免对可能已经发出的写请求重复执行；
- 任何摘要不匹配或升级前旧计划都在 ARM 访问前停放。

这不是把非原子流程包装成原子流程，而是把不能消除的风险显式化、约束化并留给人工对账。

## 具体改了什么

### ETag 读取和规范化

`AppServiceIsolationExecutor` 现在：

- 同时检查强类型 ETag 和原始 `ETag` 响应头；
- 接受合法的裸强 ETag，并统一规范化为带双引号的形式；
- 保留已经正确引号的强 ETag，不重复加引号；
- 拒绝弱 ETag、多值 ETag、空值和非法格式；
- PATCH 只发送经过验证的 ETag，并保持 PATCH body 仅包含 `properties.publicNetworkAccess=Disabled`。

这样解决了引号兼容问题，同时避免为了“兼容”而接受语义含糊的 ETag。

### 计划摘要和批准语义

新增 `IsolationPlanDigest`，把摘要算法从服务私有实现中提取为共享逻辑。摘要绑定：

- 操作 ID、库存代次、调用者、目标及请求上下文；
- 工单、资源 ID、变更字段；
- 基线哈希和规范化 ETag；
- 目标值和过期时间。

Worker 会从持久化操作重新计算摘要。摘要不匹配的任务在任何 ARM 读取或写入前进入 `ManualRequired`。这同时阻止篡改任务和升级前未绑定 ETag 的旧批准任务直接执行。

显式确认文本统一为：

```text
APPROVE NON-ATOMIC <operation-id> <plan-digest>
```

MCP 显式确认、MRTR 表单和服务端校验使用同一语义，不再根据运行时配置退回旧的 `APPROVE` 文本。输入中的大写十六进制摘要会先规范化为小写，避免 MRTR request state 因大小写产生不必要的 409。

### Worker 竞态处理

Worker 的执行顺序调整为：

```mermaid
sequenceDiagram
    participant PG as PostgreSQL
    participant W as Worker
    participant ARM as Azure ARM

    W->>PG: 领取 Queued/可重领的 Running
    W->>W: 校验保护资源、模式和计划摘要
    W->>ARM: 第一次读取基线
    W->>ARM: 第二次读取基线
    alt 两次读取不一致或已漂移
        W->>PG: ManualRequired，不写 Azure
    else 已经 Disabled
        W->>PG: Isolated，不重复 PATCH
    else 两次读取一致
        W->>PG: Running -> Verifying
        W->>ARM: 非原子 PATCH（发送 If-Match，但不依赖 CAS）
        W->>ARM: 回读实际状态
        alt 回读为 Disabled
            W->>PG: Isolated
        else 结果未知或状态不符
            W->>PG: ManualRequired，不自动重试
        end
    end
```

关键变化包括：

- 检查 ARM 返回的资源 ID，防止把不同资源的响应当作目标资源；
- 当前状态已经是 `Disabled` 时按结果导向完成，不重复 PATCH；
- 基线哈希、原值、站点状态或 ETag 漂移时停止；
- 第二次读取必须和第一次读取一致；
- 只有持有有效租约并成功进入 `Verifying` 才发送 PATCH；
- PATCH 报错后先回读：已经 `Disabled` 则完成，否则进入 `ManualRequired`；
- PATCH 开始后不再自动重试；只允许写前的瞬时读取错误做有界退避重试；
- 对 404、永久读取失败、最大重试次数和未知写结果分别记录明确终态。

### PostgreSQL 状态机

`PostgresIsolationRepository` 的状态转换同步收紧：

- `Verifying` 不再参与自动重领或重新排队；
- `CompleteAsync` 允许持有租约的 `Running` 或 `Verifying` 进入终态；
- `RequeueAsync` 仅允许 `Running`，不能把已经进入写意图阶段的任务退回队列；
- `ManualRequired` 会阻塞同一资源的后续任务，直到运维人员完成 Azure 对账并按数据库管理流程关闭该记录；
- 同资源领取继续使用事务、`FOR UPDATE SKIP LOCKED` 和 advisory lock 协调。

### 配置、基础设施和身份说明

新增并贯通 `Isolation__ConcurrencyMode`：

- 默认值为 `disabled`；
- 唯一可写模式为 `single-writer-reconcile`；
- Bicep、App Service 设置、运行时设置校验和测试保持一致。

当前 Worker 运行在 MCP App Service 进程中，和控制服务使用同一个 hosting managed identity。文档已统一为“单用途 control/worker hosting identity”，不再暗示存在第二个实际未使用的 Worker 身份。

组织级角色仍可能覆盖控制 App Service，因此 `Isolation__ProtectedResourceIds` 是应用级保护，不是 Azure RBAC 拒绝。单写者假设还要求其他主体和流水线在写模式启用期间不要修改受管目标的 `publicNetworkAccess`。

### 安全依赖

`Microsoft.Bcl.Cryptography` 固定为 `10.0.16`，并作为显式包引用加入服务项目，避免由传递依赖解析到不符合安全基线的版本。

## 涉及文件

### 生产代码和配置

| 文件 | 作用 |
| --- | --- |
| `src/Azmcp.Server/Services/AppServiceIsolationExecutor.cs` | 严格读取、规范化和发送 ETag。 |
| `src/Azmcp.Server/Services/IsolationPlanDigest.cs` | 共享的新计划摘要算法。 |
| `src/Azmcp.Server/Services/IsolationService.cs` | 预览绑定 ETag，统一 `NON-ATOMIC` 确认。 |
| `src/Azmcp.Server/Services/IsolationOperationProcessor.cs` | 双读、漂移检查、`Verifying`、写后对账和未知写不重试。 |
| `src/Azmcp.Server/Services/PostgresIsolationRepository.cs` | 收紧领取、完成、重排和同资源阻塞条件。 |
| `src/Azmcp.Server/Services/IsolationSettings.cs` | 并发模式常量、加载和校验。 |
| `src/Azmcp.Server/Commands/IsolateCommand.cs` | MCP/MRTR 的非原子提示和确认文本。 |
| `src/Azmcp.Server/Models/IsolateOptions.cs` | 确认摘要小写规范化。 |
| `src/Azmcp.Server/appsettings.json` | 默认关闭写模式。 |
| `Directory.Packages.props`、`src/Azmcp.Server/Azmcp.Server.csproj` | 固定安全依赖。 |
| `infra/control-plane/main.bicep` | 暴露并校验并发模式参数。 |
| `infra/control-plane/modules/control-app-service.bicep` | 写入 App Service 并发模式设置。 |

### 测试

| 文件 | 新增或扩展的覆盖 |
| --- | --- |
| `tests/Azmcp.Server.Tests/AppServiceIsolationExecutorTests.cs` | 裸/引号 ETag、弱 ETag、多值和非法值。 |
| `tests/Azmcp.Server.Tests/IsolationOperationProcessorTests.cs` | 双读竞态、资源错配、旧摘要、租约丢失、未知写和同向结果。 |
| `tests/Azmcp.Server.Tests/IsolationServiceTests.cs` | ETag 摘要绑定、非原子确认、模式切换和批准行为。 |
| `tests/Azmcp.Server.Tests/IsolateOptionsTests.cs` | 大写摘要规范化。 |
| `tests/Azmcp.Server.Tests/HttpProtocolTests.cs` | MRTR request state 与非原子确认协议。 |
| `tests/Azmcp.Server.Tests/IsolateCommandTests.cs` | 工具输出和确认文本。 |
| `tests/Azmcp.Server.Tests/IsolationSettingsTests.cs` | 默认关闭、合法和非法并发模式。 |

### 运维和架构文档

以下文档同步了默认关闭、非原子边界、单用途身份、确认文本、升级停放以及写后不重试语义：

- `docs/configuration.md`
- `docs/control-plane-deployment.md`
- `docs/isolation-mcp.md`
- `docs/isolation-target-deployment.md`
- `docs/organization-rbac.md`
- `docs/project-map/flows.md`

## 这么改的好处

1. **解决 ETag 引号兼容**：裸值和已引号值进入同一规范形式，避免重复引号和误判缺失。
2. **不再依赖虚假的 Azure CAS 保证**：设计和真实 Azure 行为一致，不把 HTTP 头存在等同于原子并发控制。
3. **减少误写窗口**：摘要绑定、两次读取和 PATCH 前租约转换共同缩小预览后漂移仍被执行的概率。
4. **避免重复破坏性写入**：写结果未知后不重发，`Verifying` 也不自动重领。
5. **结果可解释、可对账**：只有 ARM 回读为 `Disabled` 才记录 `Isolated`；其他不确定结果显式进入 `ManualRequired`。
6. **升级更安全**：旧计划不能静默继承新的非原子执行权限，必须重新预览和批准。
7. **部署默认更保守**：未显式配置写模式时只能读取和检查，不生成可执行计划。
8. **主线影响集中**：没有新增数据库迁移，也没有另起 Worker 项目；修改集中在现有执行器、服务、处理器、仓储和配置边界。

## 代价和剩余边界

主线合并时需要明确接受以下事实：

- `single-writer-reconcile` 仍然不是原子 CAS；双读只能降低竞态窗口，不能从根本上消除外部写入者；
- 单写者约束需要 Azure RBAC、身份用途和运维流程共同执行；
- `ManualRequired` 会主动阻塞同资源后续任务，这是避免未知写被覆盖的安全选择；
- 运维人员必须以 Azure 当前状态为事实来源完成对账，不能只看 PostgreSQL 历史终态；
- `If-Match` 仍被发送，但只用于兼容和观测，不能作为安全边界；
- 自动恢复仍未实现，恢复命令只作为人工步骤存档和返回。

## 验证结果

分支验证结果：

- .NET 10 / Microsoft.Testing.Platform：173 项测试全部通过，0 失败，0 跳过；
- `dotnet format ... --verify-no-changes` 通过；
- Release 发布通过，输出顶层 33 个文件；
- 服务项目和测试项目的直接及传递依赖漏洞扫描均为 0；
- `git diff --check` 通过；
- 本地 PostgreSQL 状态机验证通过；
- Azure China 两个测试目标验证了 ETag 读取和错误 `If-Match` 仍返回 200 的服务端行为；验证后两个目标保持 `publicNetworkAccess=Enabled`，HTTPS 返回 200，未执行获批范围外的真实隔离写入。

## 主线合并建议

1. 同时合并两个提交，不要只摘取 ETag 规范化而遗漏非原子安全模型或依赖固定。
2. 先以 `Isolation__ConcurrencyMode=disabled` 部署。
3. 检查升级前的 `Queued`、`Running`、`Verifying` 和 `ManualRequired` 记录；旧摘要任务必须停放并人工对账。
4. 确认 control/worker hosting identity 是受管目标的唯一写入者，并配置完整的 `Isolation__ProtectedResourceIds`。
5. 重新创建 preview，使用新的 ETag 绑定摘要和 `APPROVE NON-ATOMIC` 文本批准。
6. 仅在批准的非生产目标完成一次端到端验收后，再考虑启用 `single-writer-reconcile`。
