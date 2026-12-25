# 管理组级公网库存扫描变更 SOP

本文说明如何在上一生产基线提交 `68408f0`（`12/24日生产部署`）之上，将 Azure 公网库存 Runbook 从订阅级扫描迁移到管理组级扫描。

本次变更只调整扫描作用域、调度参数和管理组 Reader 授权：

- Azure Resource Graph 请求由 `subscriptions` 改为 `managementGroups`；
- 单次扫描唯一主机名上限由 `10000` 调整为 `50000`；
- DNS 并发仍为 `12`，不是 50000；
- 管理组下后代订阅通过继承的内置 Reader 被扫描；
- 不修改 PostgreSQL 表结构，不执行新的数据库迁移，也不修改 `007-vm-isolation-baseline.sql`。

## 1. 变更文件和边界

本 SOP 涉及以下增量：

- `infra/runbooks/Scan-AzurePublicInventory.ps1`
- `infra/control-plane/main.bicep`
- `infra/control-plane/main.bicepparam`
- `infra/control-plane/modules/automation-scanner.bicep`
- `infra/authorization/assignments/mg.bicep`
- `scripts/Deploy-InventoryRunbook.ps1`，仅执行，不修改
- 相关测试和文档

以下内容不在本次变更范围内：

- PostgreSQL schema 和迁移；
- MCP 服务 C# 代码；
- 隔离角色定义；
- 管理组创建、订阅移动或 Tenant Root 授权。

## 2. 执行原则

1. 只能选择经过批准的非根管理组，禁止 Tenant Root。
2. 升级前在 Automation Account 中停用或解除绑定现有扫描调度，确认旧参数不会再触发 Runbook；完成手工验证后再恢复调度。
3. 控制面部署与管理组 Reader 分配分开评审和部署。
4. 先执行 `what-if`，确认作用域和主体后再执行 `create`。
5. 先执行 `SkipDatabasePublish` 只读扫描，再执行正式写库扫描。
6. 旧订阅级 Reader 仅在管理组扫描验收通过后清理。
7. 任一采集步骤失败时，不发布新的库存代次，数据库继续保留上一完整代次。

## 自动化执行路径（推荐）

本次变更按权限边界拆为 3 个新增脚本，并复用 1 个现有脚本：

| 顺序 | 脚本 | 权限边界 | 默认行为 |
| --- | --- | --- | --- |
| 1 | `scripts/Deploy-InventoryManagementGroupControlPlane.ps1` | 控制面订阅部署 | 运行本地测试和 ARM what-if，不写 Azure；显式 `-Apply` 才部署 |
| 2 | `scripts/Deploy-InventoryManagementGroupReader.ps1` | 管理组 RBAC | 校验非 Tenant Root 并运行 what-if；显式 `-Apply` 才创建 Reader |
| 3 | `scripts/Deploy-InventoryRunbook.ps1` | Automation Runbook 内容 | 现有发布脚本；先用 `-WhatIf` 预览，再执行发布 |
| 4 | `scripts/Invoke-InventoryManagementGroupRunbook.ps1` | Automation Job | 通过 ARM 直接启动并等待 Job；默认只读，显式 `-Publish` 才写数据库 |

脚本之间不使用本地状态文件，也不保存令牌。后续脚本只接收前一步返回的资源 ID、主体 ID和明确参数。任一步失败都停止，不自动进入下一步。

### A. 控制面 what-if 和部署

```powershell
$ControlPlan = & .\scripts\Deploy-InventoryManagementGroupControlPlane.ps1 `
  -SubscriptionId $ControlSubscriptionId `
  -ManagementGroupIds $ManagementGroupId `
  -Location $DeploymentLocation

$Control = & .\scripts\Deploy-InventoryManagementGroupControlPlane.ps1 `
  -SubscriptionId $ControlSubscriptionId `
  -ManagementGroupIds $ManagementGroupId `
  -Location $DeploymentLocation `
  -Apply `
  -Confirm:$false
```

