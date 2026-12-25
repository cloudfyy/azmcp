# 管理组级库存扫描脚本化设计

> 状态：设计评审稿，暂不执行。
>
> 本文只定义脚本边界、接口、安全策略和验收标准。脚本未经评审、离线测试和 Azure what-if 确认前，不得用于生产变更。仓库中若存在同名或相关草稿脚本，不代表已经通过设计评审。

## 1. 背景

上一生产基线提交为 `68408f0`（`12/24日生产部署`）。当前增量目标是：

- 将公网库存 Runbook 从订阅级扫描提升为管理组级扫描；
- 资产查询仍使用 `managementGroups`。独立枚举 ARM 后代订阅用于覆盖对账，不将它们改作 ARG 的 `subscriptions` 输入；ARM 后代和 ARG 订阅容器两边 ID 集合不一致时拒绝发布；
- 单次扫描唯一主机名上限调整为 `50000`；
- DNS 并发仍为 `12`，50000 不是并发数；
- 管理组下后代订阅通过继承的内置 Reader 被扫描；
- 不修改 PostgreSQL schema；
- 不新增或修改 SQL 迁移；
- 保留失败不发布新 generation、继续使用上一完整 generation 的行为。

当前手工 SOP 涉及控制面部署、管理组 RBAC、Runbook 发布、手工 Job 验收、调度恢复和旧权限清理。脚本化的目的不是做成“一键全改”，而是减少重复命令，同时维持权限分离和可停止点。

## 2. 设计结论

推荐采用 **4 个阶段、3 个新增脚本、复用 1 个现有脚本**：

| 阶段 | 脚本 | 状态 | 权限边界 |
| --- | --- | --- | --- |
| 1 | `scripts/Deploy-InventoryManagementGroupControlPlane.ps1` | 新增 | 控制面订阅部署 |
| 2 | `scripts/Deploy-InventoryManagementGroupReader.ps1` | 新增 | 管理组 RBAC |
| 3 | `scripts/Deploy-InventoryRunbook.ps1` | 复用 | Automation Runbook 内容发布 |
| 4 | `scripts/Invoke-InventoryManagementGroupRunbook.ps1` | 新增 | Automation Job 启动与验收 |

不建议：

- 用一个总脚本串行完成全部写操作；
- 让控制面订阅部署自动创建管理组角色分配；
- 在验收通过前自动启用调度；
- 自动删除旧订阅级 Reader；
- 为本次变更增加 SQL 迁移或本地状态数据库。

## 3. 为什么选择四阶段

### 3.1 权限隔离

四个阶段分别需要不同权限：

1. 订阅部署权限；
2. 管理组 `Microsoft.Authorization/roleAssignments/write`；
3. Automation Runbook 内容写入权限；
4. Automation Job 启动和读取权限。

拆开后，操作人可以使用不同审批身份执行不同阶段，不必让一个脚本同时持有所有高权限。

### 3.2 清晰停止点

每个阶段完成后都可以停止并独立检查：

- 控制面部署默认不部署调度；升级前须单独确认已有扫描调度已停用或解除绑定；
- Reader 分配后，还没有发布或运行新 Runbook；
- Runbook 发布后，还没有写数据库；
- 验收脚本默认只读，显式确认后才发布 generation。

### 3.3 可回滚

每个阶段都有独立回滚边界：

- 控制面可以恢复上一版本参数和模板；
- 管理组 Reader 可以按精确 assignment ID 删除；
- Runbook 可以重新发布上一提交版本；
- 验收失败不会替换上一完整库存代次。

## 4. 总体流程

```mermaid
flowchart TD
    A[阶段1 控制面本地检查和 what-if] --> B{显式 Apply?}
    B -- 否 --> Z1[停止并评审]
    B -- 是 --> C[部署控制面 调度关闭]
    C --> D[阶段2 MG Reader what-if]
    D --> E{显式 Apply?}
    E -- 否 --> Z2[停止并评审]
    E -- 是 --> F[创建精确 MG Reader]
    F --> G[阶段3 Runbook WhatIf]
    G --> H[发布并回读校验 Runbook]
    H --> I[阶段4 只读 Automation Job]
    I --> J{摘要和规模正常?}
    J -- 否 --> Z3[停止 保留上一完整代次]
    J -- 是 --> K[显式 Publish 正式 Job]
    K --> L[数据库和 MCP 查询验收]
    L --> M[重新部署控制面并启用调度]
    M --> N[观察定时 Job]
    N --> O[人工审核旧订阅 Reader]
```

任一步失败都必须停止，不自动跳过、不自动执行下一阶段。

## 5. 通用脚本约束

所有新增脚本应满足：

