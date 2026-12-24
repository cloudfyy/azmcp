# 项目地图

本文档集从业务、运行时、调用链和代码组织四个角度描述 `azmcp`。它适合以下读者：

- 需要快速判断系统用途、边界和风险的业务负责人或安全负责人；
- 需要部署、授权和运维控制面的平台工程师；
- 需要修改 MCP 服务、库存扫描或通知链路的开发者；
- 需要审计一次隔离操作证据链的事件响应人员。

## 一句话定位

`azmcp` 是一个面向 Azure Web App、Function App 和 Virtual Machine 的应急网络隔离控制面。调用者通过
受 Microsoft Entra 保护的 MCP 资源专用隔离工具提交事件上下文；系统先生成可审计预览，
经显式批准后异步禁用应用公网访问，或为 VM 的所有 NIC 附加入站/出站 deny-all NSG，
并通过 ARM 回读验证结果。

## 阅读导航

| 文档 | 解决的问题 |
| --- | --- |
| [业务地图](business.md) | 为什么存在、谁参与、业务闭环是什么、系统不做什么 |
| [架构地图](architecture.md) | 系统由哪些组件组成、如何部署、信任边界与数据模型是什么 |
| [配置与认证](configuration-authentication.md) | 配置如何加载、JWT 与两级授权如何工作、各类身份如何分工 |
| [流程与时序](flows.md) | 库存、预览、批准、执行、查询和通知如何协作 |
| [代码结构](codebase.md) | 从哪里开始读代码、模块职责、依赖方向和测试覆盖在哪里 |

## 系统边界速览

```mermaid
flowchart LR
    Caller["事件响应人员 / MCP Agent"] -->|"OAuth + MCP resource-specific isolation"| Control["azmcp 控制服务"]
    Scanner["Azure Automation 库存扫描"] -->|"完整库存代次"| Db[("Azure Database for PostgreSQL")]
    Control -->|"读取库存、写入操作与租约"| Db
    Control -->|"GET / PATCH / GET"| Arm["Azure Resource Manager"]
    Arm --> AppTarget["目标 Web App / Function App"]
    Arm --> VmTarget["目标 VM / NIC / NSG"]
    Control -. "可选终态通知" .-> Graph["Microsoft Graph"]
    Graph --> Mail["事件邮箱 / 邮件组"]
```

## 核心设计原则

1. **先预览、后批准、再执行**：预览不写 Azure；批准只入队；后台 Worker 执行变更。
2. **按类型限制变更面**：Web App / Function App 只支持顶层 `Microsoft.Web/sites` 并修改
    `properties.publicNetworkAccess`；VM 为每张 NIC 创建并关联专用的入站/出站 deny-all NSG。
3. **证据绑定**：计划摘要绑定调用者、事件单、目标、ARM 基线、库存代次和有效期。
4. **并发保护**：ETag、基线哈希、数据库租约和资源级串行化共同阻止盲写和重复写。
5. **失败显式化**：无法确认最终状态时进入 `ManualRequired`，不把未知结果包装为成功。
6. **不自动恢复**：系统只保存人工恢复步骤，不自动回滚隔离。
7. **身份分离**：调用者权限、控制服务身份、库存身份、可选通知身份和数据库管理员职责彼此分离。
8. **权限纵深防御**：资源类型专用 Azure 角色在批准的管理组或订阅作用域分配；应用层保护列表、
    审批、ETag 与 ARM 回读继续约束实际写入。

## 主要技术栈

| 层次 | 技术 |
| --- | --- |
| 服务进程 | .NET 10、ASP.NET Core、Model Context Protocol |
| 身份认证 | Microsoft Entra、JWT Bearer、Managed Identity / Azure Identity |
| 持久化与队列 | Azure Database for PostgreSQL、Npgsql、数据库租约 |
| Azure 控制 | ARM REST API、条件 PATCH、Azure China 为默认云 |
| 资产发现 | Azure Automation PowerShell 7.6、Azure Resource Graph、Azure DNS、DNS over HTTPS |
| 通知 | Microsoft Graph `sendMail`，PostgreSQL Outbox |
| 基础设施 | Bicep、Windows Azure App Service、Automation Account、PostgreSQL Flexible Server |
| 可观测性 | Serilog、stderr、可选 PostgreSQL 结构化日志、可选 Log Analytics |
| 测试 | xUnit v3、Microsoft Testing Platform、NSubstitute、PowerShell 测试脚本 |

## 权威资料

项目地图用于建立全局心智模型。涉及部署参数、权限或操作命令时，以现有专项文档为准：

- [初始化、部署、配置与全流程验收总指南](../azmcp-end-to-end-deployment-and-acceptance.zh-CN.md)
- [隔离操作契约](../isolation-mcp.md)
- [MCP 使用者上手指南](../mcp-user-getting-started.md)
- [MCP 聊天 SOP（虚构演练）](../mcp-chat-sop.md)
- [配置参考](../configuration.md)
- [组织级 RBAC](../organization-rbac.md)
- [控制面部署](../control-plane-deployment.md)
- [库存 Runbook](../inventory-runbook.md)
- [PostgreSQL 控制身份](../postgres-control-principal.md)
- [PostgreSQL 初始化与清理（中文）](../postgres-initialization-cleanup.zh-CN.md)
- [开发与测试](../development.md)
