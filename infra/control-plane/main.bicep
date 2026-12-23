targetScope = 'subscription'

@description('Azure China region for the new control-plane resources.')
param location string = 'chinanorth3'

@description('Existing resource group that contains the control plane and PostgreSQL resources.')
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
param tenantId string = ''

@description('Application (client) ID of the MCP server app registration.')
param mcpServerClientId string

@description('PostgreSQL Flexible Server name managed by the control plane.')
param postgresServerName string = ''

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
param postgresEntraAdministratorObjectId string

@description('Microsoft Entra administrator principal name for PostgreSQL.')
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
param postgresClientFirewallStartAddress string

@description('End address of the approved PostgreSQL client firewall range.')
param postgresClientFirewallEndAddress string

@description('Use an existing Automation Account. When true, existAutomationAccountId is required and newAutoamtionAccountName must be empty.')
param userExistsAutomationAccount bool = false

@description('Automation Account name used only when userExistsAutomationAccount is false.')
param newAutoamtionAccountName string = ''

@description('Existing Automation Account resource ID used only when userExistsAutomationAccount is true.')
param existAutomationAccountId string = ''

@description('Existing PostgreSQL database that contains inventory and isolation data.')
param postgresDatabaseName string = 'inventory'

@description('PostgreSQL Entra principal for the control App Service. Blank uses the generated Web App name.')
param postgresPrincipalName string = ''

@description('Enable the isolation tool and PostgreSQL background worker.')
param isolationEnabled bool = true

@description('Run the PostgreSQL isolation worker inside App Service.')
param isolationWorkerEnabled bool = true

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
param scanSubscriptionIds array = []

@description('Scanner Runbook name in the Automation Account.')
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

@description('Enable regional VNet integration for the control-plane Web App.')
param enableControlAppVnetIntegration bool = false

@description('Existing VNet resource ID. Required when control-plane VNet integration is enabled.')
param controlAppVnetResourceId string = ''

@description('Existing delegated subnet resource ID. Required when control-plane VNet integration is enabled.')
param controlAppSubnetResourceId string = ''

var normalizedExistAutomationAccountId = toLower(existAutomationAccountId)
var hasAutomationAccountSubscriptionSegment = startsWith(normalizedExistAutomationAccountId, '/subscriptions/')
var hasAutomationAccountResourceGroupSegment = contains(normalizedExistAutomationAccountId, '/resourcegroups/')
var hasAutomationAccountTypeSegment = contains(
  normalizedExistAutomationAccountId,
  '/providers/microsoft.automation/automationaccounts/'
)
var hasExpectedAutomationAccountSegments = length(split(existAutomationAccountId, '/')) == 9
var isValidAutomationAccountResourceId = hasAutomationAccountSubscriptionSegment && hasAutomationAccountResourceGroupSegment && hasAutomationAccountTypeSegment && hasExpectedAutomationAccountSegments
var validatedAutomationAccountResourceId = userExistsAutomationAccount
  ? empty(existAutomationAccountId)
      ? fail('existAutomationAccountId is required when userExistsAutomationAccount is true.')
      : !empty(newAutoamtionAccountName)
          ? fail('newAutoamtionAccountName must be empty when userExistsAutomationAccount is true.')
          : isValidAutomationAccountResourceId
              ? existAutomationAccountId
              : fail('existAutomationAccountId must be a full Automation Account resource ID.')
  : !empty(existAutomationAccountId)
      ? fail('existAutomationAccountId must be empty when userExistsAutomationAccount is false.')
      : ''
var resolvedAutomationAccountName = userExistsAutomationAccount
  ? last(split(validatedAutomationAccountResourceId, '/'))
  : length(newAutoamtionAccountName) < 6 || length(newAutoamtionAccountName) > 50
      ? fail('newAutoamtionAccountName must contain 6 to 50 characters when userExistsAutomationAccount is false.')
      : newAutoamtionAccountName
var automationAccountSubscriptionId = userExistsAutomationAccount
  ? split(validatedAutomationAccountResourceId, '/')[2]
  : subscription().subscriptionId
var automationAccountResourceGroupName = userExistsAutomationAccount
  ? split(validatedAutomationAccountResourceId, '/')[4]
  : controlPlaneGroup.name
var resolvedAutomationAccountResourceId = userExistsAutomationAccount
  ? validatedAutomationAccountResourceId
  : '${controlPlaneGroup.id}/providers/Microsoft.Automation/automationAccounts/${resolvedAutomationAccountName}'
var validatedTenantId = length(tenantId) == 36
  ? tenantId
  : fail('tenantId must be a 36-character Microsoft Entra tenant ID.')
var validatedPostgresServerName = length(postgresServerName) >= 3 && length(postgresServerName) <= 63
  ? postgresServerName
  : fail('postgresServerName must contain 3 to 63 characters.')
var validatedMcpServerClientId = length(mcpServerClientId) == 36
  ? mcpServerClientId
  : fail('mcpServerClientId must be a 36-character application client ID.')
var validatedPostgresEntraAdministratorObjectId = length(postgresEntraAdministratorObjectId) == 36
  ? postgresEntraAdministratorObjectId
  : fail('postgresEntraAdministratorObjectId must be a 36-character Entra object ID.')
