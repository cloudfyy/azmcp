# WAF 域名隔离变更 SOP：数据库 008、部署、验收与回退

> 历史文档：WAF hostname工具和执行器已经移除。新操作按
> [Application Gateway专用子网 NSG隔离](application-gateway-v2-nsg-isolation.md)执行。
> 本文仅用于识别旧终态记录、008来源和既有证据，不得作为当前功能部署SOP。

适用范围：azmcp 新增 Application Gateway WAF v2 精确 Host 隔离。先在独立实验环境走完整流程；实验通过不代表生产授权、兼容任意网关拓扑或已启用生产。接口和拓扑细节见 [WAF 指南](application-gateway-waf-isolation.md)，控制面发布见 [部署指南](control-plane-deployment.md)。

## 0. 建立变更单和开关

- 记录云、租户、订阅、区域、App/slot 精确 ID、应用库与数据库角色、新旧 ZIP 部署记录和哈希、Worker MI 对象 ID、实验网关与策略、计划/API、回退负责人和窗口。预先验证操作者分别可执行 DBA 迁移、受控发布、授权和人工恢复。调用者仅获 MCP 权限，不能以其 Azure 权限替代 Worker 的实际权限。
- 找齐同一队列的进程、槽位、旧副本和发布中的实例。无法证实队列消费者边界时，建独立 App、MI、数据库和独占 WAF 夹具，不把新旧 Worker 混用。现有环境先暂停新写入、排空在途操作、做可核验备份。实验新库确认名称未占用并保留明确归属标签；不操作旧库或共享 App Settings。
- WAF 白名单先空；不改 Scanner 范围、Runbook 或调度，不在租户根扫描，不授予宽域 Network Contributor。应用配置的部署更新可能覆盖手工设置，先审阅差异，仅保存非秘密变更摘要。

## 1. 数据库升级：选一条，先于新 Worker

1. 由授权 DBA 确认正确服务器、应用库、TLS 主机名验证与角色对象 ID。应用库不能是 `postgres` 或系统模板库。新库先在 `postgres` 创建/核对项目角色，再切换到应用库；现有库重用经核验的角色，不新增管理员，也不提升 Worker。独立精确网关实验不运行扫描，可用专用非管理员、`NOLOGIN` scanner 占位角色；正式扫描环境必须映射实际 Scanner MI。
2. **推荐：**复制 [`upgrade-to-current.sql`](../infra/postgres/upgrade-to-current.sql)，只填顶部 `azmcp.expected_database`、`azmcp.control_role`、`azmcp.scanner_role`，记录源文件哈希；用一个连接完整执行。它能从空库、`006`、`007` 追平到 `008`，能继续验证 `008_unvalidated`，也能无持久修改地复跑已验证 `008`。不要再执行编号脚本。
3. **编号路线：**确认已有且验证通过的 `007` 时，才单独运行 [`008-application-gateway-waf.sql`](../infra/postgres/008-application-gateway-waf.sql)。若更早，按 [数据库指南](postgres-control-principal.md) 逐步达到 `007`；已到 `008` 不跑 `007`。不执行 `reset-project*.sql`，不因陌生结构自行修复或清空。
4. `psql` 用 `-X -v ON_ERROR_STOP=1 -f <已填值的脚本>`，凭据走获准机制，不把秘密放命令行、工单或报告。保持脚本自己的事务，不使用 `--single-transaction`。DDL 与约束验证分为两个事务；后半失败可能已安装列和未验证约束。停在升级门槛，核实际状态、排除锁或异常数据再继续；追平路线可重跑同一完整脚本。

**放行判据：**追平输出 `verified_version=008`、`waf_check_validated=true`、`control_can_update_waf_reconciliation=false`、`UPGRADED` 或 `UP_TO_DATE`。另外独立查 `pg_constraint.convalidated`、CHECK 包含三个目标类型、`waf_write_reconciled_at` 是可空 `timestamptz`，并以 `has_column_privilege` 确认控制角色可读、不可更新。已有库在停写窗口对照既有行（数量、ID 与基线 JSON）及 ACL；空库不伪造业务测试数据。**即使白名单为空，新 Worker 查询也引用该列，不能跳过。**

## 2. 发布与授权

| 阶段 | 动作 | 再往下的门槛 |
| --- | --- | --- |
| 构建和发布 | 本地升级矩阵、非 Live .NET 回归；构建新目录的 framework-dependent ZIP，核 DLL、runtimeconfig、`web.config`、可见制品哈希；发布到已批准 App。保留 Azure 端部署记录，别把本地 HEAD 当线上制品 | 新站健康、认证挑战、有效调用者发现；WAF 暂不出现在 `tools/list`；云 PG 启动日志、租约或已过期探针证明真正轮询，而不是只看 `/health` |
| 独占实验网关 | `WAF_v2`、每个 listener 精确域名、目标为 Basic 路由，实际后端健康、策略全局独占 `Enabled/Prevention`；按目标区域做 Provider 预检再创建。若需委派，专用网关子网使用 `Microsoft.Network/applicationGateways` | 真实网关/策略稳定，目标与对照保持 TLS/SNI 并返回 200；实际新鲜 ETag 标记写成功、陈旧写拿到 412 且标记不丢；随后撤销标记并核对基线 |
| Azure RBAC | 给实际 Worker MI 的对象 ID 分配精确网关 `Reader` 或 `applicationGateways/read`；在精确策略 ID 分配仅 policy `read/write` 自定义角色。角色定义的可分配范围是批准的 RG，不等于分配作用域 | 回读角色定义和分配 ID、作用域及对象 ID；不授网关写、策略删、角色分配写；不以操作者写成功替代 MI |
| 开白名单 | 确认所有消费者均为同一 WAF 兼容发布，将精确策略 ID 写入 `Isolation__GatewayWafPolicyIds__N`；固定经过验证的 `Isolation__GatewayWafArmApiVersion` | `tools/list` 出现 `isolate_application_gateway_hostname`，其他设置、受保护基础设施和旧工具行为不变 |

