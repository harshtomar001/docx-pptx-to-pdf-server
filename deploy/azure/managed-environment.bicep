@description('Azure region for the Managed Environment and Log Analytics workspace (policy-allowed: koreacentral, indonesiacentral, japaneast, eastasia, austriaeast).')
param location string = resourceGroup().location

@description('Name of the Azure Container Apps Managed Environment.')
param managedEnvironmentName string = 'cae-pdfforge'

@description('Name of the Log Analytics workspace.')
param logAnalyticsWorkspaceName string = 'law-pdfforge'

@description('Log Analytics data retention in days (30 days minimum for PerGB2018; default 31 days).')
@minValue(30)
@maxValue(730)
param retentionInDays int = 31

@description('Daily Log Analytics ingestion cap in GB (e.g., "0.1" for 100 MB/day, "-1" for unlimited). Stops log ingestion when reached; not a hard billing cap.')
param dailyQuotaGb string = '0.1'

resource logAnalyticsWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logAnalyticsWorkspaceName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: retentionInDays
    workspaceCapping: {
      dailyQuotaGb: json(dailyQuotaGb)
    }
    publicNetworkAccessForIngestion: 'Enabled'
    publicNetworkAccessForQuery: 'Enabled'
  }
}

resource managedEnvironment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: managedEnvironmentName
  location: location
  properties: {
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
