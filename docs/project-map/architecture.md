# 架构地图

## 逻辑架构

```mermaid
flowchart TB
    subgraph ClientZone["调用方信任域"]
        User["事件响应人员"]
        Agent["MCP Client / Agent"]
        User --> Agent
    end

    subgraph EntraZone["Microsoft Entra"]
        Entra["令牌签发与 scope / role"]
    end

    subgraph ControlZone["控制面 App Service"]
        Http["ASP.NET Core + Stateless MCP HTTP"]
        Router["McpToolRouter / IsolateCommand"]
        Service["IsolationService"]
        Worker["IsolationWorker"]
        Processor["IsolationOperationProcessor"]
        NotifyWorker["NotificationWorker"]
        LogWorker["PostgresLogBackgroundService"]
        ArmAdapter["AppServiceIsolationExecutor + VirtualMachineIsolationExecutor"]
        Repositories["PostgreSQL Repositories"]

        Http --> Router --> Service
        Worker --> Processor
        Service --> Repositories
        Processor --> Repositories
        Processor --> ArmAdapter
        Service --> ArmAdapter
        NotifyWorker --> Repositories
        LogWorker --> Repositories
    end

    subgraph DataZone["数据面"]
        Pg[("PostgreSQL\ninventory / isolation")]
    end

    subgraph AzureZone["Azure 资源面"]
        Arm["Azure Resource Manager"]
        Target["Web App / Function App"]
        Automation["Automation Account"]
        Scanner["Inventory Runbook"]
        Graph["Microsoft Graph"]
        Mail["Exchange Online"]

        Automation --> Scanner
        Arm --> Target
        Graph --> Mail
    end

    Agent -->|"OAuth"| Entra
    Agent -->|"Bearer token + MCP"| Http
    Scanner -->|"ARG / ARM / DNS"| Arm
    Scanner -->|"完整库存事务"| Pg
    Repositories --> Pg
    ArmAdapter -->|"托管身份令牌"| Arm
    NotifyWorker -->|"Graph sendMail"| Graph
```

## 运行时容器

控制 App Service 中只有一个部署单元 `azmcp-quar.dll`，但包含三类并行工作负载：

| 容器内组件 | 触发方式 | 主要职责 |
| --- | --- | --- |
| MCP HTTP 请求管道 | `/mcp` 请求 | 鉴权、工具发现、预览、批准入队、状态查询 |
| 隔离 Worker | `BackgroundService` 轮询 | 领取操作、核对基线、PATCH、回读、重试与终态 |
| 通知 Worker | 可选 `BackgroundService` 轮询 | 领取 Outbox、调用 Graph、记录接受或失败 |
| 日志 Writer | 可选 `BackgroundService` 批处理 | 将安全白名单日志异步写入 PostgreSQL |

这三类工作负载共享同一个 App Service 托管身份、配置和进程生命周期。启用 **Always On**
是队列持续消费的必要运行条件。

## Azure 部署拓扑

```mermaid
flowchart LR
    subgraph Subscription["Azure China Subscription"]
        subgraph ControlRG["控制面 Resource Group"]
            Plan["Windows App Service Plan"]
            Web["Control Web App\n.NET 10 / Managed Identity"]
            Pg["PostgreSQL Flexible Server"]
            Auto["Automation Account\nManaged Identity"]
            Runbook["PowerShell 7.6 Runbook"]

            Plan --> Web
            Auto --> Runbook
            Web --> Pg
            Runbook --> Pg
        end

        subgraph TargetScope["批准的目标范围"]
            TargetA["Web App"]
            TargetB["Function App"]
        end

        Auto -. "Reader on configured subscriptions" .-> TargetScope
        Web -. "exact-scope read/write RBAC" .-> TargetA
        Web -. "exact-scope read/write RBAC" .-> TargetB
    end

    Client["MCP Client"] -->|"HTTPS /mcp"| Web
    Web -->|"ARM China"| TargetScope
    Web -. "optional Graph China" .-> Mail["M365 Mailbox / Group"]
```

控制面 Bicep 负责资源与配置协调，但以下动作保持为独立、显式步骤：

- Entra 服务端应用注册；
- PostgreSQL SQL 迁移与最小授权；
- 应用 ZIP 发布；
- Runbook 正文上传与首次人工执行；
- 目标 App Service 的精确范围 RBAC；
- 生产写操作批准。

## 身份与信任边界

