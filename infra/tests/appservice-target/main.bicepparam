using './main.bicep'

param location = 'chinanorth3'
param workloadName = 'isolationlab'
param planSku = 'B1'
param netFrameworkVersion = 'v10.0'
param healthCheckPath = ''
param logAnalyticsWorkspaceResourceId = ''
