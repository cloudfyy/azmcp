# Isolation RBAC

Keep Azure authorization separate from the MCP control-plane deployment. The role definition
grants no access by itself; a separate role assignment grants access to the isolation identity.

| Resource type | Production | Test |
| --- | --- | --- |
| App Service / Function App | `Azmcp App Service Isolation Operator` | `Azmcp App Service Isolation Operator (Test)` |
| Virtual Machine | `Azmcp VM Isolation Operator` | `Azmcp VM Isolation Operator (Test)` |
| Application Gateway v2 dedicated subnet | `Azmcp Application Gateway Isolation Operator` | `Azmcp Application Gateway Isolation Operator (Test)` |

Role names must be unique within an Entra tenant. The test suffix permits both roles to coexist;
choose another unique name when deploying additional copies. The names describe the resource type
so future isolation roles can follow the same naming pattern. If the test subscription is also
under the production management group, it can inherit the production assignment in addition to
any test assignment; the subscription-level role does not narrow inherited access.

The App Service role contains only `Microsoft.Web/sites/read` and `Microsoft.Web/sites/write`.
The VM role contains only the VM, NIC, and NSG actions needed for VM isolation. They are separate
role definitions and separate assignments; do not merge resource permissions into one role. The
VM role has no NSG delete permission. Azure RBAC does not limit the write permission to
`publicNetworkAccess` or the NSG association property, and the
application's protected-resource configuration is not an RBAC denial. Use a dedicated isolation
worker identity, protect the control App Service in `Isolation__ProtectedResourceIds`, and apply
the additional controls below. The management-group assignment template rejects Tenant Root.

The VM role grants `Microsoft.Compute/virtualMachines/read`,
`Microsoft.Network/networkInterfaces/read` and
`Microsoft.Network/networkInterfaces/write`, plus
`Microsoft.Network/networkSecurityGroups/read`, `Microsoft.Network/networkSecurityGroups/write`,
`Microsoft.Network/networkSecurityGroups/join/action`, and
`Microsoft.Network/virtualNetworks/subnets/join/action`. The subnet join action is required because
Azure accepts NIC NSG association changes through a full conditional NIC PUT and revalidates the
existing subnet reference. The role intentionally omits NSG delete;
manual rollback requires a separate approved operator with that permission. Assign the App Service
role for Web App/Function App operations and the VM role for VM operations.

The Application Gateway role contains gateway/public-IP/VNet/subnet/NSG reads, subnet write and
join, NSG write and join, resource-group read, and lock read. It intentionally omits Application
Gateway write, WAF Policy write, VNet write, and NSG delete. Azure RBAC cannot limit subnet write
to the NSG association property; the executor therefore reconstructs only an allow-listed subnet
shape, hashes all non-NSG writable fields, and sends a fresh exact ETag. Assign this role only to
workers approved for the dedicated-subnet gateway capability.

`assignableScopes` is intentionally derived from the deployment scope
(`managementGroup().id` or `subscription().id`) rather than exposed as a free-form parameter. This
keeps the definition, deployment command, and assignment hierarchy aligned and prevents accidental
scope drift.

Use the Microsoft Entra **object ID** of the dedicated worker managed identity or service principal,
not its client ID or the MCP caller's identity. Run definition and assignment deployments as
separate governance operations. The deployment identity needs
`Microsoft.Authorization/roleDefinitions/write` for the definition and
`Microsoft.Authorization/roleAssignments/write` for the assignment at the applicable scope.

## Production: management group

Initialize the variables and verify the management group before proceeding:

```powershell
az cloud set --name AzureChinaCloud
$ManagementGroupId = '<approved-management-group-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$DefinitionName = 'azmcp-isolation-role-definitions'

az account management-group show --name $ManagementGroupId --output json
```

Review and deploy the definition:

```powershell
az deployment mg what-if `
  --management-group-id $ManagementGroupId --location $DeploymentLocation `
  --name $DefinitionName `
  --template-file .\infra\authorization\roles\mg.bicep `
  --parameters .\infra\authorization\roles\mg.bicepparam

az deployment mg create `
  --management-group-id $ManagementGroupId --location $DeploymentLocation `
  --name $DefinitionName `
  --template-file .\infra\authorization\roles\mg.bicep `
  --parameters .\infra\authorization\roles\mg.bicepparam

$RoleOutputs = az deployment mg show `
  --management-group-id $ManagementGroupId --name $DefinitionName `
  --query 'properties.outputs' --output json | ConvertFrom-Json
$AppServiceRoleDefinitionId = $RoleOutputs.appServiceRoleDefinitionId.value
$VmRoleDefinitionId = $RoleOutputs.vmRoleDefinitionId.value
$ApplicationGatewayRoleDefinitionId = $RoleOutputs.applicationGatewayRoleDefinitionId.value
```

The App Service role retains its existing deterministic role ID and is narrowed to App Service
permissions only. The VM role has a separate deterministic ID. Deploying the VM role does not
assign it; the separate assignment step is required. If definitions were previously deployed at a
different scope, inventory existing definitions and assignments before migration; deployments do
not remove old assignments.

Review each role assignment separately:

```powershell
$RoleAssignments = @(
  @{ Name = 'app-service'; RoleDefinitionId = $AppServiceRoleDefinitionId }
  @{ Name = 'vm'; RoleDefinitionId = $VmRoleDefinitionId }
  @{ Name = 'application-gateway'; RoleDefinitionId = $ApplicationGatewayRoleDefinitionId }
)
# Remove the VM entry for App Service-only workers, or the App Service entry for VM-only workers.

foreach ($Role in $RoleAssignments) {
  $AssignmentParameters = @(
    "managementGroupId=$ManagementGroupId"
    "roleDefinitionId=$($Role.RoleDefinitionId)"
    "principalId=$IsolationWorkerPrincipalId"
  )
  az deployment mg what-if `
    --management-group-id $ManagementGroupId --location $DeploymentLocation `
    --name "azmcp-isolation-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\mg.bicep `
    --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
}

