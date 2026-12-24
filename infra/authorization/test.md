# Test authorization deployment

Use this runbook to deploy the test isolation role definition at the approved subscription and
assign it to the dedicated test isolation worker identity.

Run all commands from the repository root.

## Prerequisites

- The test control plane and test targets are in the selected subscription.
- The deployment identity can create role definitions and role assignments at that subscription.
- `$IsolationWorkerPrincipalId` is the Microsoft Entra **object ID** of the dedicated worker
  managed identity or service principal, not its client ID.

The role definitions are separate:

App Service role:
- `Microsoft.Web/sites/read`
- `Microsoft.Web/sites/write`

VM role:
- `Microsoft.Compute/virtualMachines/read`
- `Microsoft.Network/networkInterfaces/read`
- `Microsoft.Network/networkInterfaces/write`
- `Microsoft.Network/networkSecurityGroups/read`
- `Microsoft.Network/networkSecurityGroups/write`
- `Microsoft.Network/networkSecurityGroups/join/action`
- `Microsoft.Network/virtualNetworks/subnets/join/action`

Manual VM rollback also requires an operator with `Microsoft.Network/networkSecurityGroups/delete`;
that action is intentionally not granted to the isolation worker. Deploy and assign only the
resource-specific role needed for the approved target; do not combine these permissions in one role.

## Initialize variables

```powershell
az cloud set --name AzureChinaCloud

$TestSubscriptionId = '<test-subscription-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$RoleDeploymentName = 'azmcp-isolation-test-role-definitions'

az account show `
  --subscription $TestSubscriptionId `
  --output json
```

## Create or update the role definition

Review the subscription-scoped template:

```powershell
az bicep build `
  --file .\infra\authorization\roles\subscription.bicep `
  --stdout `
  --only-show-errors

az deployment sub what-if `
  --subscription $TestSubscriptionId `
  --location $DeploymentLocation `
  --name $RoleDeploymentName `
  --template-file .\infra\authorization\roles\subscription.bicep `
  --parameters .\infra\authorization\roles\subscription.bicepparam
```

Deploy only after confirming the what-if targets the approved test subscription:

```powershell
az deployment sub create `
  --subscription $TestSubscriptionId `
  --location $DeploymentLocation `
  --name $RoleDeploymentName `
  --template-file .\infra\authorization\roles\subscription.bicep `
  --parameters .\infra\authorization\roles\subscription.bicepparam

$RoleOutputs = az deployment sub show `
  --subscription $TestSubscriptionId `
  --name $RoleDeploymentName `
  --query 'properties.outputs' `
  --output json | ConvertFrom-Json

$AppServiceRoleDefinitionId = $RoleOutputs.appServiceRoleDefinitionId.value
$VmRoleDefinitionId = $RoleOutputs.vmRoleDefinitionId.value
```

## Assign roles separately

The assignment parameter file accepts one role ID per deployment. Run what-if separately for each
role, then create only the assignments approved for the identity:

```powershell
$env:AZMCP_TEST_SUBSCRIPTION_ID = $TestSubscriptionId
$env:AZMCP_ISOLATION_PRINCIPAL_ID = $IsolationWorkerPrincipalId
$RoleAssignments = @(
  @{ Name = 'app-service'; RoleDefinitionId = $AppServiceRoleDefinitionId }
  @{ Name = 'vm'; RoleDefinitionId = $VmRoleDefinitionId }
)
# Remove the VM entry for App Service-only workers, or the App Service entry for VM-only workers.

foreach ($Role in $RoleAssignments) {
  $env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $Role.RoleDefinitionId
  az deployment sub what-if `
    --subscription $TestSubscriptionId `
    --location $DeploymentLocation `
    --name "azmcp-isolation-test-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\subscription.bicep `
    --parameters .\infra\authorization\assignments\subscription.bicepparam
}

# After approving each what-if, create only the assignments required by this identity.
foreach ($Role in $RoleAssignments) {
  $env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $Role.RoleDefinitionId
  az deployment sub create `
    --subscription $TestSubscriptionId `
    --location $DeploymentLocation `
    --name "azmcp-isolation-test-$($Role.Name)-assignment" `
    --template-file .\infra\authorization\assignments\subscription.bicep `
    --parameters .\infra\authorization\assignments\subscription.bicepparam
}
```

## Verify

```powershell
$Scope = "/subscriptions/$TestSubscriptionId"
foreach ($RoleDefinitionId in @($AppServiceRoleDefinitionId, $VmRoleDefinitionId)) {
  $RoleDefinitionGuid = ($RoleDefinitionId -split '/')[-1]
  az role definition list `
    --scope $Scope `
    --name $RoleDefinitionGuid `
    --query "[].{roleName:roleName,id:id,assignableScopes:assignableScopes,permissions:permissions}" `
    --output json

  az role assignment list `
    --scope $Scope `
    --assignee-object-id $IsolationWorkerPrincipalId `
    --fill-principal-name false `
    --query "[?ends_with(roleDefinitionId, '$RoleDefinitionGuid')].{role:roleDefinitionName,scope:scope,principalId:principalId}" `
    --output json
}
```

Each role grants only its resource-specific permissions in the test subscription. If that
subscription inherits production access from a parent management group, the test role does not
narrow the inherited permissions.

