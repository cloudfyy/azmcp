targetScope = 'resourceGroup'

param controlAppName string
param controlAppPrincipalId string
param isolationTargetAppNames array

var roleNameSuffix = take(uniqueString(resourceGroup().id, controlAppName, 'azmcp-isolator'), 10)

resource isolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(resourceGroup().id, controlAppName, 'azmcp-app-service-isolator')
  properties: {
    roleName: 'Azmcp App Service Isolator ${roleNameSuffix}'
    description: 'Allows the azmcp control App Service to read and patch only explicitly assigned Web App resources.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.Web/sites/read'
          'Microsoft.Web/sites/write'
        ]
        notActions: []
        dataActions: []
        notDataActions: []
      }
    ]
    assignableScopes: [
      resourceGroup().id
    ]
  }
}

resource isolationTargets 'Microsoft.Web/sites@2024-11-01' existing = [
  for targetAppName in isolationTargetAppNames: {
    name: targetAppName
  }
]

resource targetRoleAssignments 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for index in range(0, length(isolationTargetAppNames)): {
    name: guid(isolationTargets[index].id, controlAppPrincipalId, isolationRole.id)
    scope: isolationTargets[index]
    properties: {
      principalId: controlAppPrincipalId
      principalType: 'ServicePrincipal'
      roleDefinitionId: isolationRole.id
    }
  }
]

output roleDefinitionId string = isolationRole.id
output targetResourceIds array = [
  for index in range(0, length(isolationTargetAppNames)): isolationTargets[index].id
]