此阶段会强制覆盖部署参数中的扫描管理组和调度开关；未指定 `-EnableSchedule` 时模板不部署调度，也不会停用或移除已有调度。升级前先按 §5.3 处理旧调度。

### B. 管理组 Reader what-if 和部署

```powershell
$ReaderPlan = & .\scripts\Deploy-InventoryManagementGroupReader.ps1 `
  -ManagementGroupId $ManagementGroupId `
  -PrincipalId $Control.ScannerIdentityPrincipalId `
  -Location $DeploymentLocation

$Reader = & .\scripts\Deploy-InventoryManagementGroupReader.ps1 `
  -ManagementGroupId $ManagementGroupId `
  -PrincipalId $Control.ScannerIdentityPrincipalId `
  -Location $DeploymentLocation `
  -Apply `
  -Confirm:$false
```

### C. 发布 Runbook

```powershell
& .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $Control.AutomationAccountResourceId `
  -WhatIf

$RunbookPublish = & .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $Control.AutomationAccountResourceId `
  -Confirm:$false
```

### D. 只读验收和正式发布库存

如果 `scannerPostgresPrincipalName` 没有显式配置，扫描数据库主体名称等于 Automation Account 名称：

```powershell
$ScannerIdentityName = ($Control.AutomationAccountResourceId.TrimEnd('/') -split '/')[-1]
```

先执行只读扫描：

```powershell
$Validation = & .\scripts\Invoke-InventoryManagementGroupRunbook.ps1 `
  -AutomationAccountResourceId $Control.AutomationAccountResourceId `
  -ManagementGroupIds $ManagementGroupId `
  -IdentityName $ScannerIdentityName `
  -Confirm:$false
```

只读扫描完成且结果合理后，显式增加 `-Publish` 才写数据库：

```powershell
$PublishedInventory = & .\scripts\Invoke-InventoryManagementGroupRunbook.ps1 `
  -AutomationAccountResourceId $Control.AutomationAccountResourceId `
  -ManagementGroupIds $ManagementGroupId `
  -IdentityName $ScannerIdentityName `
  -PostgresHost $Control.PostgresHost `
  -PostgresDatabase $Control.PostgresDatabaseName `
  -Publish `
  -Confirm:$false
```

先回读并验证发布的是含订阅覆盖核验的新版 Runbook。使用 `-Publish` 时，启动器会在创建 Job 前读取并比对已发布正文与同一工作树的本地 Runbook；执行者必须有相应读取权限，操作窗口禁止并发重新发布正文。检查 `$Validation` 和 `$PublishedInventory` 的 `Status`、`ManagementGroupIds`、`ExpectedSubscriptions`、`VisibleSubscriptions`、`HostNames`、`Mappings`、`UniqueIps` 和 `GenerationId`。两个订阅计数必须相等且非零，并和独立审批的后代清单一致。默认 `MaxHostNames=50000`、`DnsParallelism=12`。

详细手工步骤仍保留在后续章节，用于变更审批、逐项审计和脚本失败时的故障定位。

## 3. 前置条件

执行人需要具备：

- 控制面订阅和资源组的部署权限；
- 目标管理组的 `Microsoft.Authorization/roleAssignments/write` 权限；
- Azure China 登录权限；
- Azure CLI、Bicep 和 PowerShell 7；
- 读取 Azure Automation Job 输出和 PostgreSQL 库存表的权限。

确认目标管理组：

- 管理组已经存在；
- 管理组不是 Tenant Root；
- 需要扫描的订阅均位于该管理组后代范围内；
- Automation Account 使用系统分配托管身份。

全新数据库仍应先执行 `initialize-project.sql`，并按 VM 隔离要求执行 `007-vm-isolation-baseline.sql`。已部署数据库执行本次变更时不运行任何 SQL 迁移。

## 4. 初始化变量

在仓库根目录打开 PowerShell 7，按实际环境填写：

```powershell
$BaselineCommit = '68408f0'
$ControlSubscriptionId = '<control-plane-subscription-id>'
$ControlPlaneDeploymentName = 'azmcp-control-plane'
$DeploymentLocation = 'chinanorth3'
$ManagementGroupId = '<approved-non-root-management-group-id>'
$ManagementGroupScope = "/providers/Microsoft.Management/managementGroups/$ManagementGroupId"
$ReaderRoleDefinitionId = '/providers/Microsoft.Authorization/roleDefinitions/acdd72a7-3385-48ef-bd42-f606fba81ae7'
$ReaderAssignmentDeploymentName = 'azmcp-inventory-reader'
```

选择 Azure China 并登录：

```powershell
az cloud set --name AzureChinaCloud
az login
az account set --subscription $ControlSubscriptionId
```

检查当前租户和目标管理组：

```powershell
$TenantId = az account show --query tenantId --output tsv
$ManagementGroup = az account management-group show `
  --name $ManagementGroupId `
  --output json | ConvertFrom-Json

