@description('Azure region for the Managed Environment (policy-allowed: koreacentral, indonesiacentral, japaneast, eastasia, austriaeast).')
param location string = resourceGroup().location

@description('Name of the Azure Container Apps Standard Workload Profiles Managed Environment.')
param managedEnvironmentName string = 'cae-pdfforge-std'

@description('Name of the existing Log Analytics workspace in the same resource group.')
param logAnalyticsWorkspaceName string = 'law-pdfforge'

resource logAnalyticsWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource managedEnvironment 'Microsoft.App/managedEnvironments@2026-07-01' = {
  name: managedEnvironmentName
  location: location
  properties: {
    environmentMode: 'WorkloadProfiles'
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalyticsWorkspace.properties.customerId
        sharedKey: logAnalyticsWorkspace.listKeys().primarySharedKey
      }
    }
    zoneRedundant: false
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

output managedEnvironmentId string = managedEnvironment.id
output managedEnvironmentName string = managedEnvironment.name
output workspaceId string = logAnalyticsWorkspace.id
output workspaceName string = logAnalyticsWorkspace.name
