targetScope = 'subscription'

@description('Tenant-unique display name of the test Application Gateway isolation role.')
param applicationGatewayRoleName string = 'Azmcp Application Gateway Isolation Operator (Test)'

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

output applicationGatewayRoleDefinitionId string = applicationGatewayIsolationRole.id
output applicationGatewayRoleName string = applicationGatewayIsolationRole.properties.roleName
output assignableScope string = subscription().id
