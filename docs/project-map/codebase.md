# 代码结构

## 仓库结构

```text
azmcp/
├─ src/Azmcp.Server/                  # .NET 10 MCP 控制服务
│  ├─ Authentication/                 # Entra、云端点、调用者与下游凭据
│  ├─ Commands/                       # MCP 工具定义、路由与协议适配
│  ├─ Hosting/                        # 组合根、HTTP 管道、启动参数
│  ├─ Models/                         # 输入、输出、状态与序列化上下文
│  ├─ Services/                       # 隔离领域服务、Worker、ARM、PostgreSQL
│  │  ├─ Logging/                     # PostgreSQL 异步结构化日志
│  │  └─ Notifications/               # Graph 邮件 Outbox 与 Worker
│  ├─ Program.cs                      # 进程入口
│  ├─ appsettings.json                # 安全默认配置
│  └─ web.config                      # Windows App Service out-of-process 启动
├─ infra/
│  ├─ control-plane/                  # 控制面订阅级 Bicep 与模块
│  ├─ tests/
│  │  ├─ appservice-target/           # Web App 测试目标
│  │  └─ function-target/             # Function App 测试目标
│  ├─ runbooks/                       # 自动化库存扫描 Runbook
│  │  └─ Scan-AzurePublicInventory.ps1 # 资产发现与完整库存发布
│  └─ postgres/                       # 隔离、Worker、通知和直连 ID 迁移
├─ scripts/
│  ├─ Configure-McpEntraServerApp.ps1 # Entra 服务端应用配置
│  └─ Deploy-InventoryRunbook.ps1     # Runbook 上传与发布
├─ tests/
│  ├─ Azmcp.Server.Tests/             # C# 单元与 HTTP 协议测试
│  ├─ inventory-runbook.Tests.ps1     # Runbook 离线测试
│  └─ entra-app-registration.Tests.ps1# Entra 脚本离线测试
├─ docs/                              # 操作、部署和配置文档
├─ .github/workflows/                 # Windows CI
└─ Azmcp.slnx                         # 解决方案入口
```

`bin/`、`obj/` 和 `.work/` 是生成产物，不属于逻辑代码结构。

## 服务启动链

```mermaid
flowchart LR
    Program["Program.Main"] --> Options["ServerOptions.Parse"]
    Options --> Host["ServerHost.CreateHttpApplication"]
    Host --> Config["加载 Cloud / Entra / IsolationSettings"]
    Config --> DI["注册服务、Repository、HTTP Client"]
    DI --> Conditional["按配置注册 Worker / Notification / Logging"]
    Conditional --> Endpoints["/mcp + /health"]
```

建议从以下顺序阅读：

1. [`Program.cs`](../../src/Azmcp.Server/Program.cs)：进程入口和启动失败边界。
2. [`ServerHost.cs`](../../src/Azmcp.Server/Hosting/ServerHost.cs)：完整组合根、认证和端点。
3. [`McpToolRouter.cs`](../../src/Azmcp.Server/Commands/McpToolRouter.cs)：工具可见性与路由。
4. [`IsolateCommand.cs`](../../src/Azmcp.Server/Commands/IsolateCommand.cs)：MCP 协议、elicitation
   和错误映射。
5. [`IsolationService.cs`](../../src/Azmcp.Server/Services/IsolationService.cs)：预览、批准和
   查询的领域规则。
6. [`IsolationWorker.cs`](../../src/Azmcp.Server/Services/IsolationWorker.cs) 与
   [`IsolationOperationProcessor.cs`](../../src/Azmcp.Server/Services/IsolationOperationProcessor.cs)：
   后台执行和对账。

## 模块职责

### `Authentication`

