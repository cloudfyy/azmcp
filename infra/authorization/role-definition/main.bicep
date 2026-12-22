targetScope = 'managementGroup'

@description('Tenant-unique display name of the custom role.')
param roleName string = 'Azmcp App Service Isolation Operator'

@description('Description shown for the custom role in Azure IAM.')
param roleDescription string = 'Allows the dedicated azmcp isolation identity to read and update top-level Web App and Function App resources.'

resource appServiceIsolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(managementGroup().id, 'azmcp-app-service-isolator')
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
      managementGroup().id
    ]
  }
}

output roleDefinitionId string = appServiceIsolationRole.id
output roleName string = appServiceIsolationRole.properties.roleName
output assignableScope string = managementGroup().id
