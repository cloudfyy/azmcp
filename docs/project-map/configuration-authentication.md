# 配置与认证地图

本文从运行时角度说明配置如何进入进程、请求如何通过 Microsoft Entra 验证，以及调用者身份、控制服务身份、库存身份和通知身份如何分工。完整参数和操作命令仍以[配置参考](../configuration.md)、[组织级 RBAC](../organization-rbac.md)和 [PostgreSQL 控制身份](../postgres-control-principal.md)为准。

## 配置加载链

```mermaid
flowchart LR
    Json["发布目录 appsettings.json"] --> Builder["ASP.NET Core 默认配置"]
    EnvJson["appsettings.{Environment}.json"] --> Builder
    UserSecrets["Development user secrets"] --> Builder
    Env["环境变量\n双下划线映射层级"] --> Builder
    Args["ServerOptions.Parse\n--urls / --read-only"] --> Host["ServerHost"]
    Builder --> Validate["Cloud -> Entra -> Isolation 启动校验"]
    Validate --> Host
```

- 配置根目录固定为 `AppContext.BaseDirectory`，即发布程序集所在目录。
- ASP.NET Core 默认配置源生效，环境变量覆盖 JSON；例如 `Isolation__Enabled` 对应 `Isolation:Enabled`。
- 原始命令行参数不会进入通用配置系统。`server start`、`--urls` 和 `--read-only` 只由 `ServerOptions.Parse` 处理。
- `Entra:TenantId`、`Entra:ClientId` 和 `Mcp:Resource` 是 HTTP 宿主的必需配置，即使隔离功能关闭也会在启动时校验。
- 启动时只校验格式和条件关系，不探测 PostgreSQL、ARM、Graph 或真实 RBAC；依赖连通性在首次使用时暴露。

### 监听地址优先级

1. `--urls`；
2. ASP.NET Core 的 `urls` 配置，例如 `ASPNETCORE_URLS`；
3. `ASPNETCORE_PORT`，绑定到 `http://127.0.0.1:<port>`；
4. Kestrel 默认监听行为。

`--urls` 只接受 HTTPS origin 或 loopback HTTP origin，且不能包含凭据、查询、片段或非根路径。`Mcp:Resource` 是对客户端发布的外部资源 URL，必须精确以 `/mcp` 结尾；它与监听地址不是同一个概念。

## 关键配置组

| 配置组 | 关键内容 | 启动或启用条件 |
| --- | --- | --- |
| `AzureAuth` | 云环境、下游身份策略、可选 UAMI client ID | 云仅允许 `AzurePublic` / `AzureChina`；隔离启用时策略必须是 `HostingEnvironmentIdentity` |
| `Entra` | tenant、服务端应用 client ID、可选 OBO secret | tenant/client ID 必须是非空 UUID；OBO 需要 secret |
| `Mcp` | 对外发布的 protected resource URL | 必须是 HTTPS `/mcp`，仅 loopback 可用 HTTP |
| `Isolation` | PostgreSQL、ARM API 版本、库存/预览时效、保护资源、Worker | 启用时必须提供数据库主体，并保护 Automation、PostgreSQL 和控制 App Service |
| `Isolation:Notification` | Graph 发件人、收件人、状态、租约与重试 | `Enabled=true` 且至少一个收件人才处于 Active；Active 时校验发件人和地址 |
| `Logging` | Serilog 默认级别和分类覆盖 | stderr 始终使用；PostgreSQL 日志还要求隔离启用且 `LogToPostgres=true` |

仓库 `appsettings.json` 以安全本地默认值关闭隔离；控制面 Bicep 通过 App Service 环境变量覆盖这些值，默认启用隔离、使用 Azure China、系统分配托管身份，并自动加入三个控制面保护资源 ID。Bicep 不执行数据库迁移、Entra 应用注册或应用发布。

### 条件注册矩阵

| 运行时能力 | 注册条件 |
| --- | --- |
| `/mcp`、`/health`、OAuth protected-resource metadata | HTTP 宿主成功启动 |
| PostgreSQL 日志 Writer | `Isolation:Enabled && Isolation:LogToPostgres` |
| 隔离 Worker | `Isolation:Enabled && WorkerEnabled && !--read-only` |
| 通知 Worker | `Isolation:Enabled && Notification.IsActive && !--read-only` |
| 隔离工具发现 | 非只读、隔离已启用、调用者有隔离权限 |

`--read-only` 表示禁止隔离工具及其执行 Worker，并不表示进程绝不写数据库：若 PostgreSQL 日志已启用，日志 Writer 仍会写入 `isolation.service_logs`。

## 入站认证与两级授权

```mermaid
flowchart LR
    Client["MCP Client / Agent"] -->|"Bearer token"| Jwt["JWT Bearer\n签名 / issuer / audience / lifetime"]
    Jwt --> Basic{"McpAccess"}
    Basic -->|"scp: Mcp.Tools.Basic\n或 roles: Mcp.Tools.Basic.All"| Mcp["/mcp"]
    Mcp --> Discover["tools/list"]
    Mcp --> Call["tools/call"]
    Discover --> Isolate{"Isolate 权限 +\n启用 + 非只读"}
    Call --> Guard["IsolateCommand 二次门禁"]
    Isolate --> Tools["两个资源专用隔离工具"]
    Guard --> Actor["actor_id = tid:(oid 或 sub)"]
```

