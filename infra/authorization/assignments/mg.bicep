targetScope = 'managementGroup'

@description('Management group ID that this assignment template must be deployed to.')
param managementGroupId string = ''

@description('Full resource ID of the custom azmcp isolation role definition.')
param roleDefinitionId string = ''

@description('Microsoft Entra object ID of the dedicated isolation worker managed identity or service principal.')
param principalId string = ''

@description('Description recorded on the role assignment.')
param assignmentDescription string = 'Grants the dedicated azmcp isolation identity access below this management group.'

var validatedManagementGroupId = empty(managementGroupId)
  ? fail('managementGroupId must not be empty.')
  : toLower(managementGroup().name) == toLower(managementGroupId)
      ? toLower(managementGroup().name) == toLower(tenant().tenantId)
          ? fail('Tenant Root assignment is prohibited. Deploy this template to a dedicated workload management group.')
          : managementGroup().id
      : fail('The managementGroupId parameter does not match the management group targeted by this deployment.')
var validatedRoleDefinitionId = !empty(roleDefinitionId)
  ? roleDefinitionId
  : fail('roleDefinitionId must not be empty.')
var validatedPrincipalId = empty(principalId)
  ? fail('principalId must not be empty.')
  : length(principalId) == 36 ? principalId : fail('principalId must be a 36-character Microsoft Entra object ID.')

resource isolationAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(validatedManagementGroupId, validatedPrincipalId, validatedRoleDefinitionId)
  properties: {
    principalId: validatedPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: validatedRoleDefinitionId
    description: assignmentDescription
  }
}

output roleAssignmentId string = isolationAssignment.id
output assignmentScope string = validatedManagementGroupId
