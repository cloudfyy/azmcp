targetScope = 'subscription'

@description('Unique prefix for a disposable resource group used by the demo live test.')
@minLength(3)
@maxLength(40)
param baseName string

@description('Object ID of the test identity. Deploy only after reviewing the subscription-scoped permission grant.')
param testApplicationOid string

@allowed([
  'ServicePrincipal'
  'User'
])
param testPrincipalType string = 'ServicePrincipal'

var roleName = guid(subscription().id, baseName, 'azmcp-demo-role')

resource role 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: roleName
  properties: {
    roleName: '${baseName}-resourcegroup-demo'
    description: 'Read subscriptions and create, read, and delete disposable resource groups for the azmcp demo.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.Resources/subscriptions/read'
          'Microsoft.Resources/subscriptions/resourceGroups/read'
          'Microsoft.Resources/subscriptions/resourceGroups/write'
          'Microsoft.Resources/subscriptions/resourceGroups/delete'
        ]
        notActions: []
      }
    ]
    assignableScopes: [
      subscription().id
    ]
  }
}

resource assignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(subscription().id, roleName, testApplicationOid)
  properties: {
    principalId: testApplicationOid
    principalType: testPrincipalType
    roleDefinitionId: role.id
  }
}

output subscription string = subscription().subscriptionId
output tenant string = subscription().tenantId
output resourceGroup string = '${baseName}-demo'
output location string = deployment().location