| 文件 | 职责 |
| --- | --- |
| `AzureCloudSettings.cs` | 选择 Azure Public / Azure China 的 Entra、ARM、Graph 和 PostgreSQL 端点 |
| `EntraSettings.cs` | 校验服务端配置，判断 MCP 基础权限和隔离专用权限 |
| `IsolationCallerContext.cs` | 从已认证请求提取稳定调用者 ID 与隔离权限 |
| `HostingEnvironmentTokenCredentialProvider.cs` | Environment -> Managed Identity -> Azure CLI 凭据链 |
| `OnBehalfOfTokenCredentialProvider.cs` | 通用 OBO 支持；启用隔离时不允许使用 |

### `Commands`

| 文件 | 职责 |
| --- | --- |
| `McpToolRouter.cs` | 仅在非只读、功能启用且调用者有权限时暴露 `isolate` |
| `IsolateCommand.cs` | 输入/输出 Schema、MCP 调用适配、MRTR/elicitation、错误清洗 |

命令层不直接编写 SQL 或 ARM PATCH；它负责协议与领域服务之间的边界。

### `Models`

| 文件 | 职责 |
| --- | --- |
| `IsolateOptions.cs` | `preview`、`confirm`、`status`、`cancel`、`query` 的严格输入解析 |
| `IsolationModels.cs` | 候选、计划、操作、查询摘要、结果和 ARM 基线记录 |
| `IsolationOperationStatus.cs` | 持久化状态常量 |
| `NotificationModels.cs` | 通知记录与状态 |
| `AzureResourceId.cs` | 资源 ID 规范化和 Web App / VM 类型校验 |
| `AzmcpJsonContext.cs` | System.Text.Json 源生成上下文 |

### `Services`

| 文件 | 职责 |
| --- | --- |
| `IsolationService.cs` | 业务编排：库存查找、计划摘要、批准绑定、入队、状态查询、取消和查询 |
| `PostgresIsolationRepository.cs` | 库存读取、原子取消、调用者范围查询、操作持久化、租约、终态事务和通知 Outbox |
| `AppServiceIsolationExecutor.cs` | ARM GET、只修改一个字段的条件 PATCH、回读基线 |
| `VirtualMachineIsolationExecutor.cs` | 获取 VM/NIC 基线、创建每 NIC deny-all NSG、条件更新关联与回读验证 |
| `IsolationWorker.cs` | 回收过期预览，并轮询领取待执行操作 |
| `IsolationOperationProcessor.cs` | 基线核对、写入、回读、重试、失败对账 |
| `IsolationSettings.cs` | 功能开关、保护资源、时效、Worker 与通知参数校验 |
| `PostgresConnectionFactory.cs` | 使用 Entra 令牌建立 PostgreSQL 连接 |

### `Services/Notifications`

| 文件 | 职责 |
| --- | --- |
| `IsolationNotificationFactory.cs` | 从隔离终态创建不含敏感批准信息的邮件 |
| `NotificationWorker.cs` | 清理未知发送租约并轮询 Outbox |
| `NotificationOperationProcessor.cs` | Graph 发送、有限重试和终态记录 |
| `GraphMailSender.cs` | 构造并调用云环境对应的 Graph `sendMail` |
| `PostgresNotificationRepository.cs` | 通知领取、租约、接受、重排与失败 |
| `NotificationTokenCredentialProvider.cs` | 复用控制身份或选择独立通知 UAMI |

### `Services/Logging`

Serilog 先写 stderr；启用 PostgreSQL 日志时：

1. `PostgresSerilogSink` 对来源分类并仅保留安全属性；
2. `PostgresLogQueue` 提供有界内存队列；
3. `PostgresLogBackgroundService` 批量消费；
4. `PostgresLogWriter` 写入 `isolation.service_logs`。

请求处理不等待数据库日志写入。

## 库存 Runbook 结构

[`Scan-AzurePublicInventory.ps1`](../../infra/runbooks/Scan-AzurePublicInventory.ps1) 是独立的
PowerShell 7.6 工作负载，主要阶段为：

