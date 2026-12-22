targetScope = 'subscription'

@description('Tenant-unique display name of the test custom role.')
param roleName string = 'Azmcp App Service Isolation Operator (Test)'

@description('Description shown for the custom role in Azure IAM.')
param roleDescription string = 'Allows the dedicated azmcp isolation identity to read and update top-level Web App and Function App resources.'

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