if (-not $ManagementGroup) {
    throw '目标管理组不存在或当前身份不可读取。'
}
if ($ManagementGroup.name -eq $TenantId) {
    throw '禁止在 Tenant Root 管理组执行库存扫描授权。'
}
```

## 5. 变更前检查

### 5.1 确认没有 SQL 变更

```powershell
git diff --exit-code $BaselineCommit -- .\infra\postgres
```

预期：命令无差异且退出码为 `0`。

### 5.2 编译和测试

如果 Azure CLI 未加入 `PATH`，仅在当前 PowerShell 进程临时追加实际安装目录：

```powershell
$env:PATH = 'C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin;' + $env:PATH
```

执行：

```powershell
pwsh -NoProfile -File .\tests\inventory-runbook.Tests.ps1

az bicep build `
  --file .\infra\authorization\assignments\mg.bicep `
  --stdout `
  --only-show-errors | Out-Null

git diff --check
```

预期：

- 输出 `Inventory Runbook tests passed.`；
- 两个 Bicep 模板均编译成功；
- `git diff --check` 无输出且退出码为 `0`。

### 5.3 保存变更前状态

记录以下内容用于回滚：

- 当前控制面部署名称和参数；
- Automation Account 资源 ID；
- 当前 Runbook 发布版本或对应 Git 提交；
- 当前扫描调度是否启用、开始时间和频率；
- 原 `scanSubscriptionIds` 列表；
- Automation 托管身份现有的订阅级 Reader assignment ID。

升级已有环境时，在 Automation Account 的 **Schedules** 和 Runbook 关联关系中找到扫描调度；按变更审批停用旧调度或解除旧关联。继续前，回读确认没有仍启用的旧关联，也没有仍运行的旧扫描 Job。`enableScannerSchedule=false` 在增量部署中仅表示不部署调度，不能替代这项检查。

不要在此阶段删除旧订阅级 Reader。

## 6. 步骤一：重新部署控制面

### 6.1 修改参数

在 `infra/control-plane/main.bicepparam` 中保留上一个生产部署的全部环境参数，只调整：

```bicep
param scanManagementGroupIds = ['<approved-non-root-management-group-id>']
param enableScannerSchedule = false
```

旧参数 `scanSubscriptionIds` 不再存在。

### 6.2 预览控制面变更

```powershell
az deployment sub what-if `
  --subscription $ControlSubscriptionId `
  --location $DeploymentLocation `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

必须确认：

- Automation Runbook shell和运行时不会被意外删除；
- 调度保持关闭；
- 不再创建逐订阅 Reader assignment；
- PostgreSQL、Web App 和无关资源没有意外变更；
- what-if 不包含任何 SQL 操作。

### 6.3 部署控制面

```powershell
az deployment sub create `
  --subscription $ControlSubscriptionId `
  --location $DeploymentLocation `
  --name $ControlPlaneDeploymentName `
  --template-file .\infra\control-plane\main.bicep `
  --parameters .\infra\control-plane\main.bicepparam
