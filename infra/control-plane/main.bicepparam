using './main.bicep'

param location = 'chinanorth3'
param resourceGroupName = ''
param workloadName = 'azmcp'
param environmentName = 'test' // dev, test, prod
param mcpWebAppName = ''
param appServicePlanSku = 'B1'
param enableMcpAppVnetIntegration = false
param mcpAppVnetResourceId = ''
param mcpAppSubnetResourceId = ''

param tenantId = ''
param mcpServerClientId = '' // Client ID of the MCP server managed identity or service principal.

param postgresServerName = ''
param postgresVersion = '16'
param postgresSkuName = 'Standard_B1ms'
param postgresAvailabilityZone = '1'
param postgresStorageSizeGb = 32
param postgresStorageIops = 120
param postgresStorageTier = 'P4'
param postgresBackupRetentionDays = 35
param enablePostgresAllowAzureServices = true
param postgresEntraAdministratorObjectId = ''
param postgresEntraAdministratorPrincipalName = ''
param postgresEntraAdministratorPrincipalType = 'User'
param postgresDatabaseName = 'inventory'
param postgresPrincipalName = '' // PostgreSQL Entra role/principal name for the MCP Web App; blank uses the final Web App name.
param isolationEnabled = true
param isolationWorkerEnabled = true
param isolationGatewayEnabled = false
param isolationGatewayArmApiVersion = '2024-05-01'
param additionalProtectedResourceIds = []

param notificationEnabled = false
param notificationSenderUserId = ''
param notificationRecipientAddresses = []

param logAnalyticsWorkspaceResourceId = ''

param userExistsAutomationAccount = false
param newAutoamtionAccountName = '' // Name of the new automation account to create if userExistsAutomationAccount is false.
param existAutomationAccountId = ''

param scanManagementGroupIds = []
param scannerRunbookName = 'ScanAzurePublicInventory'
param scannerRuntimeEnvironmentName = 'probe-powershell-7-6'
param scannerPostgresPrincipalName = ''
param enableScannerSchedule = false
param scannerScheduleStartTime = '2099-01-01T00:00:00Z'
param scannerScheduleFrequency = 'Day'
param scannerScheduleInterval = 1
