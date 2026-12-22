targetScope = 'resourceGroup'

@description('Azure region for the Function App target.')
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

@description('Azure Functions worker runtime.')
@allowed([
  'dotnet-isolated'
])
param functionsWorkerRuntime string = 'dotnet-isolated'

@description('.NET runtime used by the isolated Worker.')
@allowed([
  'v8.0'
])
param netFrameworkVersion string = 'v8.0'

@description('Function health endpoint. Leave blank until code is deployed.')
param healthCheckPath string = ''

@description('Optional Log Analytics workspace resource ID for Function App diagnostics.')
param logAnalyticsWorkspaceResourceId string = ''

module target './modules/function-target.bicep' = {
  name: 'function-isolation-target-module'
  params: {
    location: location
    workloadName: workloadName
    planSku: planSku
    functionsWorkerRuntime: functionsWorkerRuntime
    netFrameworkVersion: netFrameworkVersion
    healthCheckPath: healthCheckPath
    logAnalyticsWorkspaceResourceId: logAnalyticsWorkspaceResourceId
  }
}

output appServicePlanResourceId string = target.outputs.appServicePlanResourceId
output functionAppResourceId string = target.outputs.functionAppResourceId
output functionAppName string = target.outputs.functionAppName
output functionAppHostName string = target.outputs.functionAppHostName
output functionAppPrincipalId string = target.outputs.functionAppPrincipalId
output storageAccountResourceId string = target.outputs.storageAccountResourceId
output storageAccountName string = target.outputs.storageAccountName
