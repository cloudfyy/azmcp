targetScope = 'resourceGroup'

param gatewayName string
param location string
param tags object

@allowed([
  'Standard_v2'
  'WAF_v2'
])
param tier string

param subnetResourceId string
param publicIpResourceId string
param backendHostName string
param wafPolicyResourceId string = ''

var gatewayId = resourceId('Microsoft.Network/applicationGateways', gatewayName)
var frontendIpId = '${gatewayId}/frontendIPConfigurations/public'
var frontendPortId = '${gatewayId}/frontendPorts/http'
var listenerId = '${gatewayId}/httpListeners/http'
var backendPoolId = '${gatewayId}/backendAddressPools/backend'
var backendSettingsId = '${gatewayId}/backendHttpSettingsCollection/http'
var probeId = '${gatewayId}/probes/health'

resource gateway 'Microsoft.Network/applicationGateways@2024-05-01' = {
  name: gatewayName
  location: location
  tags: tags
  properties: union({
    sku: {
      name: tier
      tier: tier
      capacity: 1
    }
    gatewayIPConfigurations: [
      {
        name: 'gateway-ip'
        properties: {
          subnet: {
            id: subnetResourceId
          }
        }
      }
    ]
    frontendIPConfigurations: [
      {
        name: 'public'
        properties: {
          publicIPAddress: {
            id: publicIpResourceId
          }
        }
      }
    ]
    frontendPorts: [
      {
        name: 'http'
        properties: {
          port: 80
        }
      }
    ]
    backendAddressPools: [
      {
        name: 'backend'
        properties: {
          backendAddresses: [
            {
              fqdn: backendHostName
            }
          ]
        }
      }
    ]
    backendHttpSettingsCollection: [
      {
        name: 'http'
        properties: {
          port: 80
          protocol: 'Http'
          cookieBasedAffinity: 'Disabled'
          requestTimeout: 20
          pickHostNameFromBackendAddress: true
          probe: {
            id: probeId
          }
        }
      }
    ]
    probes: [
      {
        name: 'health'
        properties: {
          protocol: 'Http'
          path: '/'
          interval: 30
          timeout: 20
          unhealthyThreshold: 3
          pickHostNameFromBackendHttpSettings: true
          match: {
            statusCodes: [
              '200-399'
            ]
          }
        }
      }
    ]
    httpListeners: [
      {
        name: 'http'
        properties: {
          frontendIPConfiguration: {
            id: frontendIpId
          }
          frontendPort: {
            id: frontendPortId
          }
          protocol: 'Http'
          requireServerNameIndication: false
        }
      }
    ]
    requestRoutingRules: [
      {
        name: 'default'
        properties: {
          priority: 100
          ruleType: 'Basic'
          httpListener: {
            id: listenerId
          }
          backendAddressPool: {
            id: backendPoolId
          }
          backendHttpSettings: {
            id: backendSettingsId
          }
        }
      }
    ]
    enableHttp2: false
  }, tier == 'WAF_v2' ? {
    firewallPolicy: {
      id: wafPolicyResourceId
    }
  } : {})
}

output gatewayResourceId string = gateway.id
