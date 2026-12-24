# 流程与时序

Web App / Function App 操作使用 `isolate_web_or_function_app`；VM 操作使用
`isolate_virtual_machine`。每个操作从预览到状态查询都必须使用同一资源类型的工具，二者
通过同一个 `/mcp` 端点进入并共用后台服务。

## 0. 认证、授权与工具发现

```mermaid
sequenceDiagram
    autonumber
    participant Client as MCP Client / Agent
    participant Entra as Microsoft Entra
    participant API as ASP.NET Core / MCP
    participant Router as McpToolRouter
    participant Command as IsolateCommand

    Client->>Entra: delegated scope 或 client-credentials .default
    Entra-->>Client: access token（scp 或 roles）
    Client->>API: Bearer token + /mcp
    API->>API: 验证签名、issuer、client-id audience、有效期
    API->>API: McpAccess 检查 Basic scope / role
    Client->>Router: tools/list
    Router->>Router: 检查非只读、Isolation.Enabled、Isolate 权限
    Router-->>Client: 有权时返回两个资源专用工具
    Client->>Command: tools/call
    Command->>Command: 再次检查只读、功能开关和 Isolate 权限
    Command->>Command: actor_id = tid:(oid 或 sub)
```

调用者权限只决定 MCP 访问和操作归属；实际 ARM、PostgreSQL 与默认 Graph 调用使用控制服务
hosting credential。隔离启用时不允许 OBO。详见
[配置与认证地图](configuration-authentication.md)。

## 1. 库存生成

```mermaid
sequenceDiagram
    autonumber
    participant Schedule as Automation Schedule
    participant Runbook as Inventory Runbook
    participant MI as Automation Managed Identity
    participant ARM as ARM / Resource Graph
    participant DNS as Azure DNS / DoH
    participant PG as PostgreSQL

    Schedule->>Runbook: 启动扫描
    Runbook->>MI: 获取 ARM 访问令牌
    loop 每个配置订阅
        Runbook->>ARM: 校验订阅为 Enabled
    end
    Runbook->>ARM: 查询公网 IP、Owner、服务端点、DNS Zone
    ARM-->>Runbook: 资源与端点证据
    Runbook->>ARM: 列出 Azure DNS 记录集
    Runbook->>DNS: 并行解析候选主机名
    DNS-->>Runbook: A / AAAA / CNAME 结果
    alt 任一收集或 DNS 步骤失败
        Runbook-->>Schedule: 失败，不发布新代次
    else 所有收集步骤成功
        Runbook->>MI: 获取 PostgreSQL 访问令牌
        Runbook->>PG: 单事务写 generation、mappings、scan_log
        PG-->>Runbook: 提交并验证 complete 代次
    end
```

重要不变量：最后成功代次不会被失败扫描替换；MCP 预览只读取最新的 `complete` 代次。

## 2. 预览与目标消歧

```mermaid
sequenceDiagram
    autonumber
    actor User as 事件响应人员
    participant Client as MCP Client
    participant API as IsolateCommand
    participant Service as IsolationService
    participant PG as PostgreSQL
    participant ARM as ARM

    User->>Client: 提交 target + ticket
    Client->>API: isolate_web_or_function_app(action=preview)
    API->>API: 验证认证、专用权限、输入与只读模式
    API->>Service: PreviewAsync(actor_id)

    alt target 是 IP 或域名
        Service->>PG: 读取最新完整库存及匹配
        PG-->>Service: generation + candidates
        Service->>Service: 校验库存年龄、保护资源和支持类型
        alt 多个候选且未选择
            Service-->>API: needs-selection + candidates
            API-->>Client: 不创建可执行计划
        end
    else target 是资源 ID
        Service->>Service: 规范化并检查受保护资源
    end

    alt Web App / Function App
        Service->>ARM: GET Microsoft.Web/sites 基线
        ARM-->>Service: id、kind、state、publicNetworkAccess、ETag
    else Virtual Machine
        Service->>ARM: GET VM networkProfile 和所有 NIC
        ARM-->>Service: NIC ID、位置、原 NSG 关联、ETag
    end
    alt 目标已经隔离
        Service-->>API: already-isolated
    else 基线可执行
        Service->>Service: 生成 operationId、planDigest、过期时间和恢复步骤
        Service->>PG: INSERT PendingApproval
        PG-->>Service: 持久化成功
        Service-->>API: ready-for-confirmation
        API-->>Client: 计划、摘要、批准文本
        Client-->>User: 展示精确变更与恢复步骤
    end
```

