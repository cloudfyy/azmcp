targetScope = 'resourceGroup'

@description('Azure region for all target resources.')
param location string

@description('Short workload name used in derived resource names.')
param workloadName string

@description('Dedicated App Service Plan SKU.')
param planSku string

@description('.NET Framework version configured for the target Web App.')
param netFrameworkVersion string

@description('Optional Web App health check path.')
param healthCheckPath string

@description('Optional Log Analytics workspace resource ID.')
param logAnalyticsWorkspaceResourceId string

var suffix = toLower(uniqueString(resourceGroup().id, workloadName, 'appservice-target'))
var planName = take('asp-web-${workloadName}-${suffix}', 40)
var webAppName = take('app-${workloadName}-${suffix}', 60)

resource appServicePlan 'Microsoft.Web/serverfarms@2024-11-01' = {
  name: planName
  location: location
  sku: {
    name: planSku
    tier: planSku == 'B1' ? 'Basic' : (planSku == 'S1' ? 'Standard' : 'PremiumV3')
    size: planSku
    capacity: 1
  }
  properties: {
    perSiteScaling: false
    reserved: false
    zoneRedundant: false
  }
  tags: {
    purpose: 'azure-emergency-isolation-appservice-target'
  }
}

resource webApp 'Microsoft.Web/sites@2024-11-01' = {
  name: webAppName
  location: location
  kind: 'app'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    clientAffinityEnabled: false
    httpsOnly: true
    publicNetworkAccess: 'Enabled'
    serverFarmId: appServicePlan.id
    siteConfig: {
      alwaysOn: true
      ftpsState: 'Disabled'
      healthCheckPath: healthCheckPath
      http20Enabled: true
      minTlsVersion: '1.2'
      netFrameworkVersion: netFrameworkVersion
      remoteDebuggingEnabled: false
      scmMinTlsVersion: '1.2'
      use32BitWorkerProcess: false
      webSocketsEnabled: false
    }
  }
  tags: {
    purpose: 'azure-emergency-isolation-appservice-target'
  }
}

resource ftpPublishingCredentials 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: webApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource scmPublishingCredentials 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: webApp
  name: 'scm'
  properties: {
    allow: false
  }
}

resource webAppDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = if (!empty(logAnalyticsWorkspaceResourceId)) {
  name: 'send-to-log-analytics'
  scope: webApp
  properties: {
    workspaceId: logAnalyticsWorkspaceResourceId
    logs: [
      {
        categoryGroup: 'allLogs'
        enabled: true
      }
    ]
    metrics: [
      {
        category: 'AllMetrics'
        enabled: true
      }
    ]
  }
}

output appServicePlanResourceId string = appServicePlan.id
output webAppResourceId string = webApp.id
output webAppName string = webApp.name
output webAppHostName string = webApp.properties.defaultHostName
output webAppPrincipalId string = webApp.identity.principalId
