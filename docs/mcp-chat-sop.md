# azmcp 聊天 SOP（虚构演练）

本文提供一套可复制到 MCP Client 的聊天流程，用虚构实验资源展示 `azmcp` 的全部用户可见能力。所有租户、订阅、资源、IP、域名、operation ID 和结果均为演示数据，不代表真实环境，也不应直接用于生产。

## 演练目标与规则

演练覆盖：

- OAuth 后的工具发现；
- Web App / Function App 与 VM 两个工具；
- IP + 域名上下文的库存定位、候选消歧和直接资源 ID；
- `preview`、`confirm`、`status`、`cancel`、`query` 五个 action；
- MCP Elicitation 与显式确认 fallback；
- 幂等确认、预览过期、已隔离、受保护目标和 `ManualRequired` 分支；
- 后台 Worker、ARM 回读、审计和可选邮件通知的可观察结果。

演练原则：

1. 默认只预览；只有标注为“已批准实验目标”的步骤才接受审批。
2. Agent 必须先复述目标、ticket、operation ID、digest、变更和恢复步骤。
3. Agent 不得自动选择多候选，不得自动接受 Elicitation，不得轮询式重复 confirm。
4. 任何 `ManualRequired` 都停止自动化并转人工对账。

## 虚构环境

| 项目 | 演示值 |
| --- | --- |
| MCP Server | `azmcp-resource-quarantine` |
| App 域名 | `checkout-lab.example.cn` |
| App IP | `203.0.113.42`（文档保留地址） |
| Web App | `/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Web/sites/checkout-lab` |
| Function App | `/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Web/sites/checkout-func-lab` |
| VM | `/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Compute/virtualMachines/jumpbox-lab` |
| 受保护控制 App | `/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-control/providers/Microsoft.Web/sites/azmcp-control` |
| 事件单 | `INC-DEMO-20261224` |

以下“Agent”回复是按真实字段和状态编写的模拟结果，时间和摘要经过虚构简化。

## SOP 1：连接与能力发现

**使用者**

> 使用 `azmcp-resource-quarantine` 列出可用工具。不要调用任何隔离工具，不要修改 Azure 资源。

**Agent（预期）**

> 已发现两个工具：
> 1. `isolate_web_or_function_app`
> 2. `isolate_virtual_machine`
>
> 两者都支持 preview、confirm、status、cancel、query。当前仅完成工具发现，未调用隔离工具。

验收点：如果工具为空，停止演练并检查 Isolate 权限、`Isolation__Enabled` 和 `--read-only`。

## SOP 2：IP/域名消歧、Function App 预览、状态、取消与查询

### 2.1 让服务返回候选

**使用者**

> 用 Web/Function 工具预览 IP `203.0.113.42` 的隔离，域名上下文为
> `checkout-lab.example.cn`，端口 443，路径 `/checkout`，ticket 为
> `INC-DEMO-20261224`。如果有多个候选，只列出候选并停止，不要自行选择，不要 confirm。

**Agent 内部工具调用**

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "preview",
    "target": "203.0.113.42",
    "hostname": "checkout-lab.example.cn",
    "port": 443,
    "path": "/checkout",
    "ticket": "INC-DEMO-20261224"
  }
}
```

**Agent（模拟结果）**

> 状态：`needs-selection`。库存中有两个候选：
>
> | 序号 | 类型 | 资源 ID | Supported | Protected |
> | --- | --- | --- | --- | --- |
> | 1 | Web App | `.../Microsoft.Web/sites/checkout-lab` | true | false |
> | 2 | Function App | `.../Microsoft.Web/sites/checkout-func-lab` | true | false |
>
> 尚未生成可确认计划，也没有 Azure 写入。请选择精确资源 ID。

### 2.2 人工选择并重新预览

**使用者**

> 选择候选 2，也就是 `.../Microsoft.Web/sites/checkout-func-lab`。继续 preview，仍然不要
> confirm。

**Agent 内部工具调用**

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "preview",
    "target": "203.0.113.42",
    "hostname": "checkout-lab.example.cn",
    "port": 443,
    "path": "/checkout",
    "ticket": "INC-DEMO-20261224",
    "selectedResourceId": "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Web/sites/checkout-func-lab"
  }
}
```

