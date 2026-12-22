using './subscription.bicep'

param subscriptionId = readEnvironmentVariable('AZMCP_TEST_SUBSCRIPTION_ID')
param roleDefinitionId = readEnvironmentVariable('AZMCP_ISOLATION_ROLE_DEFINITION_ID')
param principalId = readEnvironmentVariable('AZMCP_ISOLATION_PRINCIPAL_ID')
param assignmentDescription = 'Grants the dedicated azmcp isolation identity access throughout the approved test subscription.'
