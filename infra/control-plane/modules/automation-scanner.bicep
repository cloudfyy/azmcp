targetScope = 'resourceGroup'

param location string
param automationAccountName string
param runbookName string
param runtimeEnvironmentName string
param subscriptionIds array
param postgresHost string
param postgresDatabase string
param identityName string
param enableSchedule bool
param scheduleStartTime string
param scheduleFrequency string
param scheduleInterval int

resource account 'Microsoft.Automation/automationAccounts@2024-10-23' = {
  name: automationAccountName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    disableLocalAuth: true
    publicNetworkAccess: false
    sku: {
      name: 'Basic'
    }
  }
  tags: {
    purpose: 'postgresql-automation-test'
  }
}

resource runtime 'Microsoft.Automation/automationAccounts/runtimeEnvironments@2024-10-23' = {
  parent: account
  name: runtimeEnvironmentName
  location: location
  properties: {
    defaultPackages: {}
    runtime: {
      language: 'PowerShell'
      version: '7.6'
    }
  }
}

resource runbook 'Microsoft.Automation/automationAccounts/runbooks@2024-10-23' = {
  parent: account
  name: runbookName
  location: location
  properties: {
    runbookType: 'PowerShell'
    runtimeEnvironment: runtime.name
    logProgress: false
    logVerbose: false
    draft: {}
  }
}

resource schedule 'Microsoft.Automation/automationAccounts/schedules@2024-10-23' = if (enableSchedule) {
  parent: account
  name: '${runbookName}-schedule'
  properties: {
    description: 'Publishes a complete Azure public inventory generation.'
    startTime: scheduleStartTime
    interval: scheduleInterval
    frequency: scheduleFrequency
    timeZone: 'Etc/UTC'
  }
}

resource jobSchedule 'Microsoft.Automation/automationAccounts/jobSchedules@2024-10-23' = if (enableSchedule) {
  parent: account
  name: guid(account.id, runbookName, scheduleStartTime)
  properties: {
    runbook: {
      name: runbook.name
    }
    schedule: {
      name: schedule.name
    }
    parameters: {
      SubscriptionIds: join(subscriptionIds, ',')
      PostgresHost: postgresHost
      PostgresDatabase: postgresDatabase
      IdentityName: identityName
    }
  }
}

output identityPrincipalId string = account.identity.principalId
output accountName string = account.name
output accountResourceId string = account.id
output scheduleName string = enableSchedule ? schedule.name : ''
