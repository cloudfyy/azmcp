targetScope = 'subscription'

@description('Tenant-unique display name of the test custom role.')
param roleName string = 'Azmcp Resource Isolation Operator (Test)'

@description('Description shown for the custom role in Azure IAM.')
param roleDescription string = 'Allows the dedicated azmcp isolation identity to update Web App public access and attach deny-all NSGs to Virtual Machine NICs.'

resource appServiceIsolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(subscription().id, 'azmcp-app-service-isolator')
  properties: {
    roleName: roleName
    description: roleDescription
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.Web/sites/read'
          'Microsoft.Web/sites/write'
          'Microsoft.Compute/virtualMachines/read'
          'Microsoft.Network/networkInterfaces/read'
          'Microsoft.Network/networkInterfaces/write'
          'Microsoft.Network/networkSecurityGroups/read'
          'Microsoft.Network/networkSecurityGroups/write'
          'Microsoft.Network/networkSecurityGroups/join/action'
        ]
        notActions: []
        dataActions: []
        notDataActions: []
      }
    ]
    assignableScopes: [
      subscription().id
    ]
  }
}

output roleDefinitionId string = appServiceIsolationRole.id
output roleName string = appServiceIsolationRole.properties.roleName
output assignableScope string = subscription().id
