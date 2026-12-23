targetScope = 'resourceGroup'

@description('Azure region for the Web App target.')
param location string = resourceGroup().location

@description('Short workload name used to derive globally unique resource names.')
@minLength(3)
@maxLength(18)
param workloadName string = 'isolationlab'

@description('Dedicated App Service Plan SKU for the lab target.')
@allowed([
  'B1'
  'S1'
  'P1v3'
])
param planSku string = 'B1'

@description('.NET Framework version configured for the target Web App.')
@allowed([
  'v8.0'
  'v9.0'
  'v10.0'
])
param netFrameworkVersion string = 'v10.0'

@description('Web App health endpoint. Leave blank until target application code is deployed.')
param healthCheckPath string = ''

@description('Optional Log Analytics workspace resource ID for Web App diagnostics.')
param logAnalyticsWorkspaceResourceId string = ''

module target './modules/appservice-target.bicep' = {
  name: 'appservice-isolation-target'
  params: {
    location: location
    workloadName: workloadName
    planSku: planSku
    netFrameworkVersion: netFrameworkVersion
    healthCheckPath: healthCheckPath
    logAnalyticsWorkspaceResourceId: logAnalyticsWorkspaceResourceId
  }
}

output appServicePlanResourceId string = target.outputs.appServicePlanResourceId
output webAppResourceId string = target.outputs.webAppResourceId
output webAppName string = target.outputs.webAppName
output webAppHostName string = target.outputs.webAppHostName
output webAppPrincipalId string = target.outputs.webAppPrincipalId