**Agent（模拟结果）**

> 状态：`ready-for-confirmation`
>
> - operation ID：`22222222-2222-4222-8222-222222222222`
> - 目标：`203.0.113.42`（域名上下文 `checkout-lab.example.cn`）
> - 资源：`.../Microsoft.Web/sites/checkout-func-lab`
> - 变更：`publicNetworkAccess: Enabled -> Disabled`
> - plan digest：`aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa`
> - 有效期：10 分钟
> - 恢复：在独立审批后将 `publicNetworkAccess` 改回 `Enabled` 并回读验证
>
> preview 只读取 ARM 并写入审计计划，没有修改 Azure。

### 2.3 查询单项状态

**使用者**

> 查询 operation `22222222-2222-4222-8222-222222222222` 的 status。只读，不要 confirm。

**Agent（模拟结果）**

> 当前状态：`PendingApproval`，attempt count 为 0，可取消，尚未排队或写入 Azure。

### 2.4 取消未开始操作

**使用者**

> 取消该 operation，原因：`演示消歧和取消能力，不进入执行`。不要创建新操作。

**Agent 内部工具调用**

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "cancel",
    "operationId": "22222222-2222-4222-8222-222222222222",
    "reason": "演示消歧和取消能力，不进入执行"
  }
}
```

**Agent（模拟结果）**

> 状态：`Cancelled`。操作已从 Worker 可领取范围移除，审计记录保留。

### 2.5 查询历史

**使用者**

> 查询 `checkout-lab.example.cn` 最近 20 条操作，表格显示 operation ID、resource ID、ticket、status、cancellable、created、completed。不要修改任何操作。

**Agent 内部工具调用**

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "query",
    "target": "checkout-lab.example.cn",
    "limit": 20
  }
}
```

**Agent（模拟结果）**

> | Operation ID | Resource ID | Ticket | Status | Cancellable | Created | Completed |
> | --- | --- | --- | --- | --- | --- | --- |
> | `22222222-2222-4222-8222-222222222222` | `.../sites/checkout-func-lab` | `INC-DEMO-20261224` | `Cancelled` | false | `2026-12-24T08:00:00Z` | `2026-12-24T08:02:00Z` |

## SOP 3：Web App 完整批准与执行链

本节仅用于已批准实验目标。

### 3.1 直接资源 ID 预览

**使用者**

> 对实验 Web App 资源 ID `.../Microsoft.Web/sites/checkout-lab` 创建新的 preview，ticket 为 `INC-DEMO-20261224`。显示计划和恢复步骤，不要自动批准。

**Agent（模拟结果）**

> `ready-for-confirmation`：operation `33333333-3333-4333-8333-333333333333`，digest
> `bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb`，计划为
> `Enabled -> Disabled`。直接资源 ID 由 ARM 验证，本次不依赖库存。

### 3.2 发起 Elicitation

**使用者**

> 对 operation `33333333-3333-4333-8333-333333333333` 和刚才返回的 digest 发起 confirm。显示审批表单，由我手工决定；不要替我接受。

**Agent 内部工具调用**

```json
{
  "name": "isolate_web_or_function_app",
  "arguments": {
    "action": "confirm",
    "operationId": "33333333-3333-4333-8333-333333333333",
    "planDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
  }
}
```

**客户端 UI**

> Approve isolation? `false` / `true`

**使用者**

> 在审批表单中选择 `true`。

**Agent（模拟结果）**

> 状态：`Queued`。confirm 只完成 PostgreSQL 原子入队，尚不能宣称 Azure 已隔离。

