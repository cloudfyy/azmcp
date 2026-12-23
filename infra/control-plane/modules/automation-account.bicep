targetScope = 'resourceGroup'

param location string
param automationAccountName string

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

output accountName string = account.name
output accountResourceId string = account.id
output identityPrincipalId string = account.identity.principalId
