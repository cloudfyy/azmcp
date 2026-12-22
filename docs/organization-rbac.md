# Organization isolation RBAC

Keep Azure authorization separate from the MCP control-plane deployment. The templates below
create the same two resources through independent operations:

1. an organization-wide custom role definition; then
2. a role assignment at an approved workload management group.

The role definition grants no access. Access begins only after the separate assignment deployment.
The assignment template refuses deployment at Tenant Root and refuses a scope that differs from
the value passed to the deployment command.

## Initialize deployment variables

Initialize these values in PowerShell before deployment. Do not place the values in source control:

```powershell
$Cloud = 'AzureChinaCloud'
$RoleDefinitionManagementGroupId = '<organization-or-tenant-root-management-group-id>'
$WorkloadsManagementGroupId = '<approved-workloads-management-group-id>'
$IsolationWorkerPrincipalId = '<dedicated-isolation-identity-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$RoleDefinitionDeploymentName = 'azmcp-isolation-role-definition'
$RoleAssignmentDeploymentName = 'azmcp-isolation-role-assignment'

$RoleDefinitionTemplate = '.\infra\authorization\role-definition\main.bicep'
$RoleDefinitionParameters = '.\infra\authorization\role-definition\main.bicepparam'
$RoleAssignmentTemplate = '.\infra\authorization\role-assignment\main.bicep'
$RoleAssignmentParameters = '.\infra\authorization\role-assignment\main.bicepparam'
```

Use a **Microsoft Entra object ID** for the isolation identity, not an application/client ID. The
preferred principal is a dedicated User-Assigned Managed Identity owned by an isolated worker
service. Do not use the MCP caller's identity or the MCP API service principal for a management-group
assignment.

Before continuing, verify:

```powershell
az cloud set --name $Cloud

az account management-group show `
  --name $RoleDefinitionManagementGroupId `
  --query '{id:id,name:name,displayName:displayName}' `
  --output json

az account management-group show `
  --name $WorkloadsManagementGroupId `
  --query '{id:id,name:name,displayName:displayName}' `
  --output json
```

The workload management group must be beneath the role definition management group. Put the control
App Service, Automation Account, and PostgreSQL server under a separate platform hierarchy so they
do not inherit the workload role.

## 1. Define the custom role

The role contains only:

```text
Microsoft.Web/sites/read
Microsoft.Web/sites/write
```

Review first:

```powershell
az deployment mg what-if `
  --management-group-id $RoleDefinitionManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleDefinitionDeploymentName `
  --template-file $RoleDefinitionTemplate `
  --parameters $RoleDefinitionParameters
```

Deploy the definition:

```powershell
az deployment mg create `
  --management-group-id $RoleDefinitionManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleDefinitionDeploymentName `
  --template-file $RoleDefinitionTemplate `
  --parameters $RoleDefinitionParameters

$RoleDefinitionId = az deployment mg show `
  --management-group-id $RoleDefinitionManagementGroupId `
  --name $RoleDefinitionDeploymentName `
  --query 'properties.outputs.roleDefinitionId.value' `
  --output tsv

$RoleDefinitionId
```

This operation requires `Microsoft.Authorization/roleDefinitions/write` at the definition scope.
The definition's `assignableScopes` is the selected organization management group and its
descendants. It still grants no principal any permission.

## 2. Assign the role to an approved workload management group

Run this separately through a governance pipeline that has `Microsoft.Authorization/roleAssignments/write`
at the workload management group. Keep this privilege out of the normal application-deployment
pipeline.

```powershell
$env:AZMCP_WORKLOADS_MANAGEMENT_GROUP_ID = $WorkloadsManagementGroupId
$env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $RoleDefinitionId
$env:AZMCP_ISOLATION_PRINCIPAL_ID = $IsolationWorkerPrincipalId
```

Review first:

```powershell
az deployment mg what-if `
  --management-group-id $WorkloadsManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleAssignmentDeploymentName `
  --template-file $RoleAssignmentTemplate `
  --parameters $RoleAssignmentParameters
```

Deploy only after the what-if shows one `Microsoft.Authorization/roleAssignments` create at the
intended workload management group:

```powershell
az deployment mg create `
  --management-group-id $WorkloadsManagementGroupId `
  --location $DeploymentLocation `
  --name $RoleAssignmentDeploymentName `
  --template-file $RoleAssignmentTemplate `
  --parameters $RoleAssignmentParameters
```

The template stops if:

- the CLI deployment scope differs from
  `AZMCP_WORKLOADS_MANAGEMENT_GROUP_ID`; or
- the target is Tenant Root.

## Verify

Verify the role definition:

```powershell
$RoleDefinitionScope = "/providers/Microsoft.Management/managementGroups/$RoleDefinitionManagementGroupId"

az role definition list `
  --scope $RoleDefinitionScope `
  --custom-role-only true `
  --query "[?roleName=='Azmcp App Service Isolator'].{roleName:roleName,definitionId:name,assignableScopes:assignableScopes,actions:permissions[0].actions}" `
  --output json
```

Verify the assignment:

```powershell
$WorkloadsManagementGroupScope = "/providers/Microsoft.Management/managementGroups/$WorkloadsManagementGroupId"

az role assignment list `
  --scope $WorkloadsManagementGroupScope `
  --assignee-object-id $IsolationWorkerPrincipalId `
  --fill-principal-name false `
  --query "[?roleDefinitionId=='$RoleDefinitionId'].{role:roleDefinitionName,scope:scope,principalId:principalId,principalType:principalType}" `
  --output json
```

After the identity refreshes its token, rerun the preview-only MCP smoke test. Do not use `confirm`
until the target, ticket, plan digest, and change window are separately approved.

## Governance requirements

Azure RBAC cannot authorize only `properties.publicNetworkAccess`. The write permission technically
permits other site property updates, so maintain these controls:

- keep Platform and Workloads in separate management-group branches;
- use a dedicated Worker UAMI, not the MCP frontend identity;
- keep role definition and role assignment in separate privileged pipelines;
- require approval and an Activity Log review for role-assignment changes;
- alert on `Microsoft.Web/sites/write` by the isolation principal;
- restrict the application to approved subscriptions and protected resource IDs;
- preserve preview, ETag baseline, explicit confirmation, PostgreSQL audit, and ARM readback;
- review inherited assignments periodically and test revocation.

Creating or moving management groups and subscriptions is intentionally outside these templates.
That topology change must be designed and deployed separately because moving a subscription can
change inherited policy and RBAC immediately.
