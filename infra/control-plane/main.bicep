targetScope = 'subscription'

@description('Azure China region for the new control-plane resources.')
param location string = 'chinanorth3'

@description('Existing resource group that contains the control plane, PostgreSQL, and Automation Account.')
param resourceGroupName string

@description('Short workload name used to derive resource names.')
@minLength(3)
@maxLength(12)
param workloadName string = 'azmcp'

@description('Deployment environment used for naming and tags.')
@allowed([
  'dev'
  'test'
  'staging'
  'prod'
])
param environmentName string = 'test'

@description('Windows App Service Plan SKU for the MCP control service.')
@allowed([
  'B1'
  'S1'
  'P1v3'
])
param appServicePlanSku string = 'B1'

@description('Microsoft Entra tenant ID used to validate MCP access tokens.')
@minLength(36)
@maxLength(36)
param entraTenantId string

@description('Application (client) ID of the MCP server app registration.')
@minLength(36)
@maxLength(36)
param entraServerClientId string

@description('PostgreSQL Flexible Server name managed by the control plane.')
@minLength(3)
@maxLength(63)
param postgresServerName string

@description('PostgreSQL major version.')
@allowed([
  '16'
])
param postgresVersion string = '16'

@description('PostgreSQL Burstable compute SKU.')
@allowed([
  'Standard_B1ms'
  'Standard_B2s'
])
param postgresSkuName string = 'Standard_B1ms'

@description('Availability zone for the PostgreSQL primary server.')
@allowed([
  '1'
  '2'
  '3'
])
param postgresAvailabilityZone string = '1'

@description('PostgreSQL Premium SSD storage capacity in GB.')
@minValue(32)
@maxValue(65536)
param postgresStorageSizeGb int = 32

@description('PostgreSQL Premium storage provisioned IOPS.')
@minValue(120)
@maxValue(80000)
param postgresStorageIops int = 120

@description('PostgreSQL Premium storage performance tier.')
@allowed([
  'P4'
  'P6'
  'P10'
  'P15'
  'P20'
  'P30'
  'P40'
  'P50'
  'P60'
  'P70'
  'P80'
])
param postgresStorageTier string = 'P4'

@description('PostgreSQL backup retention in days.')
@minValue(7)
@maxValue(35)
param postgresBackupRetentionDays int = 7

@description('Microsoft Entra administrator object ID for PostgreSQL.')
@minLength(36)
@maxLength(36)
param postgresEntraAdministratorObjectId string

@description('Microsoft Entra administrator principal name for PostgreSQL.')
@minLength(3)
param postgresEntraAdministratorPrincipalName string

@description('Microsoft Entra administrator principal type for PostgreSQL.')
@allowed([
  'User'
  'Group'
  'ServicePrincipal'
])
param postgresEntraAdministratorPrincipalType string = 'User'

@description('PostgreSQL custom client firewall rule name.')
param postgresClientFirewallRuleName string = 'ip2'

@description('Start address of the approved PostgreSQL client firewall range.')
@minLength(7)
param postgresClientFirewallStartAddress string

@description('End address of the approved PostgreSQL client firewall range.')
@minLength(7)
param postgresClientFirewallEndAddress string

@description('Automation Account name. The deployment reconciles it in place or creates it if absent.')
@minLength(6)
@maxLength(50)
param automationAccountName string

@description('Existing PostgreSQL database that contains inventory and isolation data.')
param postgresDatabaseName string = 'inventory'

@description('PostgreSQL Entra principal for the control App Service. Blank uses the generated Web App name.')
param postgresPrincipalName string = ''

@description('Enable the isolation tool and PostgreSQL background worker.')
param isolationEnabled bool = true

@description('Run the PostgreSQL isolation worker inside App Service.')
param isolationWorkerEnabled bool = true

@description('Exact Web App names in this resource group that the control identity may read and patch.')
param isolationTargetAppNames array = []

@description('Additional exact control-plane resource IDs that the isolate operation must reject.')
param additionalProtectedResourceIds array = []

@description('Enable PostgreSQL-backed Microsoft Graph notifications.')
param notificationEnabled bool = false

@description('Microsoft 365 sender mailbox UPN, email address, or object ID. Required when notifications are enabled.')
param notificationSenderUserId string = ''

@description('Microsoft 365 recipient UPN/email addresses for terminal isolation notifications.')
param notificationRecipientAddresses array = []

@description('Optional Log Analytics workspace resource ID for Web App diagnostics.')
param logAnalyticsWorkspaceResourceId string = ''

@description('Subscription IDs that the Automation scanner may read.')
@minLength(1)
param scanSubscriptionIds array

@description('Scanner Runbook name in the managed Automation Account.')
param scannerRunbookName string = 'ScanAzurePublicInventory'

@description('PowerShell 7.6 runtime environment used by the scanner Runbook. It is created when absent.')
param scannerRuntimeEnvironmentName string = 'probe-powershell-7-6'

@description('PostgreSQL principal for the Automation identity. Blank uses the Automation Account name.')
param scannerPostgresPrincipalName string = ''

@description('Create and enable the recurring scanner schedule only after a successful manual run.')
param enableScannerSchedule bool = false

@description('UTC scanner schedule start time. It must be in the future when scheduling is enabled.')
param scannerScheduleStartTime string = '2099-01-01T00:00:00Z'

@allowed([
  'Hour'
  'Day'
  'Week'
  'Month'
])
param scannerScheduleFrequency string = 'Day'

@minValue(1)
@maxValue(744)
param scannerScheduleInterval int = 1