- `#Requires -Version 7`；
- `$ErrorActionPreference = 'Stop'`；
- `Set-StrictMode -Version Latest`；
- 使用 `[CmdletBinding(SupportsShouldProcess)]`；
- 写操作必须具有额外显式开关，例如 `-Apply` 或 `-Publish`；
- what-if 或只读模式必须是默认行为；
- 所有 Azure 资源 ID、主体 ID和作用域在写入前精确回显；
- 不读取或保存密码、令牌、数据库连接字符串；
- 不创建包含凭据的本地交接文件；
- 不隐式安装 Azure CLI 扩展；
- 不修改全局 Azure CLI、PowerShell 或系统环境；
- 输出一个结构化 PowerShell 对象，过程日志使用主机输出，不混入返回对象；
- 非零退出表示阶段失败；
- 重复执行应幂等，不能创建随机重复角色分配；
- 不调用 SQL migration；
- 不自动删除任何现有角色分配。

## 6. 阶段一：控制面部署脚本

### 6.1 目的

脚本：`Deploy-InventoryManagementGroupControlPlane.ps1`

负责：

- 验证 Azure CLI、模板和参数文件存在；
- 运行库存 Runbook 离线测试；
- 编译 Bicep；
- 显式覆盖 `scanManagementGroupIds`；
- 默认显式覆盖 `enableScannerSchedule=false`；
- 执行订阅级 `what-if`；
- 仅在 `-Apply` 时执行订阅部署；
- 返回后续阶段需要的控制面输出。

不负责：

- 创建管理组 Reader；
- 发布 Runbook 正文；
- 启动 Automation Job；
- 删除旧订阅 Reader。

### 6.2 输入

建议参数：

| 参数 | 必需 | 说明 |
| --- | --- | --- |
| `SubscriptionId` | 是 | 控制面所在订阅 |
| `ManagementGroupIds` | 是 | 一个或多个批准的非根管理组 ID |
| `Location` | 否 | 订阅部署位置，默认 `chinanorth3` |
| `DeploymentName` | 否 | 默认 `azmcp-control-plane` |
| `TemplateFile` | 否 | 默认控制面 `main.bicep` |
| `ParameterFile` | 否 | 默认控制面 `main.bicepparam` |
| `EnableSchedule` | 否 | 默认不部署调度；仅最终阶段使用 |
| `ScheduleStartTime` | 条件 | 启用调度时必须是未来 UTC 时间 |
| `Apply` | 否 | 未指定时只运行 what-if |
| `SkipLocalValidation` | 否 | 仅故障排查使用，生产流程禁止使用 |

### 6.3 校验

必须校验：

- 管理组 ID 非空、去重且格式合法；
- 参数中没有 `scanSubscriptionIds`；
- 编译模板包含 `scanManagementGroupIds`；
- Job Schedule 使用 `ManagementGroupIds`；
- Job Schedule 不使用 `SubscriptionIds`；
- 未指定 `EnableSchedule` 时不部署调度；已有调度由操作人单独停用或解除绑定；
- 启用调度时开始时间晚于当前 UTC；
- what-if 中没有意外删除 PostgreSQL、Automation Account 或 Web App。

最后一项无法只靠脚本自动判断业务意图，脚本应显示 what-if 并要求人工审批。

### 6.4 输出

部署成功后返回：

- `AutomationAccountResourceId`；
- `ScannerIdentityPrincipalId`；
- `ScannerRunbookName`；
- `ScannerScheduleName`；
- `PostgresHost`；
- `PostgresDatabaseName`；
- 实际管理组列表；
- 调度是否启用。

输出对象供阶段二、三、四显式传参，不落盘。

## 7. 阶段二：管理组 Reader 脚本

### 7.1 目的

脚本：`Deploy-InventoryManagementGroupReader.ps1`

负责：

- 读取目标管理组；
- 获取当前租户 ID；
- 拒绝 Tenant Root；
- 固定使用内置 Reader 角色；
- 执行管理组部署 `what-if`；
- 仅在 `-Apply` 时创建角色分配；
- 回读并验证精确 assignment。

### 7.2 固定角色

角色定义必须固定为：

`/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7`

不允许调用方传入其他角色定义，避免通过脚本扩大权限。

### 7.3 输入

| 参数 | 必需 | 说明 |
| --- | --- | --- |
| `ManagementGroupId` | 是 | 单个批准的非根管理组 ID |
| `PrincipalId` | 是 | Automation 系统分配托管身份 Object ID |
| `Location` | 否 | 管理组部署位置 |
| `DeploymentName` | 否 | 默认 `azmcp-inventory-reader` |
| `TemplateFile` | 否 | 管理组 assignment Bicep |
| `ParameterFile` | 否 | 对应参数文件 |
| `Apply` | 否 | 未指定时只运行 what-if |