Windows IIS 的入口要检 **ZIP 根目录的实际 `web.config`**，不能只检源码。推荐 .NET 10 框架依赖包：`processPath="dotnet"`、`arguments=".\azmcp-quar.dll"`，无 `azmcp-quar.exe`；如果实验确需 Windows 自包含包，实际的 EXE 入口 `processPath=".\azmcp-quar.exe"` 不应再携带 DLL 参数，保持 `hostingModel="outofprocess"`。修正打包后重新计算 ZIP 哈希，核实际部署记录和健康状态。

## 3. 已部署版本的验收流水

1. **能力与拒绝门禁：**使用真实 Copilot 连接受认证 HTTPS MCP；工具发现与健康分别记录。空白名单验证缺工具；启用后确认独立 WAF 工具及五动作。对实验请求验证缺少精确 hostname、错误的 `networkDirection` 等返回拒绝且无计划。共享策略、通配 listener、重写、重定向、Detection 等按 [WAF 指南](application-gateway-waf-isolation.md) 在隔离夹具或离线覆盖，明确区分证据层。
2. **只预览：**输入精确网关 ID、目标 hostname 和工单，保留 `operationId`、digest、到期时间和计划；独立核查仍无命名规则或策略差异。另用一个未批准的计划跑 `status`、`cancel`、`query`，验 `Cancelled` / 0 次。该操作不得用于后续批准。
3. **批准和实际写入：**新计划由授权人批准，能用 Elicitation 则用表单；否则用绑定同一 ID 和 digest 的准确 `APPROVE` 文本。只提交一次；未知响应只查原操作。Worker 终态必须是 `Isolated`，数据库同一行 `attempt_count=1`，有排队/领取/验证/完成时间；按精确策略和窗口查 ARM 活动记录并核写入者为 Worker MI。独立 ARM 读回核对唯一命名规则、优先级、精确 Host，不以库中终态替代流量。
4. **真实对照：**独立 TLS 信任和 SNI，目标和对照必须走同一前端。基线、隔离和恢复三个阶段各取至少 3 对连续样本，分别为 **200/200 → 403/200 → 200/200**。不把 TLS/传输失败当 403，也不把 ARM 200 当传播完成。真实 IP/域名库存定位另需新鲜、完整的库存；不要把精确网关 ID 用例当作库存测试。
5. **留证：**记 Copilot 会话及实际动作、操作/工单和资源 ID、发布哈希、日志时间、策略请求/关联 ID、数据库行摘要和流量。脱敏摘要不含 token、私钥、数据库凭据或完整批准文本。禁止把本地处理器或 mock 回执记作部署版真实 MI 结果。

## 4. 恢复、停用与回退是三件事

- **恢复流量另行批准。** 等原操作/提供程序终结，冻结其他写者。用新鲜 GET 和原始策略 ETag（含 `W/`）移除属于该操作的那一条规则；保留其他可写属性、规则、策略和绑定。提供程序可能因策略写入更新网关 ETag；恢复要核当前精确绑定、拓扑和可写内容，不能用“网关 ETag 必须等于隔离前”替代，也不能放宽隔离审批时的基线检查。不重放隔离、不用旧整份快照。只发一次条件 PUT；回读首次可能仍 `Updating`，有界等待 `Succeeded/Running` 并对比哈希、三对探针都为 200/200。遇 412 或未知先人工作业对账，不重发。
- **停用新操作。** 清掉所有实例及配置源中的 WAF 白名单，再验证工具发现确实消失。禁用不移除现存规则，也不取消在途写。在整个数据库而不是当前调用者的 `query` 核对 `PendingApproval/Queued/Running/Verifying` 都为空。`ManualRequired` 需先查 ARM 与真实流量；如必须解除对账闸，仅 DBA 按文档的完整条件处理单个记录。
- **发布回退。** 没有活跃/未对账工作前，不换版本。保留 `008` 和历史；只有确认回退版本可处理保存的 WAF 历史和队列才允许切回。不能简单回退编号 SQL。实验清理仅移除本轮所属的精确 RBAC 分配/角色与资源组、新库/新角色（需先停止新站消费者、留存非秘密证据、无其他依赖）；独立 ARM 读取 404、数据库查询无新库和新角色，不能只凭删除 202。

## 5. 管理组库存不与 WAF 绑定

精确网关 ID 的 WAF 验收可在无 Scanner 的独立数据库完成。测试管理组库存需要获准的非根范围和明确订阅清单、Scanner MI 在该范围的 Reader、新发布的 `ManagementGroupIds` Runbook。启动者只需 Automation Job 的执行和读回权限；只有授权人员需要在管理组创建 Reader 分配，不要求运行者本人是管理组管理员。参见 [管理组库存 SOP](management-group-inventory-scan-sop.md)。
