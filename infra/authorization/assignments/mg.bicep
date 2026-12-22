targetScope = 'managementGroup'

@description('Management group ID that this assignment template must be deployed to.')
@minLength(1)
param managementGroupId string

@description('Full resource ID of the custom azmcp isolation role definition.')
@minLength(1)
param roleDefinitionId string

@description('Microsoft Entra object ID of the dedicated isolation worker managed identity or service principal.')
@minLength(36)
@maxLength(36)
param principalId string

@description('Description recorded on the role assignment.')
param assignmentDescription string = 'Grants the dedicated azmcp isolation identity access below this management group.'

var validatedManagementGroupId = toLower(managementGroup().name) == toLower(managementGroupId)
  ? toLower(managementGroup().name) == toLower(tenant().tenantId)
      ? fail('Tenant Root assignment is prohibited. Deploy this template to a dedicated workload management group.')
      : managementGroup().id
  : fail('The managementGroupId parameter does not match the management group targeted by this deployment.')

resource isolationAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(validatedManagementGroupId, principalId, roleDefinitionId)
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: roleDefinitionId
    description: assignmentDescription
  }
}

output roleAssignmentId string = isolationAssignment.id
output assignmentScope string = validatedManagementGroupId
