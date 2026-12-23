using './mg.bicep'

param managementGroupId = '' // ID of the management group to deploy the assignment to.
param roleDefinitionId = ''
param principalId = '' // Microsoft Entra object ID of the dedicated isolation worker managed identity or service principal.
param assignmentDescription = 'Grants the dedicated azmcp isolation identity access below the approved workload management group.'
