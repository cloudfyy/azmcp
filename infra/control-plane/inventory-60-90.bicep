targetScope = 'resourceGroup'

// Use a separate incremental deployment in the existing control-plane resource group.
// What-if each switch separately. Do not run alongside another App Settings update.
// Before scheduling, verify the published Runbook can write a complete generation
// with the approved scope and that no other enabled binding will duplicate the run.

@minLength(1)
param webAppName string
param updateInventoryAge bool = false

@minValue(1)
param inventoryMaxAgeMinutes int = 90

param deployHourlySchedule bool = false
param automationAccountName string = ''

@minLength(1)
param runbookName string = 'ScanAzurePublicInventory'

@minLength(1)
param scheduleName string = 'azmcp-inventory-hourly'

@description('Future UTC start time for the first hourly run.')
param scheduleStartTime string = ''

@description('Approved non-root management group IDs.')
param managementGroupIds array = []

@description('Existing PostgreSQL principal of the Automation managed identity.')
param scannerIdentityName string = ''

resource webApp 'Microsoft.Web/sites@2024-11-01' existing = {
  name: webAppName
}

resource automation 'Microsoft.Automation/automationAccounts@2024-10-23' existing = {
  // Keep ARM resource IDs valid even when scheduling is omitted.
  name: empty(automationAccountName) ? 'azmcp-scheduling-not-requested' : automationAccountName
}

resource runbook 'Microsoft.Automation/automationAccounts/runbooks@2024-10-23' existing = {
  parent: automation
  name: runbookName
}

var needsAppSettings = updateInventoryAge || deployHourlySchedule
var currentSettings = needsAppSettings ? list('${webApp.id}/config/appsettings', '2023-12-01').properties : {}
var verifiedSettings = !needsAppSettings ? {} : (currentSettings.?Mcp__Resource ?? '') != 'https://${webApp.properties.defaultHostName}/mcp'
  ? fail('The existing Web App settings do not identify this MCP endpoint.')
  : currentSettings

// The provider replaces this dictionary. Read it at deployment time and change one key.
resource appSettings 'Microsoft.Web/sites/config@2024-11-01' = if (updateInventoryAge) {
  parent: webApp
  name: 'appsettings'
  properties: !updateInventoryAge ? {} : !contains(verifiedSettings, 'Isolation__MaxInventoryAgeMinutes')
    ? fail('The existing MCP Web App has no inventory age setting to update.')
    : union(verifiedSettings, {
        Isolation__MaxInventoryAgeMinutes: string(inventoryMaxAgeMinutes)
      })
}

var groups = map(managementGroupIds, id => trim(id))
var postgresHost = verifiedSettings.?Isolation__PostgresHost ?? ''
var postgresDatabase = verifiedSettings.?Isolation__PostgresDatabase ?? ''
var hasScanner = !empty(automationAccountName) && !empty(runbookName) && !empty(scheduleName) && !empty(scannerIdentityName)
var hasDatabase = !empty(postgresHost) && !empty(postgresDatabase)
var hasApprovedGroups = !empty(groups) && !contains(groups, '') && !contains(map(groups, id => toLower(id)), toLower(subscription().tenantId))
var hasScheduleInputs = hasScanner && hasDatabase && hasApprovedGroups && !empty(scheduleStartTime)

resource schedule 'Microsoft.Automation/automationAccounts/schedules@2024-10-23' = if (deployHourlySchedule) {
  parent: automation
  name: scheduleName
  properties: {
    description: 'Publishes a complete Azure public inventory generation every hour.'
    startTime: !deployHourlySchedule ? '' : !hasScheduleInputs
      ? fail('Hourly scheduling requires an existing scanner, a UTC start time, an inventory database, and approved non-root management groups.')
      : runbook.properties.state != 'Published' ? fail('Publish and validate the existing inventory Runbook before scheduling it.') : scheduleStartTime
    frequency: 'Hour'
    interval: 1
    timeZone: 'Etc/UTC'
  }
}

// Keep this identity stable; recheck existing bindings before a scheduling deployment.
resource jobSchedule 'Microsoft.Automation/automationAccounts/jobSchedules@2024-10-23' = if (deployHourlySchedule) {
  parent: automation
  name: guid(toLower(automation.id), toLower(runbookName), toLower(scheduleName))
  properties: {
    runbook: {
      name: runbook.name
    }
    schedule: {
      name: schedule.name
    }
    parameters: {
      ManagementGroupIds: join(groups, ',')
      PostgresHost: postgresHost
      PostgresDatabase: postgresDatabase
      IdentityName: scannerIdentityName
    }
  }
}