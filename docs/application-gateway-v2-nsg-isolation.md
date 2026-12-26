# Application Gateway v2 专用子网 NSG 隔离

> 状态：代码、离线测试和 Azure China 双 SKU 实验验收已完成。功能默认关闭，按部署审批启用。

## 隔离方式

`isolate_application_gateway` 支持 `Standard_v2` 和 `WAF_v2`。两种 SKU 都通过替换网关专用部署子网关联的 NSG 来阻断新的业务入站连接。公网 IP 和精确 hostname 仅用于定位网关，隔离范围始终是整个专用部署子网。

1. **预览**：通过精确网关资源 ID 或库存映射定位网关，实时读取网关、专用子网和当前 NSG。
2. **审批**：核对目标、影响范围和计划摘要，确认后将操作排队。
3. **执行**：Worker 创建操作专属 NSG，只允许固定平台入站流量，拒绝其余入站，并复制原 NSG 的自定义出站规则。随后用新鲜的精确 ETag 替换子网的 `networkSecurityGroup.id`。
4. **确认完成**：Worker 回读并验证网关、子网和隔离 NSG 后，操作状态才成为 `Isolated`。恢复和清理需要独立操作，服务不会自动执行。

## 隔离边界与前提

Application Gateway的 NSG关联位于部署子网：

```text
Application Gateway -> gatewayIPConfiguration -> dedicated Subnet -> networkSecurityGroup
```

首版业务前提是：**一台 Application Gateway独占一个部署子网**。一个 operation对应一台网关、一个专用子网、一张操作专属隔离 NSG和一次子网关联写。后端池所在子网不属于该边界，不会被修改。

执行器必须拒绝：

- v1、Basic和 Application Gateway for Containers；
- 非 `Running/Succeeded` 网关；
- 不等于一个的 `gatewayIPConfigurations`；
- 子网中属于其他资源或其他网关的 IP configuration；
- Private Endpoint、非 `Microsoft.Network/applicationGateways`委派、多重委派、resource navigation link或 service association；
- ARM返回未知的子网属性形态；
- 网关、子网、原 NSG或拟创建 NSG属于受保护资源；
- 原 NSG规则无法无损复制，例如非空 Application Security Group引用；
- 缺失、通配或不一致 ETag；
- preview后网关、子网或原 NSG发生漂移。

IP/hostname库存只负责定位候选网关。库存不提供 NSG写入基线；preview始终以实时 ARM读取结果为准。多候选时必须由调用者提交 `selectedResourceId`消歧。

## 隔离 NSG

### 身份

NSG名称为：

```text
azmcp-agwiso-<operation-id-N-format>
```

它位于网关子网所在资源组和网关区域，标签固定包含：

- `azmcp-purpose=application-gateway-isolation`
- `azmcp-operation-id=<operation-id>`
- `azmcp-gateway-id-hash=<normalized-gateway-id-sha256>`
- `azmcp-subnet-id-hash=<normalized-subnet-id-sha256>`

创建前先 GET精确 ID。只有 `404`才使用 `If-None-Match: *` 创建；已存在资源只有在 operation、网关、子网、规则与正文哈希完全匹配时才可作为本 operation的幂等结果。标签本身不是隔离成功证据。

创建后有界等待 `provisioningState=Succeeded`。Worker没有 NSG delete权限。

### 规则

固定入站规则：

| 优先级 | 名称 | 规则 |
| --- | --- | --- |
| 100 | `AzmcpAllowGatewayManager` | Allow TCP，来源 `GatewayManager`，目标端口 `65200-65535` |
| 110 | `AzmcpAllowAzureLoadBalancer` | Allow，来源 `AzureLoadBalancer` |
| 200 | `AzmcpDenyAllInbound` | Deny全部其他入站 |

规则构造不复制原自定义入站规则。原 NSG存在时，全部受支持的自定义出站规则按优先级和内容无损复制；原 NSG不存在时不创建自定义出站规则。Azure提供的默认 NSG规则不在 `securityRules`中复制。

该设计用于阻断新入站连接，但 NSG有状态，已建立的 TCP、HTTP Keep-Alive、HTTP/2或 WebSocket连接可能继续工作。产品配置完成由 ARM回读判定；只有显式选择数据面深测时才创建新连接验证传播效果。不能要求或暗中执行停止/重启网关。

## Preview 与审批

请求示例：

```json
{
  "name": "isolate_application_gateway",
  "arguments": {
    "action": "preview",
    "target": "203.0.113.10",
    "selectedResourceId": "/subscriptions/<id>/resourceGroups/<rg>/providers/Microsoft.Network/applicationGateways/<gateway>",
    "ticket": "INC-0042"
  }
}
```

