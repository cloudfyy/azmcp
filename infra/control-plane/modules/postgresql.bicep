targetScope = 'resourceGroup'

@description('Azure China region for the PostgreSQL Flexible Server.')
param location string

@description('PostgreSQL Flexible Server name managed by the unified control plane.')
param serverName string

@description('PostgreSQL major version.')
@allowed([
  '16'
])
param postgresqlVersion string

@description('Burstable compute SKU.')
@allowed([
  'Standard_B1ms'
  'Standard_B2s'
])
param skuName string

@description('Availability zone for the primary server.')
@allowed([
  '1'
  '2'
  '3'
])
param availabilityZone string

@description('Premium SSD storage capacity in GB.')
@minValue(32)
@maxValue(65536)
param storageSizeGb int

@description('Premium storage provisioned IOPS.')
@minValue(120)
@maxValue(80000)
param storageIops int

@description('Premium storage performance tier.')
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
param storageTier string

@description('Number of backup retention days.')
@minValue(7)
@maxValue(35)
param backupRetentionDays int

@description('Microsoft Entra tenant ID for PostgreSQL authentication.')
param entraTenantId string

@description('Microsoft Entra administrator object ID.')
param entraAdministratorObjectId string

@description('Microsoft Entra administrator principal name.')
param entraAdministratorPrincipalName string

@description('Microsoft Entra administrator principal type.')
@allowed([
  'User'
  'Group'
  'ServicePrincipal'
])
param entraAdministratorPrincipalType string

@description('User database used by the control plane.')
param databaseName string

@description('Custom client firewall rule name.')
param clientFirewallRuleName string

@description('Start address of the approved client firewall range.')
param clientFirewallStartAddress string

@description('End address of the approved client firewall range.')
param clientFirewallEndAddress string

resource postgresServer 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: serverName
  location: location
  sku: {
    name: skuName
    tier: 'Burstable'
  }
  properties: {
    version: postgresqlVersion
    availabilityZone: availabilityZone
    authConfig: {
      activeDirectoryAuth: 'Enabled'
      passwordAuth: 'Disabled'
      tenantId: entraTenantId
    }
    backup: {
      backupRetentionDays: backupRetentionDays
      geoRedundantBackup: 'Disabled'
    }
    dataEncryption: {
      type: 'SystemManaged'
    }
    highAvailability: {
      mode: 'Disabled'
    }
    maintenanceWindow: {
      customWindow: 'Disabled'
      dayOfWeek: 0
      startHour: 0
      startMinute: 0
    }
    network: {
      publicNetworkAccess: 'Enabled'
    }
    storage: {
      autoGrow: 'Disabled'
      iops: storageIops
      storageSizeGB: storageSizeGb
      tier: storageTier
      type: 'Premium_LRS'
    }
  }
  tags: {
    managedBy: 'bicep'
    purpose: 'postgresql-automation-test'
  }
}

resource entraAdministrator 'Microsoft.DBforPostgreSQL/flexibleServers/administrators@2024-08-01' = {
  parent: postgresServer
  name: entraAdministratorObjectId
  properties: {
    principalName: entraAdministratorPrincipalName
    principalType: entraAdministratorPrincipalType
    tenantId: entraTenantId
  }
}

resource inventoryDatabase 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgresServer
  name: databaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

resource allowAzureServices 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: postgresServer
  name: 'allow-azure-services'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

resource clientFirewallRule 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: postgresServer
  name: clientFirewallRuleName
  properties: {
    startIpAddress: clientFirewallStartAddress
    endIpAddress: clientFirewallEndAddress
  }
}

output serverName string = postgresServer.name
output serverResourceId string = postgresServer.id
output fullyQualifiedDomainName string = postgresServer.properties.fullyQualifiedDomainName
output databaseName string = inventoryDatabase.name
output databaseResourceId string = inventoryDatabase.id
output entraAdministratorObjectId string = entraAdministrator.properties.objectId