```

读取输出：

```powershell
$ControlOutputs = az deployment sub show `
  --subscription $ControlSubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query properties.outputs `
  --output json | ConvertFrom-Json

$AutomationAccountResourceId = $ControlOutputs.automationAccountResourceId.value
$ScannerIdentityPrincipalId = $ControlOutputs.scannerIdentityPrincipalId.value
$ScannerRunbookName = $ControlOutputs.scannerRunbookName.value
$PostgresHost = $ControlOutputs.postgresHost.value
$PostgresDatabaseName = $ControlOutputs.postgresDatabaseName.value

if (-not $AutomationAccountResourceId -or
    -not $ScannerIdentityPrincipalId -or
    -not $ScannerRunbookName) {
    throw '控制面部署缺少 Automation 扫描器必需输出。'
}

$AutomationAccountName = ($AutomationAccountResourceId.TrimEnd('/') -split '/')[-1]
$AutomationResourceGroupName = ($AutomationAccountResourceId.TrimEnd('/') -split '/')[4]
$AutomationSubscriptionId = ($AutomationAccountResourceId.TrimEnd('/') -split '/')[2]
```

如果 `scannerPostgresPrincipalName` 保持为空，则数据库扫描主体名称为 Automation Account 名称：

```powershell
$ScannerIdentityName = $AutomationAccountName
```

如生产参数显式设置了 `scannerPostgresPrincipalName`，应使用该值覆盖 `$ScannerIdentityName`。

### 6.4 检查步骤一

```powershell
az deployment sub show `
  --subscription $ControlSubscriptionId `
  --name $ControlPlaneDeploymentName `
  --query "properties.{state:provisioningState,scannerPrincipal:outputs.scannerIdentityPrincipalId.value,runbook:outputs.scannerRunbookName.value,schedule:outputs.scannerScheduleName.value}" `
  --output table
```

预期：

- `state` 为 `Succeeded`；
- `scannerPrincipal` 与 Automation Account 系统分配身份一致；
- `schedule` 为空表示本次部署没有输出调度名称；仍需在 Automation Account 中确认旧扫描调度保持停用或已解除绑定。

## 7. 步骤二：在管理组分配 Reader

控制面订阅部署不再自动创建扫描 Reader。必须单独评审并部署管理组级角色分配。

### 7.1 管理组 what-if

```powershell
$ReaderAssignmentParameters = @(
  "managementGroupId=$ManagementGroupId"
  "roleDefinitionId=$ReaderRoleDefinitionId"
  "principalId=$ScannerIdentityPrincipalId"
)

az deployment mg what-if `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $ReaderAssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\mg.bicep `
  --parameters .\infra\authorization\assignments\mg.bicepparam $ReaderAssignmentParameters
```

必须确认：

- 部署作用域精确等于 `$ManagementGroupScope`；
- 主体精确等于 `$ScannerIdentityPrincipalId`；
- 角色精确等于内置 Reader；
- 没有自定义写权限；
- 目标不是 Tenant Root。

### 7.2 创建角色分配

```powershell
az deployment mg create `
  --management-group-id $ManagementGroupId `
  --location $DeploymentLocation `
  --name $ReaderAssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\mg.bicep `
  --parameters .\infra\authorization\assignments\mg.bicepparam $ReaderAssignmentParameters
```

### 7.3 检查步骤二

```powershell
$ReaderAssignments = @(
  az role assignment list `
    --scope $ManagementGroupScope `
    --assignee-object-id $ScannerIdentityPrincipalId `
    --all `
    --output json | ConvertFrom-Json
)

$ExactReaderAssignments = @(
  $ReaderAssignments | Where-Object {
    $_.scope -ieq $ManagementGroupScope -and
    $_.roleDefinitionId -ieq $ReaderRoleDefinitionId
  }
)

