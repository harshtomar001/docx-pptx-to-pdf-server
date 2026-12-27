@description('Azure region for the Container App. Must match the Container Apps Environment.')
param location string = resourceGroup().location

@description('Name of the Azure Container App.')
param containerAppName string = 'pdfforge-api'

@description('Resource ID of an existing Consumption-only Azure Container Apps Managed Environment.')
param managedEnvironmentId string

@description('Container image for the .NET 10 PDF Forge API (e.g., ghcr.io/<org>/pdfforge-api:<tag> or <acr>.azurecr.io/pdfforge-api:<tag>).')
param apiImage string

@description('Pinned Gotenberg LibreOffice container image.')
param gotenbergImage string = 'gotenberg/gotenberg:9-libreoffice'

@description('Optional private container registry login server (leave empty for public registries).')
param registryServer string = ''

@description('Optional private container registry username.')
param registryUsername string = ''

@secure()
@description('Optional private container registry password or token (supplied at deploy time, never committed).')
param registryPassword string = ''

@description('Explicit allowed CORS origins for the web frontend (comma-separated or indexed via deploy parameters). Leave empty to disallow cross-origin browser requests.')
param corsAllowedOrigins array = []

@description('Optional comma-separated or indexed trusted proxy CIDR networks for ForwardedHeaders (e.g., ACA VNet ingress subnet).')
param forwardedHeadersKnownNetworks array = []

var useRegistry = !empty(registryServer) && !empty(registryUsername) && !empty(registryPassword)

var corsEnvVars = [
  for (origin, i) in corsAllowedOrigins: {
    name: 'Cors__AllowedOrigins__${i}'
    value: origin
  }
]

var forwardedNetworkEnvVars = [
  for (cidr, i) in forwardedHeadersKnownNetworks: {
    name: 'ForwardedHeaders__KnownNetworks__${i}'
    value: cidr
  }
]

var baseApiEnvVars = [
  {
    name: 'ASPNETCORE_ENVIRONMENT'
    value: 'Production'
  }
  {
    name: 'ASPNETCORE_HTTP_PORTS'
    value: '8080'
  }
  {
    name: 'Gotenberg__BaseUrl'
    value: 'http://localhost:3000'
  }
  {
    name: 'UploadLimits__MaxFileSizeBytes'
    value: '136314880'
  }
  {
    name: 'UploadLimits__MaxRequestBodySizeBytes'
    value: '138412032'
  }
  {
    name: 'ConversionTimeout__RequestDeadlineSeconds'
    value: '180'
  }
]

resource containerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: containerAppName
  location: location
  properties: {
    managedEnvironmentId: managedEnvironmentId
    configuration: {
      activeRevisionsMode: 'Single'
      secrets: useRegistry
        ? [
            {
              name: 'registry-password'
              value: registryPassword
            }
          ]
        : []
      registries: useRegistry
        ? [
            {
              server: registryServer
              username: registryUsername
              passwordSecretRef: 'registry-password'
            }
          ]
        : []
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [
          {
            latestRevision: true
            weight: 100
          }
        ]
      }
    }
    template: {
      terminationGracePeriodSeconds: 30
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(baseApiEnvVars, corsEnvVars, forwardedNetworkEnvVars)
          probes: [
            {
              type: 'Startup'
              httpGet: {
                path: '/health'
                port: 8080
                scheme: 'HTTP'
              }
              initialDelaySeconds: 2
              periodSeconds: 2
              timeoutSeconds: 2
              failureThreshold: 15
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/ready'
                port: 8080
                scheme: 'HTTP'
              }
              initialDelaySeconds: 5
              periodSeconds: 5
              timeoutSeconds: 4
              failureThreshold: 3
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/health'
                port: 8080
                scheme: 'HTTP'
              }
              initialDelaySeconds: 10
              periodSeconds: 15
              timeoutSeconds: 3
              failureThreshold: 3
            }
          ]
        }
        {
          name: 'gotenberg'
          image: gotenbergImage
          resources: {
            cpu: json('1.5')
            memory: '3Gi'
          }
          probes: [
            {
              type: 'Startup'
              httpGet: {
                path: '/health'
                port: 3000
                scheme: 'HTTP'
              }
              initialDelaySeconds: 3
              periodSeconds: 3
              timeoutSeconds: 3
              failureThreshold: 20
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health'
                port: 3000
                scheme: 'HTTP'
              }
              initialDelaySeconds: 5
              periodSeconds: 5
              timeoutSeconds: 3
              failureThreshold: 3
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/health'
                port: 3000
                scheme: 'HTTP'
              }
              initialDelaySeconds: 15
              periodSeconds: 15
              timeoutSeconds: 3
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 1
        rules: [
          {
            name: 'http-concurrency'
            http: {
              metadata: {
                concurrentRequests: '10'
              }
            }
          }
        ]
      }
    }
  }
}

output fqdn string = containerApp.properties.configuration.ingress.fqdn