预览阶段不执行 Azure PATCH。对于直接资源 ID，库存代次为空，但 ARM 基线、保护资源与批准
规则保持不变。

## 3. 批准与入队

```mermaid
sequenceDiagram
    autonumber
    actor User as 事件响应人员
    participant Client as MCP Client
    participant API as IsolateCommand
    participant Service as IsolationService
    participant PG as PostgreSQL

    Client->>API: isolate_web_or_function_app(action=confirm, operationId, planDigest)
    API->>Service: ConfirmAsync(actor_id)
    Service->>PG: 读取操作
    PG-->>Service: PendingApproval
    Service->>Service: 校验调用者、摘要、状态和有效期

    alt 客户端支持 MCP form elicitation 且尚未批准
        API-->>Client: 请求布尔批准表单
        Client-->>User: 展示绑定操作与摘要的批准
        User-->>Client: accept / decline / cancel
        Client->>API: 返回绑定 request state 的响应
    else 客户端不支持 elicitation
        API-->>Client: ApprovalRequired + 精确 APPROVE 文本
        Client->>API: 使用精确 confirmation 重试
    end

    alt 批准通过
        Service->>PG: PendingApproval -> Queued
        PG-->>Service: 原子迁移结果
        Service-->>API: Queued
    else 拒绝或取消
        API-->>Client: ApprovalDeclined / ApprovalCancelled
    end
```

重复提交同一操作 ID 和摘要不会创建第二次 Azure 写。`confirm` 只入队，不直接调用 ARM。

## 4. Worker 执行与核验

```mermaid
sequenceDiagram
    autonumber
    participant Worker as IsolationWorker
    participant PG as PostgreSQL
    participant Processor as OperationProcessor
    participant ARM as ARM

    loop 后台轮询
        Worker->>PG: PendingApproval + expires_at <= now() -> Expired
        PG-->>Worker: 回收数量
        Worker->>PG: ClaimNext(FOR UPDATE SKIP LOCKED)
        PG->>PG: 资源级锁、租约、attempt_count + 1
        PG-->>Worker: Running operation
        Worker->>Processor: ProcessAsync
        Processor->>ARM: GET 当前基线
        ARM-->>Processor: 当前状态 + ETag

        alt 已经隔离
            Processor->>PG: 完成 Isolated，不重复写入
        else 基线漂移或缺少 ETag
            Processor->>PG: 完成 ManualRequired
        else 与预览基线一致
            Processor->>PG: Running -> Verifying，续租
            alt Web App / Function App
                Processor->>ARM: PATCH publicNetworkAccess=Disabled + If-Match
            else Virtual Machine
                Processor->>ARM: 为每张 NIC 创建 deny-all NSG 并 If-Match 更新关联
            end
            alt ARM 写入成功
                Processor->>ARM: GET 回读
                alt 回读确认全部目标状态
                    Processor->>PG: 完成 Isolated
                else 回读非 Disabled 或不可用
                    Processor->>PG: 完成 ManualRequired
                end
            else PATCH 报错
                Processor->>ARM: GET 对账
                alt 实际已 Disabled
                    Processor->>PG: 完成 Isolated
                else 状态已漂移或结果未知
                    Processor->>PG: 完成 ManualRequired
                else 明确瞬时错误且基线未变
                    Processor->>PG: 退避后重新 Queued
                else 明确永久失败
                    Processor->>PG: 完成 Failed
                end
            end
        end
    end
```

## 5. 状态查询

```mermaid
sequenceDiagram
    autonumber
    participant Client as MCP Client
    participant API as IsolateCommand
    participant Service as IsolationService
    participant PG as PostgreSQL

    Client->>API: isolate_web_or_function_app(action=status, operationId)
    API->>Service: StatusAsync(actor_id)
    Service->>PG: SELECT operation
    PG-->>Service: 当前状态和时间线
    Service->>Service: 校验 actor_id
    Service-->>API: 状态、结果、尝试次数、错误与恢复步骤
    API-->>Client: structuredContent
```