如果需要多个管理组，应由调用方逐个运行该脚本。单次只处理一个管理组，便于逐作用域审批和回滚。

### 7.4 精确回读

部署成功后必须确认：

- scope 精确等于目标管理组资源 ID；
- principal ID 精确等于 Automation 身份；
- role definition ID 精确等于内置 Reader；
- 精确 assignment 数量为 1；
- 返回 `RoleAssignmentId`。

不得因 RBAC 传播延迟重复创建不同名称的 assignment。

## 8. 阶段三：Runbook 发布脚本

继续复用：`Deploy-InventoryRunbook.ps1`

原因：

- 已具备 PowerShell 语法检查；
- 已使用 Azure China ARM token；
- 已上传 draft；
- 已回读并比较本地与远端内容；
- 已发布 Runbook；
- 已验证状态为 `Published`；
- 已支持 `ShouldProcess` 和 `-WhatIf`。

不新增“包装脚本调用发布脚本”，避免脚本套脚本和错误输出传播。

执行设计：

1. 先使用 `-WhatIf`；
2. 人工确认 Automation Account、Runbook 名称和源码路径；
3. 再正式发布；
4. 保存返回的 `State`、`RuntimeEnvironment` 和 `SourceBytes` 作为变更证据。

## 9. 阶段四：Runbook 验收脚本

### 9.1 目的

脚本：`Invoke-InventoryManagementGroupRunbook.ps1`

负责：

- 通过 ARM 直接创建 Automation Job；
- 不依赖 Azure CLI `automation` 可选扩展；
- 显式传入 `ManagementGroupIds`；
- 显式传入 `MaxHostNames=50000`；
- 显式传入 `DnsParallelism=12`；
- 轮询 Job 到终态；
- 读取 Job Stream；
- 提取并验证库存摘要；
- 返回结构化验收结果。

### 9.2 默认只读

脚本默认必须设置：

`SkipDatabasePublish=true`

只有显式指定 `-Publish` 时才允许：

- 要求 `PostgresHost` 非空；
- 设置 `SkipDatabasePublish=false`；
- 发布完整 generation。

`-Publish` 不应成为默认值，也不应通过参数文件隐式打开。

### 9.3 输入

| 参数 | 必需 | 说明 |
| --- | --- | --- |
| `AutomationAccountResourceId` | 是 | 完整 Automation Account ID |
| `ManagementGroupIds` | 是 | 扫描管理组列表 |
| `IdentityName` | 是 | PostgreSQL 扫描主体名称 |
| `PostgresHost` | 条件 | `Publish` 时必需 |
| `PostgresDatabase` | 否 | 默认 `inventory` |
| `RunbookName` | 否 | 默认 `ScanAzurePublicInventory` |
| `DnsParallelism` | 否 | 默认 12，范围 1–32 |
| `MaxHostNames` | 否 | 默认 50000，最大 50000 |
| `TimeoutMinutes` | 否 | Job 等待上限 |
| `Publish` | 否 | 未指定时只读 |

### 9.4 终态和摘要检查

接受的成功终态只有 `Completed`。

以下状态必须失败：

- `Failed`；
- `Stopped`；
- `Suspended`；
- 超时未结束。

完成后必须从 Job Stream 中找到摘要，并确认：

- 摘要包含所有请求的管理组；
- `subscriptionCoverage.expected` 和 `subscriptionCoverage.visible` 相等且非零，独立验收与授权范围后代清单对照；
- `hostNames <= MaxHostNames`；
- `mappings`、`uniqueIps` 和 `generationId` 字段存在；
- 正式发布模式下输出包含发布完成证据；
- 没有订阅级输入参数。

## 10. 数据和状态传递

不使用本地 JSON 交接文件作为权威状态，原因：

- 文件可能陈旧；
- 容易混淆环境；
- 可能被错误提交；
- 无法证明 Azure 中的当前状态。

推荐状态来源：

- 阶段一返回对象；
- ARM deployment outputs；
- 管理组 role assignment 回读；
- Runbook 发布回读；
- Automation Job 和 Job Stream；
- PostgreSQL 最新完整 generation 的只读查询。

同一 PowerShell 会话可以将前一步输出对象显式传给下一步；跨会话时应重新从 Azure 回读，不依赖旧本地文件。

## 11. 调度设计

验收前不部署调度。增量部署设为 `enableScannerSchedule=false` 不会停用或移除既有调度；升级前先人工停用旧扫描调度或解除旧关联，并回读确认。

只有以下条件全部满足，才允许再次调用阶段一脚本并指定启用调度：