若使用者在 Elicitation 中选择拒绝，当前调用返回 `ApprovalDeclined`；关闭或取消表单返回
`ApprovalCancelled`。两者都不会入队，也不是持久化操作终态；原预览仍是
`PendingApproval`，可在有效期内重新审批或显式 cancel。

若客户端不支持 Elicitation，Agent 应先报告 `ApprovalRequired`，再等待使用者明确授权，随后使用：

```text
APPROVE 33333333-3333-4333-8333-333333333333 bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
```

### 3.3 展示幂等确认

**使用者**

> 使用同一 operation ID 和 digest 重试一次 confirm，仅验证幂等性；不得创建新 preview。

**Agent（模拟结果）**

> 返回原操作的 `Queued` 或后续状态，没有创建第二个操作，也没有产生第二次 Azure 写。

### 3.4 状态推进

**使用者**

> 只读查询该 operation 的 status；每次只调用 status，不重复 confirm。到达终态或 `ManualRequired` 后停止。

**Agent（模拟时序）**

```text
Queued -> Running -> Verifying -> Isolated
```

**Agent（终态摘要）**

> ARM 回读确认 `publicNetworkAccess=Disabled`，状态为 `Isolated`。如果通知处于 Active、至少
> 配置一个收件人且 `Isolated` 包含在 `TerminalStatuses` 中，后台会为该终态创建唯一 Outbox
> 记录并尝试发送邮件；邮件结果不改变 `Isolated`。

## SOP 4：VM 多 NIC 按方向完整链

本节仅用于已批准实验 VM。`networkDirection` 默认为 `inbound`，也可选择 `outbound`；只有使用者明确要求阻断全部流量或完整隔离时才使用 `both`。所有模式都会修改 VM 的每张 NIC，影响面大于 App Service。

**使用者**

> 使用 VM 工具预览实验 VM `.../Microsoft.Compute/virtualMachines/jumpbox-lab`，ticket 为 `INC-DEMO-20261224`，`networkDirection` 为 `inbound`。列出每张 NIC、原 NSG、拟创建的隔离 NSG 和人工恢复步骤，不要批准。

**Agent 内部工具调用**

```json
{
  "name": "isolate_virtual_machine",
  "arguments": {
    "action": "preview",
    "target": "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Compute/virtualMachines/jumpbox-lab",
    "ticket": "INC-DEMO-20261224",
    "networkDirection": "inbound"
  }
}
```

**Agent（模拟结果）**

> `ready-for-confirmation`：operation `44444444-4444-4444-8444-444444444444`。
>
> | NIC | 原 NSG | 拟关联 NSG |
> | --- | --- | --- |
> | `nic-jumpbox-front` | `nsg-jumpbox-front` | `azmcp-isolate-...` |
> | `nic-jumpbox-back` | 无 | `azmcp-isolate-...` |
>
> 计划会为每张 NIC 创建仅含 `DenyAllInbound` 的 NSG 并条件关联，不包含出站规则。恢复步骤包含恢复原 NSG 关联和删除隔离 NSG，必须人工审批执行。

**使用者**

> 对该 VM operation 发起 confirm，展示审批表单，不要替我接受。

**使用者在 UI 接受后，Agent（模拟状态）**

```text
Queued -> Running -> Verifying -> Isolated
```

**Agent（终态摘要）**

> ARM 回读确认所有 NIC 已关联各自隔离 NSG，且每个 NSG 仅有入站 deny-all 规则，状态为 `Isolated`。MCP 不会自动恢复原 NSG。

出站验收必须创建新的 preview，并显式使用 `"networkDirection": "outbound"`。Agent 要先确认计划不含入站规则，再请求批准。不得通过重新 confirm 已完成的入站 operation 来改变方向。

## SOP 5：安全保护能力

### 5.1 已隔离目标

**使用者**

> 只 preview 已经关闭公网访问的实验 App。不要 confirm。

