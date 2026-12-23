using './main.bicep'

param location = 'chinanorth3'
param resourceGroupName = ''
param workloadName = 'azmcp'
param environmentName = 'test' // dev, test, prod
param appServicePlanSku = 'B1'
param enableControlAppVnetIntegration = false
param controlAppVnetResourceId = ''
param controlAppSubnetResourceId = ''

param tenantId = ''
param mcpServerClientId = ''

param postgresServerName = ''
param postgresVersion = '16'
param postgresSkuName = 'Standard_B1ms'
param postgresAvailabilityZone = '1'
param postgresStorageSizeGb = 32
param postgresStorageIops = 120
param postgresStorageTier = 'P4'
param postgresBackupRetentionDays = 35
param postgresEntraAdministratorObjectId = ''
param postgresEntraAdministratorPrincipalName = ''
param postgresEntraAdministratorPrincipalType = 'User'
param postgresDatabaseName = 'inventory'
param postgresPrincipalName = ''
param postgresClientFirewallRuleName = 'ip2'
param postgresClientFirewallStartAddress = ''
param postgresClientFirewallEndAddress = ''

param isolationEnabled = true
param isolationWorkerEnabled = true
param additionalProtectedResourceIds = []

param notificationEnabled = false
param notificationSenderUserId = ''
param notificationRecipientAddresses = []

param logAnalyticsWorkspaceResourceId = ''

param userExistsAutomationAccount = false
param newAutoamtionAccountName = ''
param existAutomationAccountId = ''

param scanSubscriptionIds = []
param scannerRunbookName = 'ScanAzurePublicInventory'
param scannerRuntimeEnvironmentName = 'probe-powershell-7-6'
param scannerPostgresPrincipalName = ''
param enableScannerSchedule = false
param scannerScheduleStartTime = '2099-01-01T00:00:00Z'
param scannerScheduleFrequency = 'Day'
param scannerScheduleInterval = 1
