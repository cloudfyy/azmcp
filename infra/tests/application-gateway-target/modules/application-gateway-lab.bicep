targetScope = 'resourceGroup'

@minLength(8)
param runId string
param location string

var suffix = take(uniqueString(subscription().id, resourceGroup().id, runId), 10)
var tags = {
  'azmcp-purpose': 'application-gateway-isolation-lab'
  'azmcp-run-id': runId
}
var standardSubnetName = 'agw-standard'
var wafSubnetName = 'agw-waf'

resource backendPlan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: 'azmcp-agw-backend-${suffix}'
  location: location
  tags: tags
  kind: 'linux'
  sku: {
    name: 'B1'
    tier: 'Basic'
    size: 'B1'
    capacity: 1
  }
  properties: {
    reserved: true
  }
}

resource backend 'Microsoft.Web/sites@2024-04-01' = {
  name: 'azmcp-agw-backend-${suffix}'
  location: location
  tags: tags
  kind: 'app,linux'
  properties: {
    serverFarmId: backendPlan.id
    httpsOnly: false
    publicNetworkAccess: 'Enabled'
    siteConfig: {
      alwaysOn: true
      linuxFxVersion: 'NODE|20-lts'
      http20Enabled: true
      minTlsVersion: '1.2'
    }
  }
}

resource standardOriginalNsg 'Microsoft.Network/networkSecurityGroups@2024-05-01' = {
  name: 'azmcp-agw-standard-original-${suffix}'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'AllowGatewayManager'
        properties: {
          priority: 100
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourcePortRange: '*'
          destinationPortRange: '65200-65535'
          sourceAddressPrefix: 'GatewayManager'
          destinationAddressPrefix: '*'
        }
      }
      {
        name: 'AllowAzureLoadBalancer'
        properties: {
          priority: 110
          protocol: '*'
          access: 'Allow'
          direction: 'Inbound'
          sourcePortRange: '*'
          destinationPortRange: '*'
          sourceAddressPrefix: 'AzureLoadBalancer'
          destinationAddressPrefix: '*'
        }
      }
      {
        name: 'AllowInternetHttp'
        properties: {
          priority: 120
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourcePortRange: '*'
          destinationPortRange: '80'
          sourceAddressPrefix: 'Internet'
          destinationAddressPrefix: '*'
        }
      }
      {
        name: 'DenyDocumentationRangeOutbound'
        properties: {
          priority: 300
          protocol: '*'
          access: 'Deny'
          direction: 'Outbound'
          sourcePortRange: '*'
          destinationPortRange: '*'
          sourceAddressPrefix: '*'
          destinationAddressPrefix: '192.0.2.0/24'
          description: 'Harmless custom outbound rule used to verify exact preservation.'
        }
      }
    ]
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: 'azmcp-agw-vnet-${suffix}'
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        '10.77.0.0/16'
      ]
    }
    subnets: [
      {
        name: standardSubnetName
        properties: {
          addressPrefix: '10.77.0.0/24'
          delegations: [
            {
              name: 'application-gateway'
              properties: {
                serviceName: 'Microsoft.Network/applicationGateways'
              }
            }
          ]
          networkSecurityGroup: {
            id: standardOriginalNsg.id
          }
        }
      }
      {
        name: wafSubnetName
        properties: {
          addressPrefix: '10.77.1.0/24'
          delegations: [
            {
              name: 'application-gateway'
              properties: {
                serviceName: 'Microsoft.Network/applicationGateways'
              }
            }
          ]
        }
      }
    ]
  }
}

resource standardPublicIp 'Microsoft.Network/publicIPAddresses@2024-05-01' = {
  name: 'azmcp-agw-standard-pip-${suffix}'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Regional'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
  }
}

resource wafPublicIp 'Microsoft.Network/publicIPAddresses@2024-05-01' = {
  name: 'azmcp-agw-waf-pip-${suffix}'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Regional'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
  }
}

resource wafPolicy 'Microsoft.Network/ApplicationGatewayWebApplicationFirewallPolicies@2024-05-01' = {
  name: 'azmcp-agw-waf-policy-${suffix}'
  location: location
  tags: tags
  properties: {
    policySettings: {
      state: 'Disabled'
      mode: 'Detection'
      requestBodyCheck: false
    }
    managedRules: {
      managedRuleSets: [
        {
          ruleSetType: 'OWASP'
          ruleSetVersion: '3.2'
        }
      ]
    }
  }
}

module standardGateway './gateway.bicep' = {
  name: 'standard-v2-gateway'
  params: {
    gatewayName: 'azmcp-agw-standard-${suffix}'
    location: location
    tags: tags
    tier: 'Standard_v2'
    subnetResourceId: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, standardSubnetName)
    publicIpResourceId: standardPublicIp.id
    backendHostName: backend.properties.defaultHostName
  }
}

module wafGateway './gateway.bicep' = {
  name: 'waf-v2-gateway'
  params: {
    gatewayName: 'azmcp-agw-waf-${suffix}'
    location: location
    tags: tags
    tier: 'WAF_v2'
    subnetResourceId: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, wafSubnetName)
    publicIpResourceId: wafPublicIp.id
    backendHostName: backend.properties.defaultHostName
    wafPolicyResourceId: wafPolicy.id
  }
}

output standardGatewayResourceId string = standardGateway.outputs.gatewayResourceId
output standardGatewayPublicIpAddress string = standardPublicIp.properties.ipAddress
output standardGatewayFrontendUrl string = 'http://${standardPublicIp.properties.ipAddress}/'
output standardGatewaySubnetResourceId string = resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, standardSubnetName)
output standardOriginalNsgResourceId string = standardOriginalNsg.id
output wafGatewayResourceId string = wafGateway.outputs.gatewayResourceId
output wafGatewayPublicIpAddress string = wafPublicIp.properties.ipAddress
output wafGatewayFrontendUrl string = 'http://${wafPublicIp.properties.ipAddress}/'
output wafGatewaySubnetResourceId string = resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, wafSubnetName)
output backendHostName string = backend.properties.defaultHostName
