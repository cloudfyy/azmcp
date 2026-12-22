using './main.bicep'

param managementGroupId = readEnvironmentVariable('AZMCP_WORKLOADS_MANAGEMENT_GROUP_ID')
param roleDefinitionId = readEnvironmentVariable('AZMCP_ISOLATION_ROLE_DEFINITION_ID')
param principalId = readEnvironmentVariable('AZMCP_ISOLATION_PRINCIPAL_ID')
param assignmentDescription = 'Grants the dedicated azmcp isolation identity access below the approved workload management group.'
