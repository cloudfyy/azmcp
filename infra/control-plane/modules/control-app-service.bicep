targetScope = 'resourceGroup'

param location string
param workloadName string
param environmentName string
param mcpWebAppName string
param appServicePlanSku string
param enableVnetIntegration bool
param vnetResourceId string
param subnetResourceId string
param tenantId string
param mcpServerClientId string
param postgresHost string
param postgresDatabaseName string
param postgresPrincipalName string
param isolationEnabled bool
param isolationWorkerEnabled bool
param isolationGatewayEnabled bool
param isolationGatewayArmApiVersion string
param protectedResourceIds array
param notificationEnabled bool
param notificationSenderUserId string
param notificationRecipientAddresses array
param logAnalyticsWorkspaceResourceId string

var suffix = toLower(take(uniqueString(resourceGroup().id, workloadName, environmentName, 'control-app'), 10))
var appServicePlanName = take('asp-${workloadName}-${environmentName}-${suffix}', 40)
var generatedWebAppName = take('app-${workloadName}-${environmentName}-${suffix}', 60)
var webAppName = empty(mcpWebAppName)
  ? generatedWebAppName
  : length(mcpWebAppName) >= 2 && length(mcpWebAppName) <= 60
      ? mcpWebAppName
      : fail('mcpWebAppName must contain 2 to 60 characters.')
var resolvedPostgresPrincipalName = empty(postgresPrincipalName) ? webAppName : postgresPrincipalName
var allProtectedResourceIds = concat(protectedResourceIds, [
  webApp.id
])
var protectedResourceSettings = toObject(
  range(0, length(allProtectedResourceIds)),
  index => 'Isolation__ProtectedResourceIds__${index}',
  index => allProtectedResourceIds[index]
)
var notificationRecipientSettings = toObject(
  range(0, length(notificationRecipientAddresses)),
  index => 'Isolation__Notification__RecipientAddresses__${index}',
  index => notificationRecipientAddresses[index]
)
var validatedVnetResourceId = enableVnetIntegration
  ? empty(vnetResourceId)
      ? fail('vnetResourceId is required when MCP Web App VNet integration is enabled.')
      : !contains(toLower(vnetResourceId), '/providers/microsoft.network/virtualnetworks/')
          ? fail('vnetResourceId must reference a Microsoft.Network/virtualNetworks resource.')
          : vnetResourceId
  : ''
var validatedSubnetResourceId = enableVnetIntegration
  ? empty(subnetResourceId)
      ? fail('subnetResourceId is required when MCP Web App VNet integration is enabled.')
      : !startsWith(toLower(subnetResourceId), '${toLower(validatedVnetResourceId)}/subnets/')
          ? fail('subnetResourceId must identify a subnet in vnetResourceId.')
          : subnetResourceId
  : ''
