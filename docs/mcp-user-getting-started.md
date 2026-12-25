# azmcp 使用者上手指南

本文面向通过 VS Code、Copilot Agent 或其他 HTTP MCP Client 使用 `azmcp` 的事件响应人员。服务管理员的部署、数据库迁移和 RBAC 操作不在本文范围内；管理员配置见[配置参考](configuration.md)和[控制面部署](control-plane-deployment.md)。

## 你能做什么

`azmcp` 通过同一个 `/mcp` HTTP 端点公开两个工具：

| 工具 | 目标 | 实际隔离方式 |
| --- | --- | --- |
| `isolate_web_or_function_app` | 顶层 Web App / Function App | 将 `publicNetworkAccess` 从 `Enabled` 改为 `Disabled` |
| `isolate_virtual_machine` | Virtual Machine | 按 `networkDirection` 为每张 NIC 创建并关联入站、出站或双向 deny-all NSG；默认入站 |

两个工具都支持相同的五个 action：

| Action | 用途 | Action 调用是否直接写 Azure |
| --- | --- | --- |
| `preview` | 用 IP、域名或资源 ID 定位目标，读取 ARM 基线并创建短期计划 | 否；会写 PostgreSQL 审计预览 |
| `confirm` | 批准指定 operation ID 和 plan digest，将任务放入队列 | 不直接；但入队后 Worker 可立即写 Azure |
| `status` | 查询单个操作的状态、结果、错误和恢复步骤 | 否 |
| `cancel` | 取消尚未开始的 `PendingApproval` 或 `Queued` 操作 | 否 |
| `query` | 按精确 IP、域名或资源 ID 查询当前调用者的操作 | 否 |

真正的 Azure 写入由后台 Worker 完成。只有 ARM 回读确认目标状态后，操作才会成为 `Isolated`。系统不自动恢复。

## 使用前确认

向服务管理员确认以下事项：

- MCP URL，例如 `https://<control-app>.azurewebsites.cn/mcp`；
- 你的 Entra 身份具有基础权限 `Mcp.Tools.Basic` 和隔离权限 `Mcp.Tools.Isolate`；
- 自定义 Agent 使用 application role `Mcp.Tools.Basic.All` 和 `Mcp.Tools.Isolate.All`；
- 服务启用了 `Isolation__Enabled=true`，且没有使用 `--read-only`；
- 目标类型已获得组织批准的 Azure RBAC；
- IP/域名预览所需的库存扫描最近成功；
- 生产操作已有事件单、变更窗口和单独审批。

调用者的 MCP 权限不等于 Azure 写权限。Azure 写入使用控制服务身份；你的身份用于 MCP 授权、审批绑定和审计归属。

团队采用组管理时，申请加入管理员指定的**一个隔离操作员安全组**。管理员将该组分配给专用桌面客户端的企业应用，并对现有 AZMCP API 的 `Mcp.Tools.Basic` 和 `Mcp.Tools.Isolate` 做一次管理员委托同意。同一客户端、API 和权限范围不变时，入组、退组只维护组成员，不逐人重复同意。`Basic` 单独只允许连接，不提供工单查询或状态工具；加入操作员组也不替代每次隔离的人工审批。

## 配置 VS Code / Copilot

向管理员获取 MCP 地址和该客户端已获批准的 `oauthClientId`。Client ID 不是密钥；管理员应先验收该应用注册能接收实际客户端的登录回调。在工作区根目录创建 `.mcp.json`：

```json
{
  "mcpServers": {
    "azmcp-resource-quarantine": {
      "type": "http",
      "url": "https://<control-app-host>/mcp",
      "oauthClientId": "<approved-mcp-client-id>",
      "tools": ["*"]
    }
  }
}
```

Azure China 用户还需设置 VS Code：

```json
{
  "microsoft-sovereign-cloud.environment": "ChinaCloud"
}
```

重新加载 VS Code，启动该 MCP Server，并在提示时选择 **Authenticate**。不要在 `.mcp.json`、聊天消息或源码中粘贴 bearer token、client secret 或数据库 token。

### 首次登录：选择 URL 处理程序

在 VS Code 桌面版中，如果首次登录页报 `AADSTS50011`，且错误中的回调是 `http://127.0.0.1:<临时端口>/`，按以下步骤切换到另一个回调：