if ($ExactReaderAssignments.Count -ne 1) {
    throw "预期存在 1 个精确管理组 Reader assignment，实际为 $($ExactReaderAssignments.Count)。"
}

$ExactReaderAssignments |
  Select-Object id, scope, principalId, roleDefinitionId |
  Format-List
```

若部署刚完成后 Runbook 暂时返回 `AuthorizationFailed`，等待 Azure RBAC 传播后重试；不要重复创建不同名称的角色分配。

## 8. 步骤三：重新发布 Runbook

执行现有发布脚本：

```powershell
pwsh -NoProfile -File .\scripts\Deploy-InventoryRunbook.ps1 `
  -AutomationAccountResourceId $AutomationAccountResourceId
```

该脚本会：

- 校验本地 Runbook PowerShell 语法；
- 上传 draft；
- 回读并逐字校验上传内容；
- 发布 Runbook；
- 验证最终状态为 `Published`。

预期输出至少包含：

- `Runbook` 为 `$ScannerRunbookName`；
- `State` 为 `Published`；
- `RuntimeEnvironment` 为配置的 PowerShell 7.6 环境；
- `SourceBytes` 大于零。

## 9. 手工验收扫描

推荐使用 `scripts/Invoke-InventoryManagementGroupRunbook.ps1`。该脚本通过 ARM 直接启动、轮询并读取 Job 输出，不依赖 Azure CLI 的 `automation` 扩展，默认设置 `SkipDatabasePublish=true`。

Azure Portal 作为脚本失败时的手工回退路径。打开：

打开：

1. Azure Automation Account；
2. **Runbooks**；
3. `$ScannerRunbookName`；
4. **Start**。

### 9.1 第一次：只读采集，不写数据库

参数：

| 参数 | 值 |
| --- | --- |
| `ManagementGroupIds` | `$ManagementGroupId` |
| `PostgresHost` | 可留空 |
| `PostgresDatabase` | `$PostgresDatabaseName` |
| `IdentityName` | `$ScannerIdentityName` |
| `MaxHostNames` | 留空，使用默认 `50000` |
| `DnsParallelism` | 留空，使用默认 `12` |
| `SkipDatabasePublish` | `true` |

检查 Job 输出：

- 每个 ARG 查询均输出返回行数；
- 最终摘要包含正确的 `managementGroups`；
- `subscriptionCoverage.expected` 和 `subscriptionCoverage.visible` 均等于批准的去重后代订阅数。验证至少包含直接成员、嵌套成员和一个没有匹配公网资源的订阅。不把映射数当作订阅覆盖数；覆盖不一致或范围超 10,000 应在发布前停止；
- `hostNames` 不超过 `50000`；
- `mappings` 和 `uniqueIps` 与预期资产规模相符；
- 不出现 `AuthorizationFailed`；
- 不出现 `Resource Graph reported a truncated result`；
- 不出现 `DNS resolution failed`；
- 不出现 Tenant Root 拒绝错误。

注意：`50000` 是唯一主机名总量上限，不是并发数；实际 DNS 并发仍为 `12`。

### 9.2 第二次：正式发布数据库代次

确认只读扫描通过后，再次启动，参数保持一致，但设置：

| 参数 | 值 |
| --- | --- |
| `PostgresHost` | `$PostgresHost` |
| `SkipDatabasePublish` | `false` |

预期输出包含：

`Published complete inventory generation ...`

## 10. 数据库检查

本节只执行只读查询，不执行 schema 或迁移 SQL。

检查最新完整代次：

```sql
SELECT
    generation_id,
    started_at,
    completed_at,
    status
FROM inventory.generations
ORDER BY completed_at DESC NULLS LAST
LIMIT 5;
```

检查最新代次规模：