```mermaid
flowchart TB
    Caller["调用者 Entra 身份"] -->|"Mcp.Tools.Basic + Mcp.Tools.Isolate"| Api["MCP API"]
    Api -->|"actor_id 绑定"| Operations[("isolation.operations")]

    ControlMi["控制 App Service 托管身份"] -->|"目标级 Microsoft.Web/sites 读写"| Target["批准目标"]
    ControlMi -->|"库存读 + 操作/日志写"| Db["PostgreSQL"]

    ScannerMi["Automation 托管身份"] -->|"订阅 Reader"| InventorySources["ARG / ARM / DNS"]
    ScannerMi -->|"库存写"| Db

    NotifyMi["可选通知 UAMI"] -->|"Graph Mail.Send，邮箱范围限制"| Graph["Microsoft Graph"]
```

关键边界：

1. 调用者的 Entra 权限决定能否发现和调用工具，但 Azure 写操作由控制服务托管身份完成。
2. 库存身份只读 Azure、写库存；控制身份读库存、写操作，并只对批准目标获得 Azure 写权限。
3. 通知建议使用独立 UAMI，避免把 Graph `Mail.Send` 与 App Service 写权限合并。
4. 数据库管理员负责创建主体和授权，运行中的控制服务不是数据库管理员。

## 数据模型

```mermaid
erDiagram
    INVENTORY_GENERATIONS ||--o{ INVENTORY_MAPPINGS : contains
    INVENTORY_GENERATIONS o|--o{ ISOLATION_OPERATIONS : supports
    ISOLATION_OPERATIONS ||--o{ ISOLATION_NOTIFICATIONS : emits
    ISOLATION_OPERATIONS o|--o{ SERVICE_LOGS : correlates

    INVENTORY_GENERATIONS {
        uuid generation_id PK
        timestamptz completed_at
        text status
    }

    INVENTORY_MAPPINGS {
        uuid mapping_id PK
        uuid generation_id FK
        inet ip_address
        text hostname
        text resource_id
        text evidence_source
    }

    ISOLATION_OPERATIONS {
        uuid operation_id PK
        uuid inventory_generation_id FK
        text actor_id "tid:oid; service principal for client credentials"
        text ticket
        text resource_id
        text baseline_hash
        text plan_digest
        text status
        integer attempt_count
        text lease_owner
        timestamptz expires_at
    }

    ISOLATION_NOTIFICATIONS {
        uuid notification_id PK
        uuid operation_id FK
        text operation_status
        text status
        integer attempt_count
        text lease_owner
    }

    SERVICE_LOGS {
        uuid log_id PK
        uuid operation_id FK
        uuid invocation_id
        text source_kind
        text level
        jsonb properties
    }
```

`inventory_generation_id` 对 IP/域名预览必填；直接资源 ID 预览由 ARM 提供证据，因此允许为
空。通知通过 `(operation_id, operation_status)` 唯一约束避免同一终态重复入队。

## 依赖方向

```mermaid
flowchart LR
    Hosting["Hosting"] --> Commands["Commands"]
    Hosting --> Services["Services"]
    Commands --> ServiceContracts["Service interfaces"]
    Services --> Models["Models"]
    Commands --> Models
    Services --> Azure["ARM / Graph adapters"]
    Services --> Postgres["PostgreSQL repositories"]
    Azure --> Auth["Credential providers"]
```

服务层以接口隔离存储和 ARM 写入，测试可以替换 `IIsolationRepository`、
`IAppServiceIsolationExecutor`、`IVirtualMachineIsolationExecutor` 与 `IGraphMailSender`。托管层是组合根，负责根据配置决定是否
启动 Worker、通知和 PostgreSQL 日志。

## 可用性与一致性策略

| 关注点 | 策略 |
| --- | --- |
| MCP API | 无状态 HTTP transport；状态全部持久化到 PostgreSQL |
| 多实例 | 数据库行锁、advisory lock、租约和唯一索引协调 |
| Worker 崩溃 | 隔离租约到期后可重新领取 |
| Graph 发送崩溃 | 发送租约到期后标记失败，不自动重发未知结果 |
| Azure 并发 | 预览基线哈希 + Worker 二次读取 + `If-Match` ETag |
| 瞬时故障 | 仅对明确的 408、429、5xx 和网络错误做有限指数退避 |
| 未知写结果 | 立即回读；仍不明确则 `ManualRequired` |
| 日志故障 | 请求路径不等待数据库日志写入，失败通过 SelfLog 显式报告 |