# After approving each what-if, create only the assignments required by this identity.
foreach ($Role in $RoleAssignments) {
  $AssignmentParameters = @(
    "managementGroupId=$ManagementGroupId"
    "roleDefinitionId=$($Role.RoleDefinitionId)"
    "principalId=$IsolationWorkerPrincipalId"
  )
  az deployment mg create `
    --management-group-id $ManagementGroupId --location $DeploymentLocation `
    --name "azmcp-isolation-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\mg.bicep `
    --parameters .\infra\authorization\assignments\mg.bicepparam $AssignmentParameters
}
```

The assignment template rejects a management-group mismatch and Tenant Root. Before creation,
verify the what-if shows an assignment only at the approved management group.

## Test: subscription

Initialize the variables and verify the subscription before proceeding:

```powershell
az cloud set --name AzureChinaCloud
$TestSubscriptionId = '<test-subscription-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$DefinitionName = 'azmcp-isolation-test-role-definitions'

az account show --subscription $TestSubscriptionId --output json
```

Review and deploy the subscription-scoped definition:

```powershell
az deployment sub what-if `
  --subscription $TestSubscriptionId --location $DeploymentLocation `
  --name $DefinitionName `
  --template-file .\infra\authorization\roles\subscription.bicep `
  --parameters .\infra\authorization\roles\subscription.bicepparam

az deployment sub create `
  --subscription $TestSubscriptionId --location $DeploymentLocation `
  --name $DefinitionName `
  --template-file .\infra\authorization\roles\subscription.bicep `
  --parameters .\infra\authorization\roles\subscription.bicepparam

$RoleOutputs = az deployment sub show `
  --subscription $TestSubscriptionId --name $DefinitionName `
  --query 'properties.outputs' --output json | ConvertFrom-Json
$AppServiceRoleDefinitionId = $RoleOutputs.appServiceRoleDefinitionId.value
$VmRoleDefinitionId = $RoleOutputs.vmRoleDefinitionId.value
$ApplicationGatewayRoleDefinitionId = $RoleOutputs.applicationGatewayRoleDefinitionId.value
```

Review each role assignment separately:

```powershell
$env:AZMCP_TEST_SUBSCRIPTION_ID = $TestSubscriptionId
$env:AZMCP_ISOLATION_PRINCIPAL_ID = $IsolationWorkerPrincipalId
$RoleAssignments = @(
  @{ Name = 'app-service'; RoleDefinitionId = $AppServiceRoleDefinitionId }
  @{ Name = 'vm'; RoleDefinitionId = $VmRoleDefinitionId }
  @{ Name = 'application-gateway'; RoleDefinitionId = $ApplicationGatewayRoleDefinitionId }
)
# Remove the VM entry for App Service-only workers, or the App Service entry for VM-only workers.

foreach ($Role in $RoleAssignments) {
  $env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $Role.RoleDefinitionId
  az deployment sub what-if `
    --subscription $TestSubscriptionId --location $DeploymentLocation `
    --name "azmcp-isolation-test-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\subscription.bicep `
    --parameters .\infra\authorization\assignments\subscription.bicepparam
}

# After approving each what-if, create only the assignments required by this identity.
foreach ($Role in $RoleAssignments) {
  $env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $Role.RoleDefinitionId
  az deployment sub create `
    --subscription $TestSubscriptionId --location $DeploymentLocation `
    --name "azmcp-isolation-test-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\subscription.bicep `
    --parameters .\infra\authorization\assignments\subscription.bicepparam
}
```

The assignment template rejects a subscription mismatch. Before creation, verify the what-if shows
an assignment only at the approved test subscription.

## Verify and govern

For either environment, set `$Scope` to the actual assignment scope and inspect the definition and
assignment:

```powershell
# Production: $Scope = "/providers/Microsoft.Management/managementGroups/$ManagementGroupId"
# Test:       $Scope = "/subscriptions/$TestSubscriptionId"
foreach ($RoleDefinitionId in @($AppServiceRoleDefinitionId, $VmRoleDefinitionId, $ApplicationGatewayRoleDefinitionId)) {
  $RoleDefinitionGuid = ($RoleDefinitionId -split '/')[-1]
  az role definition list --scope $Scope --name $RoleDefinitionGuid `
    --query "[].{roleName:roleName,id:id,assignableScopes:assignableScopes,permissions:permissions}" `
    --output json
  az role assignment list --scope $Scope --assignee-object-id $IsolationWorkerPrincipalId `
    --fill-principal-name false `
    --query "[?ends_with(roleDefinitionId, '$RoleDefinitionGuid')].{role:roleDefinitionName,scope:scope,principalId:principalId}" `
    --output json
}
```

Inspect existing inherited and direct assignments separately, especially when migrating from an
older definition or assignment scope. These templates do not delete old definitions or assignments.
After token refresh, run the preview-only MCP smoke test; do not confirm isolation without the
separate target, ticket, plan digest, and change-window approvals.

- Use separate privileged pipelines for role definitions and assignments.
- Require approval and review Activity Logs for assignment changes and
  `Microsoft.Web/sites/write` or `Microsoft.Network/networkInterfaces/write` by the worker identity.
- Restrict the application to approved subscriptions and protected resource IDs.
- Preserve preview, ETag baseline, explicit confirmation, audit, and ARM readback.
- Review assignments periodically and test revocation.

Creating or moving management groups and subscriptions is outside these templates.