精确网关资源 ID也可直接作为 `target`。工具不接受 hostname覆盖、port、path或 `networkDirection`；这些值不会缩小子网级隔离边界。

preview只读 PostgreSQL和 ARM，不创建资源。计划绑定：

- actor、operation ID、ticket和到期时间；
- 规范化网关、子网、原 NSG/null和隔离 NSG ID；
- 网关、子网和原 NSG精确 ETag；
- 子网除 NSG关联外的规范化可写内容哈希；
- 复制的原自定义出站规则；
- 隔离 NSG完整正文哈希；
- 人工恢复步骤。

confirm沿用 `APPROVE <operation-id> <plan-digest>`，只将 `PendingApproval`原子迁移为 `Queued`。请求线程不写 Azure。confirm结果未知时只能 status/query对账，不得重发未知写入。

## Worker 与并发

Worker流程：

```mermaid
sequenceDiagram
    autonumber
    participant W as Worker
    participant PG as PostgreSQL
    participant ARM as Azure Resource Manager
    W->>PG: 领取 ApplicationGateway operation
    W->>ARM: 重读网关、子网、原 NSG
    W->>ARM: GET 操作专属 NSG
    alt 404
        W->>ARM: PUT NSG, If-None-Match: *
    else 已存在
        W->>ARM: 严格验证归属与规则哈希
    end
    W->>ARM: 有界等待 NSG Succeeded
    W->>ARM: 重读子网与精确 ETag
    W->>PG: Running -> Verifying
    W->>ARM: PUT subnet, If-Match: <fresh-etag>
    W->>ARM: 回读网关、子网、NSG
    W->>PG: Isolated 或 ManualRequired/Failed
```

约束：

- 只有首次 attempt可以写；租约回收后只读对账，不重放未知写入；
- NSG创建使用 `If-None-Match: *`，子网更新使用精确 `If-Match`；
- 子网 PUT只从固定 API版本的显式字段白名单重建正文，并且只改变 NSG引用；
- ARM未知字段、拓扑漂移、第三方关联或规则变化均 fail closed；
- `409/412`、超时或未知写入结果不自动反向写或盲目重试；
- `Isolated`要求网关仍引用基线子网、子网仍独占、关联为本 operation NSG、标签和完整规则哈希匹配。

如果子网当前关联的是其他操作创建的隔离 NSG，本次操作将其视为原 NSG，复制其中的自定义出站规则，并创建本次操作专属的 NSG 来替换关联。

## 完成边界

必须区分三个不同概念：

1. **ARM写请求已接受**：PUT返回 `200/201/202`。这不是完成，因为提供程序可能仍在收敛。
2. **产品操作完成**：同一 operation 的 MCP `status=Isolated`。Worker 已回读网关、子网和操作专属 NSG，并验证关联、归属标签、完整规则哈希及网关 `Running/Succeeded`。这是普通客户操作和功能冒烟的默认结束点。
3. **数据面效果已证明**：独立新连接观察到预期阻断。它用于发布深测、故障调查或客户明确要求的端到端证明，不是 `Isolated` 的组成部分。

普通 Agent 在得到 `Isolated` 后应报告结果并停止，不再重复调用 Azure CLI/Az PowerShell查 ARM，不查 PostgreSQL或 Activity Log，不探测网站/端口，不自动恢复或删除资源。`Failed`或`ManualRequired`才进入只读对账；未知结果只查原 operation，不重发 confirm或 ARM写入。

## 部署前提

1. 按[数据库部署指南](postgres-control-principal.md)确认 PostgreSQL 已达到并验证 schema `008`。
2. 若部署涉及 Worker 版本切换，先确认队列中没有待审批、排队中或执行中的 `ApplicationGateway` 操作会跨版本处理；结果未知的操作先只读对账，保留已有终态记录供查询。
3. 确认消费同一队列的所有 Worker 都运行支持本方案的同一版本，再启用网关隔离功能。

## RBAC

使用独立角色 `Azmcp Application Gateway Isolation Operator`，最小动作：

- `Microsoft.Network/applicationGateways/read`
- `Microsoft.Network/publicIPAddresses/read`
- `Microsoft.Network/virtualNetworks/read`
- `Microsoft.Network/virtualNetworks/subnets/read`
- `Microsoft.Network/virtualNetworks/subnets/write`
- `Microsoft.Network/virtualNetworks/subnets/join/action`
- `Microsoft.Network/networkSecurityGroups/read`
- `Microsoft.Network/networkSecurityGroups/write`
- `Microsoft.Network/networkSecurityGroups/join/action`
- `Microsoft.Resources/subscriptions/resourceGroups/read`
- `Microsoft.Authorization/locks/read`