```sql
WITH latest AS (
    SELECT generation_id
    FROM inventory.generations
    WHERE status = 'complete'
    ORDER BY completed_at DESC
    LIMIT 1
)
SELECT
    count(*) AS mappings,
    count(DISTINCT ip_address) FILTER (WHERE ip_address IS NOT NULL) AS unique_ips,
    count(DISTINCT lower(hostname)) FILTER (WHERE hostname IS NOT NULL) AS unique_hostnames,
    count(DISTINCT resource_id) FILTER (WHERE resource_id IS NOT NULL) AS unique_resources
FROM inventory.mappings
WHERE generation_id = (SELECT generation_id FROM latest);
```

检查扫描摘要中记录的管理组：

```sql
WITH latest AS (
    SELECT generation_id
    FROM inventory.generations
    WHERE status = 'complete'
    ORDER BY completed_at DESC
    LIMIT 1
)
SELECT
    observed_at,
    level,
    message::jsonb -> 'managementGroups' AS management_groups,
    message::jsonb -> 'subscriptionCoverage' AS subscription_coverage,
    message::jsonb -> 'graphRows' AS graph_rows,
    message::jsonb ->> 'hostNames' AS host_names,
    message::jsonb ->> 'mappings' AS mappings
FROM inventory.scan_log
WHERE generation_id = (SELECT generation_id FROM latest)
  AND level = 'info'
  AND message LIKE '{%'
ORDER BY observed_at DESC;
```

必须确认：

- 最新 generation 为 `complete`；
- `management_groups` 包含 `$ManagementGroupId`；
- 映射数量不是异常的零值或显著骤降；
- 原 MCP 库存查询仍能通过 IP 或主机名解析到完整 `resource_id`。

数据库仍通过完整 `resource_id` 区分资源所属订阅，因此本次不新增 `subscription_id` 列。

## 11. 恢复定时调度

仅在管理组 Reader、Runbook 只读扫描、数据库正式发布和 MCP 查询全部验收通过后恢复调度。

修改 `infra/control-plane/main.bicepparam`：

```bicep
param scanManagementGroupIds = ['<approved-non-root-management-group-id>']
param enableScannerSchedule = true
param scannerScheduleStartTime = '<future-UTC-time>'
```

再次执行控制面 `what-if` 和 `create`。检查：

- Job Schedule 参数包含 `ManagementGroupIds`；
- 只保留预期的有效 Runbook 调度关联，没有仍传 `SubscriptionIds` 的旧关联或重复关联；如旧关联仍存在，先按审批解除它，再启用调度；
- 调度开始时间为未来 UTC 时间；
- 频率和间隔与变更前批准值一致。

通过 Portal 查看 Automation Account 的 **Schedules** 和 Runbook 关联关系，并观察第一次定时 Job 完成。

## 12. 清理旧订阅级 Reader

只有在至少一次手工正式扫描和一次定时扫描均成功后，才评估清理旧权限。

列出扫描身份的所有 Reader assignment：

```powershell
az role assignment list `
  --assignee-object-id $ScannerIdentityPrincipalId `
  --all `
  --query "[?roleDefinitionId=='$ReaderRoleDefinitionId'].{id:id,scope:scope}" `
  --output table
```

处理规则：

1. 保留新管理组作用域 Reader；
2. 仅删除能确认由旧 `scanSubscriptionIds` 部署创建的订阅级 Reader；
3. 不删除其他系统或人工授予的 Reader；
4. 删除前保存 assignment ID 和 scope；
5. 删除后再次运行一次定时扫描。

按已审核的 assignment ID 删除：

```powershell
az role assignment delete --ids '<confirmed-old-subscription-reader-assignment-id>'
```

不要使用按主体批量删除全部 Reader 的命令。

## 13. 故障判断和处理

