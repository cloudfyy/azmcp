using './main.bicep'

param location = 'chinanorth3'
param workloadName = 'isolationlab'
param planSku = 'B1'
param functionsWorkerRuntime = 'dotnet-isolated'
param netFrameworkVersion = 'v8.0'
param healthCheckPath = ''
param logAnalyticsWorkspaceResourceId = ''
