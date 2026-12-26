targetScope = 'resourceGroup'

@description('Subscription ID that owns the targeted resource group.')
@minLength(36)
@maxLength(36)
param subscriptionId string

@description('Exact resource group name that this assignment template must target.')
@minLength(1)
param resourceGroupName string

@description('Full resource ID of the Application Gateway isolation role definition.')
@minLength(1)
param roleDefinitionId string

@description('Microsoft Entra object ID of the dedicated isolation worker managed identity or service principal.')
@minLength(36)
@maxLength(36)
param principalId string

var validSubscription = toLower(subscription().subscriptionId) == toLower(subscriptionId)
var validResourceGroup = resourceGroup().name == resourceGroupName
var validatedScope = validSubscription && validResourceGroup ? resourceGroup().id : fail('The subscriptionId or resourceGroupName parameter does not match the deployment scope.')

resource isolationAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(validatedScope, principalId, roleDefinitionId)
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: roleDefinitionId
    description: 'Grants Application Gateway isolation permission only inside this disposable lab resource group.'
  }
}

output roleAssignmentId string = isolationAssignment.id
output assignmentScope string = validatedScope