该角色不授予网关写入、NSG 删除或角色分配写入权限，也不依赖 `Contributor` 或 `Network Contributor`。Azure RBAC 无法将子网写入权限限制为只改 NSG 引用，因此还需使用专用 Worker 身份、受保护资源检查、正文白名单、哈希、ETag 和 PostgreSQL 审批审计。

## 配置

```text
Isolation__Enabled=true
Isolation__GatewayEnabled=false
Isolation__GatewayArmApiVersion=2024-05-01
```

`GatewayEnabled` 默认关闭。只有 `Isolation__Enabled=true`、`Isolation__GatewayEnabled=true` 且服务不处于只读模式时，工具才会出现在发现列表中。

## 人工恢复

恢复必须是独立审批，不改变原 operation历史终态：

1. GET当前网关、子网、隔离 NSG和原 NSG（若有）；
2. 确认子网仍关联本 operation NSG，且归属标签和规则未变；
3. 获取子网新鲜 ETag；
4. 原 NSG为 ID时，将 `networkSecurityGroup.id`改回该 ID；原来为 null时解除关联；
5. 使用完整当前子网正文和精确 `If-Match`执行一次；
6. 回读关联并验证网关 `Running/Succeeded`；只有恢复任务明确要求数据面证明时才额外验证后端健康和新连接；
7. 确认隔离 NSG未关联任何子网后，由独立有 delete权限的操作者删除并回读 `404`。

服务永不自动执行上述步骤。

## 离线门禁

至少覆盖：

- `Standard_v2`、`WAF_v2`；
- 原 NSG存在/null；
- 原出站规则复制与原入站忽略；
- v1/Basic拒绝；
- 共享子网、Private Endpoint、非网关/多重委派和服务关联拒绝；合法 Application Gateway委派无损保留；
- 未知子网属性拒绝；
- ASG引用拒绝，空 ASG数组可规范化；
- 受保护网关/子网/NSG拒绝；
- preview后漂移拒绝；
- 同一操作幂等、不同操作使用独立 NSG；
- 标签正确但规则被放宽的 NSG拒绝；
- NSG `If-None-Match: *`冲突不覆盖；
- 子网陈旧 ETag `412`不重试；
- reclaim只读对账；
- MCP discovery、preview、confirm、status/query及通知文本。

## 分层验收

### A. 每次客户操作：最小安全流程

1. 从实际 `tools/list`和 schema选择工具；
2. preview并核目标、影响、ticket、恢复说明和摘要；
3. 按审批边界只 confirm一次；
4. 对原 operation查询 status；
5. `Isolated`即完成并停止。`Failed/ManualRequired`进入只读对账，未知状态不重发。

这一路径不要求直查 ARM、PG、Activity Log、真实网站、端口、历史 query、恢复或资源清理。原因是 `Isolated`已经由产品内部 ARM回读产生。

### B. 首次发布或实现变化：控制面资格验收

当执行器、ARM API版本、RBAC、Worker身份、数据库状态机或 IaC发生相关变化时，才在批准的实验订阅补齐对应证据：

1. `Standard_v2`与`WAF_v2`的真实 MCP闭环；
2. 原 NSG存在/null及规则复制；
3. Worker托管身份最小权限且无宽角色兜底；
4. 新鲜 ETag成功、陈旧 ETag `412`且不重试；
5. `Isolated`时 ARM关联、归属和规则哈希匹配；
6. 恢复原关联并清理本轮自建夹具。

这些是版本/部署资格证据，不应在每次客户操作重复。

### C. 可选数据面深测

仅在用户明确要求证明真实断流、网络传播、平台规则兼容或恢复后应用可达时增加：

- 隔离前目标与对照基线；
- 隔离后显式新连接的目标阻断与对照可用；
- 恢复后新连接恢复；
- 必要时连续多样本、TLS/SNI、后端健康和传播等待。

此层证明的是运行时网络效果，不改变 MCP operation终态。没有此层仍可准确报告“配置隔离已由 ARM回读完成”；不得报告“数据面已实测阻断”。

## 已知边界

- NSG隔离粒度是整个网关专用子网，不是 hostname/path/listener；
- 已建立的有状态连接可能继续；
- subnet write权限较强；
- Azure平台流量要求会随云、区域和 API版本变化；
- 外部 IaC、Policy或操作者可能重新关联 NSG。

这些边界必须显示在 preview和运维文档中，不能以“统一实现”为由隐藏。