- 管理组 Reader 精确回读通过；
- Runbook 发布状态为 `Published`；
- 只读 Job 完成；
- 正式发布 Job 完成；
- PostgreSQL 最新 generation 为 `complete`；
- MCP IP/主机名查询正常；
- 调度开始时间为未来 UTC 时间。

阶段一脚本复用同一部署入口恢复调度，不新增第五个脚本。恢复时回读 Runbook 关联，确认没有仍传旧参数或重复触发的关联。

## 12. 旧订阅 Reader 清理

清理不纳入自动脚本，保留人工审批。

原因：

- 同一主体可能因其他业务合法持有订阅 Reader；
- 仅凭主体和角色无法证明 assignment 来源；
- 误删会使回滚路径失效；
- 管理组权限传播和定时扫描需要观察期。

清理条件：

- 至少一次只读 Job 成功；
- 至少一次正式 Job 成功；
- 至少一次定时 Job 成功；
- 已保存旧 assignment ID 和 scope；
- 已确认 assignment 来自旧 `scanSubscriptionIds` 部署。

删除时只使用经过审批的精确 assignment ID，不按主体批量删除。

## 13. 数据库设计结论

本次脚本化不修改数据库：

- 不新增 migration；
- 不修改 `007-vm-isolation-baseline.sql`；
- 不新增 `subscription_id` 列；
- 不改变 generation 原子发布语义。

完整 `resource_id` 已包含订阅 ID，现有 MCP 查询不依赖独立订阅列。

脚本只负责触发和验证 Runbook；数据库验收仍使用只读 SQL 查询最新完整 generation。数据库结构变更必须作为未来独立设计，不混入本次脚本化。

## 14. 故障与停止策略

| 阶段 | 失败示例 | 默认处理 |
| --- | --- | --- |
| 控制面 | Bicep 编译失败、what-if 异常 | 不 Apply，停止 |
| 管理组 RBAC | Tenant Root、主体错误、权限不足 | 不 Apply，停止 |
| Runbook 发布 | 上传内容不一致、状态非 Published | 不运行 Job，停止 |
| 只读 Job | ARG、DNS、超时或摘要异常 | 不 Publish，保留旧 generation |
| 正式 Job | PostgreSQL 或采集失败 | 事务回滚，不启用调度 |
| 调度 | 参数仍含 SubscriptionIds | 停用受影响的调度，检查并解除旧关联后再恢复 |

脚本不得自动重试写操作。只允许底层 ARM/Runbook 已有的幂等重试和读请求轮询。

## 15. 离线测试设计

新增脚本必须有不访问 Azure 的测试，至少覆盖：

- 所有脚本可被 PowerShell Parser 解析；
- 控制面脚本中 what-if 位于 Apply gate 之前；
- Reader 脚本中 what-if 位于 Apply gate 之前；
- Reader 角色 ID 固定；
- Tenant Root 拒绝存在；
- 验收脚本默认 `DnsParallelism=12`；
- 验收脚本默认 `MaxHostNames=50000`；
- 验收脚本默认 `SkipDatabasePublish=true`；
- `Publish` 模式强制要求 PostgreSQL host；
- 所有新增脚本不包含 `SubscriptionIds` 或 `scanSubscriptionIds`；
- SOP PowerShell 示例可通过语法解析；
- `git diff --check` 通过；
- 相对上一生产基线没有 SQL 变更。

Azure 集成测试分阶段执行，不允许离线测试自动连接生产环境。

## 16. 实现顺序建议

设计批准后按以下顺序实现：

1. 先实现离线契约测试；
2. 实现控制面脚本，只验证 what-if 路径；
3. 实现 Reader 脚本，只验证 what-if 路径；
4. 复核现有 Runbook 发布脚本，无必要不修改；
5. 实现验收脚本，先验证 `-WhatIf` 和只读 Job；
6. 更新中文 SOP 的脚本化快速路径；
7. 在测试管理组完成集成验证；
8. 通过变更审批后再进入生产。

## 17. 设计验收标准

设计评审应逐项确认：

- [ ] 认可 4 个阶段、3 新 1 旧的拆分；
- [ ] 认可控制面和管理组 RBAC 分离；
- [ ] 认可验收前不部署调度，升级时单独停用或解除已有调度；
- [ ] 认可 `Apply` 和 `Publish` 均需显式指定；
- [ ] 认可 Reader 角色固定、不可由调用方替换；
- [ ] 认可默认只读验收；
- [ ] 认可不自动删除旧订阅 Reader；
- [ ] 认可不修改 SQL；
- [ ] 认可通过 ARM 直接启动 Job，不依赖 Azure CLI Automation 扩展；
- [ ] 认可先测试管理组、后生产管理组的推进方式。

只有设计验收通过后，才进入脚本实现和执行阶段。