1. 关闭报错的浏览器标签，回到 VS Code。如果第一轮仍在等待浏览器完成认证，取消**这一次**认证等待。
2. 当 VS Code 询问是否「尝试其他方式（URL 处理程序）」时，选择继续。用自己的 21V 工作账号完成新打开的微软登录页；浏览器询问是否打开 Visual Studio Code 时，允许返回原窗口。
3. 回到 VS Code，按下节查看 MCP 工具列表。VS Code 自行换取和缓存令牌；不需要复制令牌，也不需要改 MCP URL、Client ID 或临时端口。

该备用方式使用 `https://vscode.dev/redirect` 回跳 VS Code，MCP 请求仍直接发送到团队给出的 21V `/mcp` 地址。若没有出现备用选项、浏览器无法打开 VS Code，或备用回调仍报 `AADSTS50011`，请把 VS Code 版本、错误码、Client ID 和回调地址交给管理员核对，勿发送完整登录链接。只有遇到回调问题才切换，不要取消正在正常完成的登录。

其他 MCP 客户端须同时支持服务的 HTTP/MCP 协议，以及目标 Entra 租户的预注册 OAuth 客户端配置。能导入 JSON 不代表能登录。服务不支持 stdio，也不要求客户端下载 `azmcp-quar.dll`。

## 首次只读检查

先发送以下聊天请求：

> 使用 `azmcp-resource-quarantine` 列出可用工具。不要调用隔离工具，不要修改 Azure 资源。

应看到：

- `isolate_web_or_function_app`
- `isolate_virtual_machine`

看不到工具时，依次检查：

1. 是否完成 Entra 登录；
2. 是否拥有 `Mcp.Tools.Basic` 和 `Mcp.Tools.Isolate`；
3. 服务是否启用隔离；
4. 服务是否以 `--read-only` 启动。

`/health` 成功只能证明进程存活，不证明你的 OAuth 权限、PostgreSQL、ARM RBAC 或 Worker 正常。

## 标准操作流程

```mermaid
flowchart LR
    Target["目标 + ticket"] --> Preview["preview"]
    Preview --> Select{"候选是否唯一"}
    Select -->|否| Choose["人工选择资源"]
    Choose --> Preview
    Select -->|是| Review["审阅计划、基线、恢复步骤"]
    Review --> Decision{"批准？"}
    Decision -->|否| Cancel["cancel 或等待 Expired"]
    Decision -->|是| Confirm["confirm"]
    Confirm --> Queue["Queued"]
    Queue --> Status["status"]
    Status --> Terminal{"终态"}
    Terminal --> Query["query / 审计"]
```

### 1. 预览

推荐聊天提示：

> 使用 `azmcp-resource-quarantine` 预览目标 `<IP、域名或资源 ID>` 的隔离，事件单为 `<ticket>`。只执行 preview；如果有多个候选，停止并让我选择。不要 confirm。

VM 必须在 preview 中明确说明 `networkDirection=inbound|outbound|both`。省略时服务默认为 `inbound`，但 Agent 不应把默认值代替使用者的方向选择；只有明确要求全流量或完整隔离时才使用 `both`。

检查返回内容：

- `status` 为 `ready-for-confirmation`、`needs-selection` 或 `already-isolated`；
- 目标资源 ID 和资源类型正确；
- `operationId`、`planDigest` 和 `expiresAt` 存在；
- 当前值、拟议值和 ARM 基线符合预期；
- `manualRollbackSteps` 可执行且对应正确目标；
- VM 计划列出每张 NIC 的原 NSG 和隔离 NSG；
- 事件单与目标没有被 Agent 改写。

IP/域名可能命中多个资源。此时必须从返回的 candidates 中选择精确 `selectedResourceId`，不得让 Agent 猜测。直接资源 ID 不依赖库存，但仍执行 ARM、保护列表、审批和基线检查。

### 2. 批准或取消

确认计划后，发送：

> 对 operation `<operation-id>`、plan digest `<digest>` 发起 confirm。先显示绑定的审批表单，不要替我接受。

支持 MCP Elicitation 的客户端会显示布尔审批表单。只有人工接受后任务才进入 `Queued`。不支持表单时，服务返回 `ApprovalRequired`；此时仅在审批完成后使用预览返回的精确文本：

```text
APPROVE <operation-id> <plan-digest>
```

如不再执行，发送：

> 取消 operation `<operation-id>`，原因是 `<审计原因>`。不要创建新的预览。

