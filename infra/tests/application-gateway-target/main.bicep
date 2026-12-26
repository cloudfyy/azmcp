targetScope = 'subscription'

@description('Unique run identifier used for ownership tags and deterministic names.')
@minLength(8)
param runId string

@description('Dedicated resource group for this disposable lab run.')
param resourceGroupName string

@description('Azure China region validated for both Application Gateway v2 SKUs.')
param location string = 'chinanorth3'

resource labResourceGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: {
    'azmcp-purpose': 'application-gateway-isolation-lab'
    'azmcp-run-id': runId
  }
}

module lab './modules/application-gateway-lab.bicep' = {
  name: 'application-gateway-isolation-lab'
  scope: labResourceGroup
  params: {
    runId: runId
    location: location
  }
}

output resourceGroupId string = labResourceGroup.id
output standardGatewayResourceId string = lab.outputs.standardGatewayResourceId
output standardGatewayPublicIpAddress string = lab.outputs.standardGatewayPublicIpAddress
output standardGatewayFrontendUrl string = lab.outputs.standardGatewayFrontendUrl
output standardGatewaySubnetResourceId string = lab.outputs.standardGatewaySubnetResourceId
output standardOriginalNsgResourceId string = lab.outputs.standardOriginalNsgResourceId
output wafGatewayResourceId string = lab.outputs.wafGatewayResourceId
output wafGatewayPublicIpAddress string = lab.outputs.wafGatewayPublicIpAddress
output wafGatewayFrontendUrl string = lab.outputs.wafGatewayFrontendUrl
output wafGatewaySubnetResourceId string = lab.outputs.wafGatewaySubnetResourceId
output backendHostName string = lab.outputs.backendHostName
