using './main.bicep'

param location = 'chinanorth3'
param resourceGroupName = 'pgsqltest'
param workloadName = 'azmcp'
param environmentName = 'test'
param appServicePlanSku = 'B1'

param entraTenantId = 'e8c0f7f4-ac60-41d9-84e5-947027d21034'
param entraServerClientId = readEnvironmentVariable('AZMCP_ENTRA_SERVER_CLIENT_ID')

param automationAccountName = 'aa-pgprobe-fakt2r6biig4k'
param postgresServerName = 'psql-probe-fakt2r6biig4k'
param postgresVersion = '16'
param postgresSkuName = 'Standard_B1ms'
param postgresAvailabilityZone = '1'
param postgresStorageSizeGb = 32
param postgresStorageIops = 120
param postgresStorageTier = 'P4'
param postgresBackupRetentionDays = 7
param postgresEntraAdministratorObjectId = readEnvironmentVariable('AZMCP_POSTGRES_ENTRA_ADMIN_OBJECT_ID')
param postgresEntraAdministratorPrincipalName = readEnvironmentVariable('AZMCP_POSTGRES_ENTRA_ADMIN_PRINCIPAL_NAME')
param postgresEntraAdministratorPrincipalType = 'User'
param postgresDatabaseName = 'inventory'
param postgresPrincipalName = ''
param postgresClientFirewallRuleName = 'ip2'
param postgresClientFirewallStartAddress = readEnvironmentVariable('AZMCP_POSTGRES_CLIENT_FIREWALL_START')
param postgresClientFirewallEndAddress = readEnvironmentVariable('AZMCP_POSTGRES_CLIENT_FIREWALL_END')

param isolationEnabled = true
param isolationWorkerEnabled = true
param isolationTargetAppNames = []
param additionalProtectedResourceIds = []

param notificationEnabled = false
param notificationSenderUserId = ''
param notificationRecipientAddresses = []

param logAnalyticsWorkspaceResourceId = ''

param scanSubscriptionIds = [
  '4157b2d1-e1d0-4c44-8ef3-2bcda2f98d56'
]
param scannerRunbookName = 'ScanAzurePublicInventory'
param scannerRuntimeEnvironmentName = 'probe-powershell-7-6'
param scannerPostgresPrincipalName = ''
param enableScannerSchedule = false
param scannerScheduleStartTime = '2099-01-01T00:00:00Z'
param scannerScheduleFrequency = 'Day'
param scannerScheduleInterval = 1