resource controlPlaneGroup 'Microsoft.Resources/resourceGroups@2022-09-01' existing = {
  name: resourceGroupName
}

module postgresql './modules/postgresql.bicep' = {
  name: 'azmcp-postgresql'
  scope: controlPlaneGroup
  params: {
    location: location
    serverName: postgresServerName
    postgresqlVersion: postgresVersion
    skuName: postgresSkuName
    availabilityZone: postgresAvailabilityZone
    storageSizeGb: postgresStorageSizeGb
    storageIops: postgresStorageIops
    storageTier: postgresStorageTier
    backupRetentionDays: postgresBackupRetentionDays
    entraTenantId: entraTenantId
    entraAdministratorObjectId: postgresEntraAdministratorObjectId
    entraAdministratorPrincipalName: postgresEntraAdministratorPrincipalName
    entraAdministratorPrincipalType: postgresEntraAdministratorPrincipalType
    databaseName: postgresDatabaseName
    clientFirewallRuleName: postgresClientFirewallRuleName
    clientFirewallStartAddress: postgresClientFirewallStartAddress
    clientFirewallEndAddress: postgresClientFirewallEndAddress
  }
}

module controlApp './modules/control-app-service.bicep' = {
  name: 'azmcp-control-app-service'
  scope: controlPlaneGroup
  params: {
    location: location
    workloadName: workloadName
    environmentName: environmentName
    appServicePlanSku: appServicePlanSku
    entraTenantId: entraTenantId
    entraServerClientId: entraServerClientId
    postgresHost: postgresql.outputs.fullyQualifiedDomainName
    postgresDatabaseName: postgresDatabaseName
    postgresPrincipalName: postgresPrincipalName
    isolationEnabled: isolationEnabled
    isolationWorkerEnabled: isolationWorkerEnabled
    protectedResourceIds: concat(
      [
        postgresql.outputs.serverResourceId
        inventoryScanner.outputs.accountResourceId
      ],
      additionalProtectedResourceIds
    )
    notificationEnabled: notificationEnabled
    notificationSenderUserId: notificationSenderUserId
    notificationRecipientAddresses: notificationRecipientAddresses
    logAnalyticsWorkspaceResourceId: logAnalyticsWorkspaceResourceId
  }
}

module isolationRbac './modules/isolation-rbac.bicep' = if (length(isolationTargetAppNames) > 0) {
  name: 'azmcp-isolation-rbac'
  scope: controlPlaneGroup
  params: {
    controlAppName: controlApp.outputs.webAppName
    controlAppPrincipalId: controlApp.outputs.webAppPrincipalId
    isolationTargetAppNames: isolationTargetAppNames
  }
}

module inventoryScanner './modules/automation-scanner.bicep' = {
  name: 'azmcp-inventory-scanner'
  scope: controlPlaneGroup
  params: {
    location: location
    automationAccountName: automationAccountName
    runbookName: scannerRunbookName
    runtimeEnvironmentName: scannerRuntimeEnvironmentName
    subscriptionIds: scanSubscriptionIds
    postgresHost: postgresql.outputs.fullyQualifiedDomainName
    postgresDatabase: postgresDatabaseName
    identityName: empty(scannerPostgresPrincipalName) ? automationAccountName : scannerPostgresPrincipalName
    enableSchedule: enableScannerSchedule
    scheduleStartTime: scannerScheduleStartTime
    scheduleFrequency: scannerScheduleFrequency
    scheduleInterval: scannerScheduleInterval
  }
}

module scannerReaderAssignments './modules/subscription-reader.bicep' = [
  for scanSubscriptionId in scanSubscriptionIds: {
    name: 'azmcp-inventory-reader-${uniqueString(scanSubscriptionId, automationAccountName)}'
    scope: subscription(scanSubscriptionId)
    params: {
      principalId: inventoryScanner.outputs.identityPrincipalId
      principalType: 'ServicePrincipal'
    }
  }
]

output subscriptionId string = subscription().subscriptionId
output resourceGroupName string = controlPlaneGroup.name
output location string = location
output appServicePlanName string = controlApp.outputs.appServicePlanName
output webAppName string = controlApp.outputs.webAppName
output webAppHostName string = controlApp.outputs.webAppHostName
output webAppResourceId string = controlApp.outputs.webAppResourceId
output webAppPrincipalId string = controlApp.outputs.webAppPrincipalId
output mcpEndpoint string = controlApp.outputs.mcpEndpoint
output protectedResourceMetadataUrl string = controlApp.outputs.protectedResourceMetadataUrl
output healthEndpoint string = controlApp.outputs.healthEndpoint
output postgresResourceId string = postgresql.outputs.serverResourceId
output postgresHost string = postgresql.outputs.fullyQualifiedDomainName
output postgresDatabaseResourceId string = postgresql.outputs.databaseResourceId
output postgresDatabaseName string = postgresql.outputs.databaseName
output postgresPrincipalName string = controlApp.outputs.postgresPrincipalName
output automationAccountResourceId string = inventoryScanner.outputs.accountResourceId
output isolationTargetResourceIds array = [
  for targetAppName in isolationTargetAppNames: resourceId(
    subscription().subscriptionId,
    resourceGroupName,
    'Microsoft.Web/sites',
    targetAppName
  )
]
output scannerRunbookName string = scannerRunbookName
output scannerIdentityPrincipalId string = inventoryScanner.outputs.identityPrincipalId
output scannerScheduleName string = inventoryScanner.outputs.scheduleName
