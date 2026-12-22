targetScope = 'subscription'

@description('Subscription ID that this assignment template must be deployed to.')
@minLength(36)
@maxLength(36)
param subscriptionId string

@description('Full resource ID of the custom azmcp App Service isolation role definition.')
@minLength(1)
param roleDefinitionId string

@description('Microsoft Entra object ID of the dedicated isolation worker managed identity or service principal.')
@minLength(36)
@maxLength(36)
param principalId string

@description('Description recorded on the role assignment.')
param assignmentDescription string = 'Grants the dedicated azmcp isolation identity access throughout this subscription.'

var validatedSubscriptionId = toLower(subscription().subscriptionId) == toLower(subscriptionId)
  ? subscription().id
  : fail('The subscriptionId parameter does not match the subscription targeted by this deployment.')

resource appServiceIsolationAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(validatedSubscriptionId, principalId, roleDefinitionId)
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: roleDefinitionId
    description: assignmentDescription
  }
}

output roleAssignmentId string = appServiceIsolationAssignment.id
output assignmentScope string = validatedSubscriptionId