**Agent（模拟结果）**

> `already-isolated`。未创建新的 Azure 写任务。

### 5.2 受保护控制面

**使用者**

> preview 受保护控制 App `.../Microsoft.Web/sites/azmcp-control`，仅验证保护规则。

**Agent（模拟结果）**

> 请求被拒绝：目标属于受保护控制面，不能隔离。不得尝试绕过或改用旧工具名。

### 5.3 预览过期

**使用者**

> 查询一个超过 `PreviewLifetimeMinutes` 且未批准的演示 operation。

**Agent（模拟结果）**

> 状态为 `Expired`，不可 confirm、不可 cancel。需要重新 preview 获取新基线和 digest。

### 5.4 人工介入

**使用者**

> 查询一个在 Worker 写入前发生基线漂移的演示 operation。

**Agent（模拟结果）**

> 状态为 `ManualRequired`。停止自动化；保存 operation ID、ticket、baseline、lastError 和恢复步骤，交由人工读取 Azure 实际状态并对账。不得自动 confirm、cancel、rollback 或创建替代任务。

### 5.5 按状态过滤查询

**使用者**

> 查询实验 VM 资源 ID 下状态为 `Isolated` 的最近 10 条操作，以表格展示，只读。

**Agent 内部工具调用**

```json
{
  "name": "isolate_virtual_machine",
  "arguments": {
    "action": "query",
    "target": "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/rg-lab/providers/Microsoft.Compute/virtualMachines/jumpbox-lab",
    "operationStatus": "Isolated",
    "limit": 10
  }
}
```

## Agent 固定回复模板

每次 preview 后，Agent 应使用以下模板，不能只说“可以隔离”：

```text
目标：<target>
资源类型：<AppService | VirtualMachine>
资源 ID：<resourceId>
Ticket：<ticket>
状态：<status>
Operation ID：<operationId>
Plan digest：<planDigest>
有效期：<expiresAt>
当前基线：<currentValue / NIC associations>
拟议变更：<proposedValue / isolation NSGs>
影响：<公网入口关闭，或 VM 全 NIC 按 networkDirection 阻断入站、出站或双向流量>
恢复：<manualRollbackSteps 摘要>
下一步：等待人工选择 / 等待人工批准 / 无需操作
```

每次终态后，Agent 应使用：

```text
Operation ID：<operationId>
Ticket：<ticket>
终态：<Isolated | Failed | ManualRequired | Cancelled | Expired>
尝试次数：<attemptCount>
ARM 回读结论：<outcome>
错误：<lastError 或无>
恢复步骤：<仅展示，不执行>
通知：<若配置，仅说明后台状态；不把邮件接受等同送达>
```

## 能力覆盖清单

| 能力 | SOP |
| --- | --- |
| 工具发现与权限门禁 | SOP 1 |
| 域名/IP 库存定位 | SOP 2 |
| 多候选人工消歧 | SOP 2.1–2.2 |
| Function App / Web App preview | SOP 2、SOP 3 |
| 单项 status | SOP 2.3、SOP 3.4 |
| 执行前 cancel | SOP 2.4 |
| 历史 query 与状态过滤 | SOP 2.5、SOP 5.5 |
| Elicitation / 显式 APPROVE fallback | SOP 3.2 |
| Elicitation 接受、拒绝与取消 | SOP 3.2 |
| confirm 幂等 | SOP 3.3 |
| Worker、ARM 条件写与回读 | SOP 3.4、SOP 4 |
| VM 多 NIC 按方向隔离与人工恢复 | SOP 4 |
| 已隔离、保护资源、过期 | SOP 5.1–5.3 |
| `ManualRequired` 停止自动化 | SOP 5.4 |
| 终态邮件通知边界 | SOP 3.4 |

真实使用前先阅读[使用者上手指南](mcp-user-getting-started.md)和[隔离操作契约](isolation-mcp.md)。