| 现象 | 判断 | 处理 |
| --- | --- | --- |
| `ManagementGroupIds` 参数不存在 | Azure 中仍是旧 Runbook | 重新执行 `Deploy-InventoryRunbook.ps1` |
| Job Schedule 仍传 `SubscriptionIds` | 旧调度关联尚未解除 | 先停用受影响的扫描调度，核对并解除旧关联，再部署和回读新关联 |
| `AuthorizationFailed` | 管理组 Reader 缺失、主体错误或 RBAC 尚未传播 | 核对精确 principal/scope/role，等待传播后重试 |
| Tenant Root 被拒绝 | 使用了租户根管理组 | 改为批准的业务管理组，不放宽保护 |
| ARG 返回 truncated 且无 token | 查询分页无法继续 | 停止发布并保留旧代次，修复查询后重试 |
| `subscription coverage mismatch` 或超过 10,000 订阅 | ARM 后代与 ARG 可见订阅不一致，或超出单次范围上限 | 不发布。按 ID 核查继承 Reader、层级与索引延迟；超限使用经审批的分区，不准许部分结果冒充完整 |
| 主机名超过 50000 | 超出本次安全上限 | 不发布不完整代次；重新评估范围或设计分区扫描 |
| `DNS resolution failed` | DoH 和系统 DNS 均失败或存在瞬时解析错误 | 核对网络与 DNS，重试；旧完整代次仍保留 |
| PostgreSQL 发布失败 | 数据库令牌、网络或权限异常 | 修复后重跑；事务会回滚新代次 |
| 最新映射显著骤降 | 扫描范围或权限不完整 | 不清理旧订阅 Reader，不启用调度，回查管理组层级和 Job 输出 |

## 14. 回滚

### 14.1 立即止损

1. 在 Automation Account 中停用扫描调度或解除 Runbook 关联，并回读确认；后续控制面部署将 `enableScannerSchedule` 保持为 `false`；
2. 不删除上一完整 PostgreSQL generation；
3. 保留管理组 Reader，直到旧订阅扫描恢复并验证成功。

### 14.2 恢复上一版本 Runbook 和控制面

从基线提交 `68408f0` 创建干净工作树或检出对应发布分支，使用其中的：

- `infra/runbooks/Scan-AzurePublicInventory.ps1`；
- `infra/control-plane/main.bicep`；
- `infra/control-plane/main.bicepparam`；
- `infra/control-plane/modules/automation-scanner.bicep`。

恢复原 `scanSubscriptionIds` 参数和旧订阅 Reader 后：

1. 先部署旧控制面且保持调度关闭；
2. 使用旧源码重新执行 `Deploy-InventoryRunbook.ps1`；
3. 手工执行一次订阅级扫描；
4. 验证数据库最新完整代次和 MCP 查询；
5. 最后恢复旧调度。

### 14.3 移除管理组 Reader

只有在旧订阅级扫描完全恢复后，才能删除本次管理组 Reader assignment：

```powershell
az deployment mg show `
  --management-group-id $ManagementGroupId `
  --name $ReaderAssignmentDeploymentName `
  --query properties.outputs.roleAssignmentId.value `
  --output tsv
```

回读并确认 assignment ID 后，使用精确 ID 删除。不要因回滚代码而假设角色分配会自动删除。

数据库无需回滚：本次没有 schema 变更，失败扫描也不会替换上一完整代次。

## 15. 完成标准

全部满足后，本次变更才算完成：

- [ ] 控制面部署状态为 `Succeeded`；
- [ ] Automation 扫描身份在批准的非根管理组上有且仅有一个精确 Reader assignment；
- [ ] Azure 中发布的 Runbook 接受 `ManagementGroupIds`；
- [ ] Runbook 默认 `MaxHostNames=50000`、`DnsParallelism=12`；
- [ ] 只读扫描成功且摘要包含目标管理组；
- [ ] 正式扫描发布一个新的 `complete` generation；
- [ ] PostgreSQL 映射规模合理；
- [ ] MCP 仍能通过 IP/主机名解析资源；
- [ ] 调度参数只有 `ManagementGroupIds`，没有 `SubscriptionIds`；
- [ ] 至少一次定时扫描成功；
- [ ] 旧订阅级 Reader 经确认后按精确 ID 清理；
- [ ] 未执行或新增任何 SQL 迁移。
