targetScope = 'subscription'

@description('Tenant-unique display name of the test App Service isolation role.')
param appServiceRoleName string = 'Azmcp App Service Isolation Operator (Test)'

@description('Tenant-unique display name of the test VM isolation role.')
param vmRoleName string = 'Azmcp VM Isolation Operator (Test)'

@description('Tenant-unique display name of the test Application Gateway isolation role.')
param applicationGatewayRoleName string = 'Azmcp Application Gateway Isolation Operator (Test)'

resource appServiceIsolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(subscription().id, 'azmcp-app-service-isolator')
  properties: {
    roleName: appServiceRoleName
    description: 'Allows the dedicated azmcp isolation identity to read and update top-level Web App and Function App resources.'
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

resource vmIsolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(subscription().id, 'azmcp-vm-isolator')
  properties: {
    roleName: vmRoleName
    description: 'Allows the dedicated azmcp isolation identity to attach deny-all NSGs to Virtual Machine NICs.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.Compute/virtualMachines/read'
          'Microsoft.Network/networkInterfaces/read'
          'Microsoft.Network/networkInterfaces/write'
          'Microsoft.Network/networkSecurityGroups/read'
          'Microsoft.Network/networkSecurityGroups/write'
          'Microsoft.Network/networkSecurityGroups/join/action'
          'Microsoft.Network/virtualNetworks/subnets/join/action'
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

resource applicationGatewayIsolationRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = {
  name: guid(subscription().id, 'azmcp-application-gateway-isolator')
  properties: {
    roleName: applicationGatewayRoleName
    description: 'Allows the dedicated azmcp isolation identity to create an isolation NSG and conditionally replace the NSG on a dedicated Application Gateway subnet.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.Network/applicationGateways/read'
          'Microsoft.Network/publicIPAddresses/read'
          'Microsoft.Network/virtualNetworks/read'
          'Microsoft.Network/virtualNetworks/subnets/read'
          'Microsoft.Network/virtualNetworks/subnets/write'
          'Microsoft.Network/virtualNetworks/subnets/join/action'
          'Microsoft.Network/networkSecurityGroups/read'
          'Microsoft.Network/networkSecurityGroups/write'
          'Microsoft.Network/networkSecurityGroups/join/action'
          'Microsoft.Resources/subscriptions/resourceGroups/read'
          'Microsoft.Authorization/locks/read'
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

output appServiceRoleDefinitionId string = appServiceIsolationRole.id
output appServiceRoleName string = appServiceIsolationRole.properties.roleName
output vmRoleDefinitionId string = vmIsolationRole.id
output vmRoleName string = vmIsolationRole.properties.roleName
output applicationGatewayRoleDefinitionId string = applicationGatewayIsolationRole.id
output applicationGatewayRoleName string = applicationGatewayIsolationRole.properties.roleName
output assignableScope string = subscription().id
