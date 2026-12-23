# Test authorization deployment

Use this runbook to deploy the test isolation role definition at the approved subscription and
assign it to the dedicated test isolation worker identity.

Run all commands from the repository root.

## Prerequisites

- The test control plane and test targets are in the selected subscription.
- The deployment identity can create role definitions and role assignments at that subscription.
- `$IsolationWorkerPrincipalId` is the Microsoft Entra **object ID** of the dedicated worker
  managed identity or service principal, not its client ID.

The custom role contains only:

- `Microsoft.Web/sites/read`
- `Microsoft.Web/sites/write`
- `Microsoft.Compute/virtualMachines/read`
- `Microsoft.Network/networkInterfaces/read`
- `Microsoft.Network/networkInterfaces/write`
- `Microsoft.Network/networkSecurityGroups/read`
- `Microsoft.Network/networkSecurityGroups/write`
- `Microsoft.Network/networkSecurityGroups/join/action`

Manual VM rollback also requires an operator with `Microsoft.Network/networkSecurityGroups/delete`;
that action is intentionally not granted to the isolation worker.

## Initialize variables

```powershell
az cloud set --name AzureChinaCloud

$TestSubscriptionId = '<test-subscription-id>'
$IsolationWorkerPrincipalId = '<dedicated-worker-entra-object-id>'
$DeploymentLocation = 'chinanorth3'
$RoleDeploymentName = 'azmcp-app-service-isolation-test-role-definition'
$AssignmentDeploymentName = 'azmcp-app-service-isolation-test-role-assignment'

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

$RoleDefinitionId = az deployment sub show `
  --subscription $TestSubscriptionId `
  --name $RoleDeploymentName `
  --query 'properties.outputs.roleDefinitionId.value' `
  --output tsv
```

## Assign the role

The assignment parameter file reads these environment variables:

```powershell
$env:AZMCP_TEST_SUBSCRIPTION_ID = $TestSubscriptionId
$env:AZMCP_ISOLATION_ROLE_DEFINITION_ID = $RoleDefinitionId
$env:AZMCP_ISOLATION_PRINCIPAL_ID = $IsolationWorkerPrincipalId
```

Review the assignment:

```powershell
az deployment sub what-if `
  --subscription $TestSubscriptionId `
  --location $DeploymentLocation `
  --name $AssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\subscription.bicep `
  --parameters .\infra\authorization\assignments\subscription.bicepparam
```

The template rejects a subscription mismatch. Create the assignment only after reviewing the
result:

```powershell
az deployment sub create `
  --subscription $TestSubscriptionId `
  --location $DeploymentLocation `
  --name $AssignmentDeploymentName `
  --template-file .\infra\authorization\assignments\subscription.bicep `
  --parameters .\infra\authorization\assignments\subscription.bicepparam
```

## Verify

```powershell
$Scope = "/subscriptions/$TestSubscriptionId"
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
```

The role grant covers every App Service, VM, NIC, and NSG in the test subscription. If that
subscription inherits production access from a parent management group, the test role does not
narrow the inherited permissions.