只有未过期的 `PendingApproval`，或尚未被 Worker 领取的 `Queued` 可以取消。`Running`、
`Verifying` 和终态不能取消。

### 3. 跟踪状态

发送：

> 查询 operation `<operation-id>` 的 status。只读查询；不要重试 confirm，不要创建新操作。

状态含义：

| 状态 | 含义 | 使用者动作 |
| --- | --- | --- |
| `PendingApproval` | 计划等待批准 | 审阅或取消 |
| `Queued` | 已批准，等待 Worker | 等待并查询 |
| `Running` | Worker 已领取并重读基线 | 不做并发人工写入 |
| `Verifying` | 已进入写入/回读阶段 | 等待终态，不取消 |
| `Expired` | 预览过期 | 创建新 preview |
| `Cancelled` | 执行前已取消 | 保留审计记录 |
| `Isolated` | ARM 回读确认隔离完成 | 验证保留访问路径，继续事件处置 |
| `Failed` | 明确失败，但仍可能留下已创建的中间资源 | 先独立回读 ARM 并人工对账；确认无部分写入或残留后，另行批准是否创建新 preview |
| `ManualRequired` | 漂移、冲突或写结果未知 | 人工读取 Azure 状态并对账，禁止自动重试 |

### 4. 查询历史

发送：

> 查询当前调用者对 `<精确 IP、域名或资源 ID>` 的最近 20 条操作，以表格显示 operation ID、ticket、状态、是否可取消、创建和完成时间。不要修改操作。

`query` 只返回当前 `actor_id` 的操作。多个 Agent 若共用同一个 client-credentials service principal，会共享操作查询和取消范围。

## 输入约束速查

- `target`：已去除首尾空格且不含控制字符的 IP、规范化域名，或顶层 Web App / Function App /
  VM 资源 ID；DNS 名称最长 253 字符；
- `ticket`：必填，必须已经去除首尾空格、不含控制字符且不超过 128 字符；服务不会自动修剪；
- `hostname`：可选，最长 253 字符，必须已经是小写规范化域名且不含 scheme/path；
- `port`：可选，1–65535；
- `path`：可选，以 `/` 开头，不超过 2048 字符；
- `selectedResourceId`：只能来自候选列表，并与当前工具资源类型一致；
- `planDigest`：预览返回的 64 位 SHA-256 十六进制字符串；
- `confirmation`：仅用于不支持 Elicitation 的 confirm fallback，必须精确复制本次 preview 绑定的
  `APPROVE <operation-id> <plan-digest>`；
- `reason`：可选取消原因，必须非空、已去除首尾空格、不含控制字符且不超过 512 字符；
- `query.operationStatus`：可选，只接受表中九个已知操作状态；
- `query.limit`：1–100，默认 20。

不要使用兼容旧名 `isolate`；它不会出现在工具发现中，也不能操作 VM。

## 安全边界

- 不支持 deployment slot 或 ASE-hosted App Service；
- 控制面 Automation、PostgreSQL 和控制 App Service 必须在保护列表中；
- Web/Function 只修改公网访问属性；VM 按 preview 绑定的 `networkDirection` 阻断每张 NIC 的入站、出站或双向流量，默认值为 `inbound`；
- `confirm` 的同步结果只表示入队，但 Worker 可能随即写 Azure；`Queued` 不代表 Azure 已完成写入；
- 重复 confirm 对同一 operation 是幂等的，但不要把它当轮询方式；
- confirm 返回超时、连接中断或结果不确定时，只调用 `status`/`query` 对账，不得自动重发；
- `Failed` 后先独立检查当前资源和残留中间资源，Agent 不得自动创建替代 operation；
- `ManualRequired` 绝不能由 Agent 自动创建新任务或重复确认；
- 恢复步骤只供独立审批后的人工执行，MCP 不提供 rollback action；
- Graph 邮件通知是后台可选能力，发送失败不改变隔离操作终态。
- `--read-only` 会阻止隔离工具、隔离 Worker 和通知 Worker，但已启用的 PostgreSQL 服务日志
  Writer 仍可能写日志；它不是“进程完全不写数据库”的模式。

完整工具 JSON、Worker 和通知行为见[隔离操作契约](isolation-mcp.md)。一套覆盖全部能力的虚构对话见[聊天 SOP](mcp-chat-sop.md)。