var validatedPostgresEntraAdministratorPrincipalName = length(postgresEntraAdministratorPrincipalName) >= 3
  ? postgresEntraAdministratorPrincipalName
  : fail('postgresEntraAdministratorPrincipalName must contain at least 3 characters.')
var validatedPostgresClientFirewallStartAddress = length(postgresClientFirewallStartAddress) >= 7
  ? postgresClientFirewallStartAddress
  : fail('postgresClientFirewallStartAddress must be a valid client firewall address.')
var validatedPostgresClientFirewallEndAddress = length(postgresClientFirewallEndAddress) >= 7
  ? postgresClientFirewallEndAddress
  : fail('postgresClientFirewallEndAddress must be a valid client firewall address.')
var validatedScanSubscriptionIds = enableScannerSchedule && empty(scanSubscriptionIds)
  ? fail('scanSubscriptionIds must contain at least one subscription ID when the scanner schedule is enabled.')
  : scanSubscriptionIds

resource controlPlaneGroup 'Microsoft.Resources/resourceGroups@2022-09-01' existing = {
  name: resourceGroupName
}

resource existingAutomationAccount 'Microsoft.Automation/automationAccounts@2024-10-23' existing = if (userExistsAutomationAccount) {
  name: resolvedAutomationAccountName
  scope: resourceGroup(automationAccountSubscriptionId, automationAccountResourceGroupName)
}

module postgresql './modules/postgresql.bicep' = {
  name: 'azmcp-postgresql'
  scope: controlPlaneGroup
  params: {
    location: location
    serverName: validatedPostgresServerName
    postgresqlVersion: postgresVersion
    skuName: postgresSkuName
    availabilityZone: postgresAvailabilityZone
    storageSizeGb: postgresStorageSizeGb
    storageIops: postgresStorageIops
    storageTier: postgresStorageTier
    backupRetentionDays: postgresBackupRetentionDays
    tenantId: validatedTenantId
    entraAdministratorObjectId: validatedPostgresEntraAdministratorObjectId
    entraAdministratorPrincipalName: validatedPostgresEntraAdministratorPrincipalName
    entraAdministratorPrincipalType: postgresEntraAdministratorPrincipalType
    databaseName: postgresDatabaseName
    clientFirewallRuleName: postgresClientFirewallRuleName
    clientFirewallStartAddress: validatedPostgresClientFirewallStartAddress
    clientFirewallEndAddress: validatedPostgresClientFirewallEndAddress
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
    enableVnetIntegration: enableControlAppVnetIntegration
    vnetResourceId: controlAppVnetResourceId
    subnetResourceId: controlAppSubnetResourceId
    tenantId: validatedTenantId
    mcpServerClientId: validatedMcpServerClientId
    postgresHost: postgresql.outputs.fullyQualifiedDomainName
    postgresDatabaseName: postgresDatabaseName
    postgresPrincipalName: postgresPrincipalName
    isolationEnabled: isolationEnabled
    isolationWorkerEnabled: isolationWorkerEnabled
    protectedResourceIds: concat(
      [
        postgresql.outputs.serverResourceId
        resolvedAutomationAccountResourceId
      ],
      additionalProtectedResourceIds
    )
    notificationEnabled: notificationEnabled
    notificationSenderUserId: notificationSenderUserId
    notificationRecipientAddresses: notificationRecipientAddresses
    logAnalyticsWorkspaceResourceId: logAnalyticsWorkspaceResourceId
  }
}

module managedAutomationAccount './modules/automation-account.bicep' = if (!userExistsAutomationAccount) {
  name: 'azmcp-automation-account'
  scope: controlPlaneGroup
  params: {
    location: location
    automationAccountName: resolvedAutomationAccountName
  }
}

module inventoryScanner './modules/automation-scanner.bicep' = {
  name: 'azmcp-inventory-scanner'
  scope: resourceGroup(automationAccountSubscriptionId, automationAccountResourceGroupName)
  dependsOn: [
    managedAutomationAccount
  ]
  params: {
    location: existingAutomationAccount.?location ?? location
    automationAccountName: resolvedAutomationAccountName
    runbookName: scannerRunbookName
    runtimeEnvironmentName: scannerRuntimeEnvironmentName
    subscriptionIds: validatedScanSubscriptionIds
    postgresHost: postgresql.outputs.fullyQualifiedDomainName
    postgresDatabase: postgresDatabaseName
    identityName: empty(scannerPostgresPrincipalName) ? resolvedAutomationAccountName : scannerPostgresPrincipalName
    enableSchedule: enableScannerSchedule
    scheduleStartTime: scannerScheduleStartTime
    scheduleFrequency: scannerScheduleFrequency
    scheduleInterval: scannerScheduleInterval
  }
}

module scannerReaderAssignments './modules/subscription-reader.bicep' = [
  for scanSubscriptionId in validatedScanSubscriptionIds: {
    name: 'azmcp-inventory-reader-${uniqueString(scanSubscriptionId, resolvedAutomationAccountName)}'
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
output automationAccountResourceId string = resolvedAutomationAccountResourceId
output scannerRunbookName string = scannerRunbookName
output scannerIdentityPrincipalId string = inventoryScanner.outputs.identityPrincipalId
output scannerScheduleName string = inventoryScanner.outputs.scheduleName