JWT Bearer 使用服务端应用 `Entra:ClientId` 作为 audience，关闭 claim 名映射，并验证 issuer、audience、生命周期和签名。Azure China 同时接受当前 `login.partner.microsoftonline.cn` issuer 与兼容的 `login.chinacloudapi.cn` v2 issuer。

授权分两层：

1. `/mcp` 的 `McpAccess` 策略要求 `Mcp.Tools.Basic` delegated scope 或 `Mcp.Tools.Basic.All` application role；无令牌通常是 401，有效令牌但缺权限是 403。
2. 两个隔离工具还要求 `Mcp.Tools.Isolate` scope 或 `Mcp.Tools.Isolate.All` role。工具列表会隐藏无权工具，但直接调用仍由命令层和调用者上下文再次检查，工具隐藏不是安全边界。

`/health` 和 `/.well-known/oauth-protected-resource/mcp` 允许匿名访问；服务不提供匿名 MCP、动态客户端注册或登录 UI。

## 调用者与操作归属

| 入站流 | 权限 claim | `actor_id` 主体 | 语义 |
| --- | --- | --- | --- |
| Delegated user | `scp` | 用户 object ID | 操作归属于租户中的用户 |
| Client credentials | `roles` | Agent service principal object ID | 共用同一 service principal 的 Agent 共享操作命名空间 |

`actor_id` 由 `tid` 与 `oid` 组成；缺少 `oid` 时实现回退到 `sub`。预览摘要、确认、状态、取消和查询均绑定该标识，数据库查询也按 actor 过滤。调用者传入的实例名、IP 或自定义 header 不能替代 Entra 主体形成安全隔离。

## 下游身份链

```mermaid
flowchart TB
    Caller["已通过 MCP 授权的调用者"] --> Audit["actor_id / 审批与审计"]
    Hosting["控制服务 hosting credential"] --> ARM["ARM：Web / VM / NIC / NSG"]
    Hosting --> PG["PostgreSQL token 作为连接密码"]
    Hosting -. "默认复用" .-> Graph["Graph sendMail"]
    NotifyUami["可选通知 UAMI"] -. "配置后替代默认" .-> Graph
    ScannerMi["Automation system-assigned MI"] --> Inventory["ARG / ARM / DNS + 库存写入"]
```

- `HostingEnvironmentIdentity` 的凭据链为 `EnvironmentCredential -> ManagedIdentityCredential -> AzureCliCredential`。生产 Bicep 使用控制 App Service 的系统分配托管身份；本地开发通常落到 Azure CLI。
- ARM、PostgreSQL 与默认 Graph 通知共享 hosting credential，但使用各自云环境的 token scope。PostgreSQL 不保存静态密码；访问令牌作为 Npgsql 密码，用户名是预先创建的 Entra 数据库主体。
- 通知可配置独立 UAMI，从而把 Graph `Mail.Send` 与 Azure 写权限分离。
- Automation Runbook 使用自己的托管身份和数据库 scanner principal，不经过控制服务凭据链。
- `OnBehalfOf` 只接受同租户 delegated user token，并要求 `Entra:ClientSecret`；app-only token 会被拒绝。隔离启用时 `IsolationSettings` 在启动阶段硬性拒绝 OBO，确保 Azure 写操作由控制身份承担。

## 权限边界

MCP scope/role、Azure RBAC、PostgreSQL grant 和 Graph application permission 是四套独立权限：

| 权限面 | 授予对象 | 控制内容 |
| --- | --- | --- |
| Entra MCP scope / role | 用户或 Agent service principal | 能否访问 `/mcp`、发现和调用隔离工具 |
| Azure RBAC | 控制服务身份 | 能否读取/修改 Web App、VM、NIC 和 NSG |
| PostgreSQL grant | 控制服务或扫描数据库主体 | 能否读取库存、写操作、租约、通知和日志 |
| Graph permission | hosting identity 或通知 UAMI | 能否以配置邮箱发送终态邮件 |

当前授权模板把 App Service 与 VM 权限拆成两个资源类型专用角色，但角色分配发生在批准的管理组或订阅作用域并向下继承，不是逐个目标资源的精确授权。`ProtectedResourceIds` 是应用层拒绝列表，不是 Azure RBAC deny assignment；因此部署范围、独立身份、保护列表、预览审批、ETag 和 ARM 回读必须共同工作。

## 启动与请求失败边界

| 阶段 | 典型结果 |
| --- | --- |
| 配置格式或组合错误 | 进程启动失败，退出码 1 |
| JWT 缺失或验证失败 | 401 |
| 缺 Basic scope/role | `/mcp` 返回 403 |
| 缺 Isolate scope/role | 工具不显示；直接调用仍返回 403 |
| 隔离关闭 | 工具不显示；直接调用返回 503 |
| `--read-only` | 工具不显示；直接调用返回 403；隔离/通知 Worker 不启动 |
| 下游身份或 RBAC 失败 | 工具返回清洗后的 401/403/502，详细信息只进入安全日志 |
| PostgreSQL 不可用 | 请求或后台处理返回依赖失败；启动本身不探测数据库 |
| Graph 通知失败 | 通知记录失败，但不改变隔离操作终态 |
