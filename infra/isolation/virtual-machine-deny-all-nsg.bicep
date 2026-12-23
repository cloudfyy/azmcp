targetScope = 'resourceGroup'

@description('Azure region of the VM NIC.')
param location string

@description('Unique NSG name for one VM NIC.')
@minLength(1)
@maxLength(80)
param networkSecurityGroupName string

@description('Isolation operation ID used for audit tags.')
param operationId string

resource isolationNsg 'Microsoft.Network/networkSecurityGroups@2024-05-01' = {
  name: networkSecurityGroupName
  location: location
  tags: {
    'managed-by': 'azmcp-resource-quarantine'
    'isolation-operation-id': operationId
  }
  properties: {
    securityRules: [
      {
        name: 'DenyAllInbound'
        properties: {
          priority: 100
          protocol: '*'
          access: 'Deny'
          direction: 'Inbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
      {
        name: 'DenyAllOutbound'
        properties: {
          priority: 100
          protocol: '*'
          access: 'Deny'
          direction: 'Outbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
    ]
  }
}

output networkSecurityGroupId string = isolationNsg.id