```mermaid
flowchart LR
    Validate["参数与订阅校验"] --> Query["Resource Graph 查询"]
    Query --> Owners["公网 IP 与 Owner 关联"]
    Query --> Endpoints["平台端点提取"]
    Query --> AzureDns["Azure DNS 记录"]
    Endpoints --> Resolve["DoH 并行解析"]
    AzureDns --> Resolve
    Owners --> Dedup["证据去重"]
    Resolve --> Dedup
    Dedup --> Publish["PostgreSQL 单事务发布"]
    Publish --> Verify["验证 complete 代次"]
```

Runbook 运行时下载并校验固定哈希的 Npgsql 包；收集或 DNS 失败时不发布新代次。

## 基础设施代码

| 路径 | 职责 |
| --- | --- |
| `infra/control-plane/main.bicep` | 订阅级编排入口 |
| `modules/control-app-service.bicep` | App Service Plan、Web App、应用设置、诊断 |
| `modules/postgresql.bicep` | Flexible Server、数据库、Entra 管理员、网络配置 |
| `modules/automation-scanner.bicep` | Automation、运行时环境、Runbook shell、可选调度 |
| `modules/subscription-reader.bicep` | 扫描身份的订阅 Reader |
| `modules/isolation-rbac.bicep` | 控制身份对批准目标的精确范围角色 |
| `infra/postgres/000-007` | Inventory、隔离操作、VM NIC 基线、Worker、通知与任务管理的顺序迁移 |

## 测试地图

| 行为 | 主要测试 |
| --- | --- |
| ARM 基线、China scope、ETag PATCH | `AppServiceIsolationExecutorTests.cs` |
| Entra、云环境、scope/role、启动参数 | `AuthenticationTests.cs` |
| HTTP MCP、工具发现、elicitation、只读模式 | `HttpProtocolTests.cs` |
| 命令协议与错误清洗 | `IsolateCommandTests.cs`、`IsolateOptionsTests.cs` |
| 目标消歧、保护资源、计划、批准和状态 | `IsolationServiceTests.cs` |
| Worker 漂移、写入、回读、重试和租约 | `IsolationOperationProcessorTests.cs` |
| Graph、Outbox、通知配置 | `GraphMailSenderTests.cs`、`Notification*Tests.cs` |
| 安全日志属性与来源分类 | `PostgresSerilogSinkTests.cs` |
| 库存扫描脚本 | `tests/inventory-runbook.Tests.ps1` |
| Entra 配置脚本 | `tests/entra-app-registration.Tests.ps1` |

## 常见改动入口

| 需求 | 首选入口 | 必须同步检查 |
| --- | --- | --- |
| 增加 MCP action 或字段 | `IsolateOptions.cs`、`IsolateCommand.cs` | JSON Schema、结果模型、HTTP/命令测试、文档 |
| 修改批准规则 | `IsolationService.cs`、`IsolateCommand.cs` | plan digest、调用者绑定、elicitation 测试 |
| 修改 Azure 写行为 | `AppServiceIsolationExecutor.cs` | Processor 对账、ETag、回读测试、RBAC 文档 |
| 增加状态 | 状态常量、Processor、SQL constraint | Repository、结果模型、通知、状态机文档 |
| 修改队列语义 | `PostgresIsolationRepository.cs` | SQL 索引/约束、多实例与租约测试 |
| 增加库存来源 | Runbook 的 Resource Graph 查询与映射阶段 | 证据来源、去重、失败原子性测试 |
| 修改通知 | `Services/Notifications` | Outbox 迁移、Graph 权限、未知发送结果策略 |
| 修改部署资源 | `infra/control-plane` | 参数文件、部署文档、what-if 与 Bicep build |

## 构建与验证入口

```powershell
dotnet restore .\Azmcp.slnx
dotnet build .\Azmcp.slnx --no-restore
dotnet test --project .\tests\Azmcp.Server.Tests\Azmcp.Server.Tests.csproj `
  --no-restore --filter-not-trait 'TestType=Live'
pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1
```

详细开发流程以 [开发文档](../development.md) 为准。