// Avoid having ARM interpret the leading bracket as a deployment expression.
#disable-next-line prefer-interpolation
var notificationSubjectPrefix = concat('[', 'Emergency Isolation]')
var baseAppSettings = {
  ASPNETCORE_ENVIRONMENT: 'Production'
  ASPNETCORE_FORWARDEDHEADERS_ENABLED: 'true'
  DOTNET_ENVIRONMENT: 'Production'
  AzureAuth__Cloud: 'AzureChina'
  AzureAuth__Strategy: 'HostingEnvironmentIdentity'
  AzureAuth__ManagedIdentityClientId: ''
  Entra__TenantId: tenantId
  Entra__ClientId: mcpServerClientId
  Mcp__Resource: 'https://${webApp.properties.defaultHostName}/mcp'
  Isolation__Enabled: string(isolationEnabled)
  Isolation__PostgresHost: postgresHost
  Isolation__PostgresDatabase: postgresDatabaseName
  Isolation__PostgresUsername: resolvedPostgresPrincipalName
  Isolation__ArmApiVersion: '2024-04-01'
  Isolation__GatewayEnabled: string(isolationGatewayEnabled)
  Isolation__GatewayArmApiVersion: isolationGatewayArmApiVersion
  Isolation__MaxInventoryAgeMinutes: '60'
  Isolation__PreviewLifetimeMinutes: '10'
  Isolation__LogToPostgres: 'true'
  Isolation__WorkerEnabled: string(isolationWorkerEnabled)
  Isolation__WorkerPollIntervalSeconds: '2'
  Isolation__WorkerLeaseDurationSeconds: '120'
  Isolation__WorkerMaxAttempts: '3'
  Isolation__WorkerRetryBaseSeconds: '5'
  Isolation__WorkerRetryMaxSeconds: '60'
  Isolation__Notification__Enabled: string(notificationEnabled)
  Isolation__Notification__ManagedIdentityClientId: ''
  Isolation__Notification__SenderUserId: notificationSenderUserId
  Isolation__Notification__SubjectPrefix: notificationSubjectPrefix
  Isolation__Notification__SaveToSentItems: 'false'
  Isolation__Notification__WorkerPollIntervalSeconds: '5'
  Isolation__Notification__WorkerLeaseDurationSeconds: '120'
  Isolation__Notification__WorkerMaxAttempts: '5'
  Isolation__Notification__WorkerRetryBaseSeconds: '10'
  Isolation__Notification__WorkerRetryMaxSeconds: '600'
  Logging__LogLevel__Default: 'Information'
  'Logging__LogLevel__Microsoft.AspNetCore': 'Warning'
  Logging__LogLevel__Azure: 'Warning'
}

resource appServicePlan 'Microsoft.Web/serverfarms@2024-11-01' = {
  name: appServicePlanName
  location: location
  kind: 'app'
  sku: {
    name: appServicePlanSku
    tier: appServicePlanSku == 'B1' ? 'Basic' : (appServicePlanSku == 'S1' ? 'Standard' : 'PremiumV3')
    size: appServicePlanSku
    capacity: 1
  }
  properties: {
    perSiteScaling: false
    reserved: false
    zoneRedundant: false
  }
  tags: {
    workload: workloadName
    environment: environmentName
    managedBy: 'bicep'
    purpose: 'azmcp-control-plane'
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
    clientCertEnabled: false
    httpsOnly: true
    publicNetworkAccess: enableVnetIntegration ? 'Disabled' : 'Enabled'
    serverFarmId: appServicePlan.id
    virtualNetworkSubnetId: enableVnetIntegration ? validatedSubnetResourceId : null
    siteConfig: {
      alwaysOn: true
      ftpsState: 'Disabled'
      healthCheckPath: '/health'
      http20Enabled: true
      minTlsVersion: '1.2'
      netFrameworkVersion: 'v10.0'
      remoteDebuggingEnabled: false
      scmMinTlsVersion: '1.2'
      use32BitWorkerProcess: false
      webSocketsEnabled: false
    }
  }
  tags: {
    workload: workloadName
    environment: environmentName
    managedBy: 'bicep'
    purpose: 'azmcp-control-plane'
  }
}

resource appSettings 'Microsoft.Web/sites/config@2024-11-01' = {
  parent: webApp
  name: 'appsettings'
  properties: union(baseAppSettings, protectedResourceSettings, notificationRecipientSettings)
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

output appServicePlanName string = appServicePlan.name
output webAppName string = webApp.name
output webAppHostName string = webApp.properties.defaultHostName
output webAppResourceId string = webApp.id
output webAppPrincipalId string = webApp.identity.principalId
output mcpEndpoint string = 'https://${webApp.properties.defaultHostName}/mcp'
output protectedResourceMetadataUrl string = 'https://${webApp.properties.defaultHostName}/.well-known/oauth-protected-resource/mcp'
output healthEndpoint string = 'https://${webApp.properties.defaultHostName}/health'
output postgresPrincipalName string = resolvedPostgresPrincipalName
