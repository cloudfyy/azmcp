targetScope = 'subscription'

@description('Name of the existing resource group that contains the isolated Automation Account.')
param resourceGroupName string

@description('Name of the existing isolated Automation Account.')
param automationAccountName string

@description('Azure region of the existing Automation Account.')
param location string = 'chinanorth3'

@description('Subscription IDs that the scanner may read. A Reader assignment is created in each subscription.')
@minLength(1)
param scanSubscriptionIds array

@description('Name of the scanner Runbook.')
param runbookName string = 'ScanAzurePublicInventory'

@description('Name of the existing PowerShell 7.6 runtime environment.')
param runtimeEnvironmentName string = 'probe-powershell-7-6'

@description('PostgreSQL Flexible Server host name.')
param postgresHost string

@description('PostgreSQL database name.')
param postgresDatabase string = 'inventory'

@description('PostgreSQL principal name created for the Automation identity.')
param identityName string

@description('Whether to create and enable the scan schedule. Keep false until the Runbook is published and tested.')
param enableSchedule bool = false

@description('UTC schedule start time. It must be in the future when enableSchedule is true.')
param scheduleStartTime string = '2099-01-01T00:00:00Z'

@allowed([
  'Hour'
  'Day'
  'Week'
  'Month'
])
@description('Automation schedule frequency.')
param scheduleFrequency string = 'Day'

@minValue(1)
@maxValue(744)
@description('Automation schedule interval.')
param scheduleInterval int = 1

resource inventoryGroup 'Microsoft.Resources/resourceGroups@2022-09-01' existing = {
  name: resourceGroupName
}

module scanner './modules/automation-scanner.bicep' = {
  name: 'inventory-scanner'
  scope: inventoryGroup
  params: {
    location: location
    automationAccountName: automationAccountName
    runbookName: runbookName
    runtimeEnvironmentName: runtimeEnvironmentName
    subscriptionIds: scanSubscriptionIds
    postgresHost: postgresHost
    postgresDatabase: postgresDatabase
    identityName: identityName
    enableSchedule: enableSchedule
    scheduleStartTime: scheduleStartTime
    scheduleFrequency: scheduleFrequency
    scheduleInterval: scheduleInterval
  }
}

module readerAssignments './modules/subscription-reader.bicep' = [
  for subscriptionId in scanSubscriptionIds: {
    name: 'inventory-reader-${uniqueString(subscriptionId, automationAccountName)}'
    scope: subscription(subscriptionId)
    params: {
      principalId: scanner.outputs.identityPrincipalId
      principalType: 'ServicePrincipal'
    }
  }
]

output automationAccountName string = automationAccountName
output runbookName string = runbookName
output identityPrincipalId string = scanner.outputs.identityPrincipalId
output scheduleName string = scanner.outputs.scheduleName