状态查询不写 Azure，也不改变队列状态。

## 6. 任务取消与条件查询

```mermaid
sequenceDiagram
    autonumber
    participant Client as MCP Client
    participant API as IsolateCommand
    participant Service as IsolationService
    participant PG as PostgreSQL

    Client->>API: isolate_web_or_function_app(action=cancel, operationId, reason?)
    API->>Service: CancelAsync(actor_id)
    Service->>PG: SELECT operation
    PG-->>Service: 当前状态
    Service->>Service: 校验 actor_id 和状态
    Service->>PG: PendingApproval/Queued -> Cancelled
    PG-->>Service: 原子更新结果
    Service-->>Client: Cancelled

    Client->>API: isolate_web_or_function_app(action=query, target, status?, limit?)
    API->>Service: QueryAsync(actor_id)
    Service->>PG: actor_id + target 精确过滤
    PG-->>Service: 最新操作摘要
    Service-->>Client: operations 数组，可渲染为表格
```

`Running`、`Verifying` 和所有终态不允许取消。查询只返回当前 `actor_id` 创建的操作。
Client Credential 调用者的 `actor_id` 对应租户中的服务主体；共享同一服务主体的 Agent
共享任务命名空间。

## 7. 终态通知

```mermaid
sequenceDiagram
    autonumber
    participant Processor as Isolation Processor
    participant PG as PostgreSQL
    participant NWorker as NotificationWorker
    participant Graph as Microsoft Graph
    participant Mail as Exchange Online

    Processor->>PG: 事务更新终态
    PG->>PG: 条件创建唯一 Outbox 行
    loop 通知轮询
        NWorker->>PG: 领取 Pending 通知租约
        PG-->>NWorker: Sending notification
        NWorker->>Graph: POST /users/{sender}/sendMail
        alt Graph 返回 202
            Graph-->>Mail: 接受邮件处理
            NWorker->>PG: Sending -> Accepted
        else 明确瞬时失败
            NWorker->>PG: 有限退避后重新 Pending
        else 永久失败或尝试耗尽
            NWorker->>PG: Sending -> Failed
        end
    end
```

如果进程在 Graph 接受邮件后、数据库确认前崩溃，发送租约到期会被标记为失败且不重发，以
避免重复事件邮件。

## 隔离操作状态机

```mermaid
stateDiagram-v2
    [*] --> PendingApproval: preview 持久化
    PendingApproval --> Queued: confirm 批准
    PendingApproval --> Expired: Worker 预览过期清理
    PendingApproval --> Cancelled: cancel
    Queued --> Cancelled: cancel
    Queued --> Running: Worker 取得租约
    Running --> Verifying: 基线一致，准备 PATCH
    Running --> Queued: 瞬时读失败并退避
    Running --> Isolated: 已是 Disabled
    Running --> Failed: 永久失败或重试耗尽
    Running --> ManualRequired: 基线漂移或缺少 ETag
    Verifying --> Isolated: ARM 回读 Disabled
    Verifying --> Queued: 明确瞬时失败且基线未变
    Verifying --> Failed: 明确永久失败
    Verifying --> ManualRequired: 并发冲突或结果未知
    Running --> Running: 租约过期，重新领取并增加尝试次数
    Verifying --> Running: 租约过期，重新领取并对账
    Expired --> [*]
    Cancelled --> [*]
    Isolated --> [*]
    Failed --> [*]
    ManualRequired --> [*]
```

## 通知状态机

```mermaid
stateDiagram-v2
    [*] --> Pending: 终态事务创建 Outbox
    Pending --> Sending: Worker 取得租约
    Sending --> Accepted: Graph 202
    Sending --> Pending: 明确瞬时失败
    Sending --> Failed: 永久失败 / 尝试耗尽
    Sending --> Failed: 租约过期且结果未知
    Accepted --> [*]
    Failed --> [*]
```

