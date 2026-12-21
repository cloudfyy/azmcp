targetScope = 'subscription'

@description('Object ID of the scanner Automation Account system-assigned identity.')
param principalId string

@allowed([
  'ServicePrincipal'
])
param principalType string

var readerRoleId = 'acdd72a7-3385-48ef-bd42-f606fba81ae7'

resource reader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(subscription().id, principalId, readerRoleId)
  properties: {
    principalId: principalId
    principalType: principalType
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', readerRoleId)
  }
}

output roleAssignmentId string = reader.id
