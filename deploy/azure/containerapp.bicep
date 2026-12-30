@description('Azure region for the Container App. Must match the Container Apps Environment.')
param location string = resourceGroup().location

@description('Name of the Azure Container App.')
param containerAppName string = 'pdfforge-api'

@description('Resource ID of an existing Consumption-only Azure Container Apps Managed Environment.')
param managedEnvironmentId string

@description('Immutable .NET 10 PDF Forge API image reference using a full @sha256 digest.')
param apiImage string

@description('Pinned Gotenberg 9.16.0 LibreOffice container image (immutable digest; linux/amd64).')
param gotenbergImage string = 'gotenberg/gotenberg@sha256:688e1574bc4506aef9d4b9dafbbbbdee33f5e6e8b8684e212559675f67a38467'

@description('Optional private container registry login server (leave empty for public registries).')
param registryServer string = ''

@description('Optional private container registry username.')
param registryUsername string = ''

@secure()
@description('Optional private container registry password or token (supplied at deploy time, never committed).')
param registryPassword string = ''

@description('Explicit allowed CORS origins for the web frontend (comma-separated or indexed via deploy parameters). Leave empty to disallow cross-origin browser requests.')
param corsAllowedOrigins array = []

@description('Firebase project ID used to validate JWT issuer and audience.')
param firebaseProjectId string = 'pdfstudio-e6658'

@description('Fail-closed legacy X-Device-ID compatibility toggle for existing Android clients during bounded migration. Must remain false unless explicitly approved by the owner.')
param allowLegacyDeviceIdFallback bool = false

@description('Owner-approved ISO-8601 UTC migration start timestamp ending in Z. Leave empty by default; legacy compatibility fails closed without a valid bounded window.')
param legacyFallbackStartedAtUtc string = ''

@description('Explicit ISO-8601 UTC cutoff timestamp ending in Z (e.g., 2027-02-15T00:00:00Z) after which legacy compatibility automatically expires. Leave empty by default.')
param legacyFallbackCutoffUtc string = ''

@minValue(1)
@description('Maximum authenticated Firebase UID requests per minute.')
param authenticatedPermitLimitPerMinute int = 5

@minValue(1)
@description('Maximum legacy requests per validated device ID per minute.')
param legacyDevicePermitLimitPerMinute int = 2

@minValue(1)
@description('Maximum total legacy requests per minute across all device IDs.')
param legacyGlobalPermitLimitPerMinute int = 10

@minValue(1)
@description('Maximum conversion requests per connecting IP per minute before authentication.')
param preAuthIpPermitLimitPerMinute int = 30

var useRegistry = !empty(registryServer) && !empty(registryUsername) && !empty(registryPassword)

var corsEnvVars = [
  for (origin, i) in corsAllowedOrigins: {
    name: 'Cors__AllowedOrigins__${i}'
    value: origin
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
  {
    name: 'Auth__FirebaseProjectId'
    value: firebaseProjectId
  }
  {
    name: 'Auth__AllowLegacyDeviceIdFallback'
    value: allowLegacyDeviceIdFallback ? 'true' : 'false'
  }
  {
    name: 'Auth__LegacyFallbackStartedAtUtc'
    value: legacyFallbackStartedAtUtc
  }
  {
    name: 'Auth__LegacyFallbackCutoffUtc'
    value: legacyFallbackCutoffUtc
  }
  {
    name: 'Auth__AuthenticatedPermitLimitPerMinute'
    value: '${authenticatedPermitLimitPerMinute}'
  }
  {
    name: 'Auth__LegacyDevicePermitLimitPerMinute'
    value: '${legacyDevicePermitLimitPerMinute}'
  }
  {
    name: 'Auth__LegacyGlobalPermitLimitPerMinute'
    value: '${legacyGlobalPermitLimitPerMinute}'
  }
  {
    name: 'Auth__PreAuthIpPermitLimitPerMinute'
    value: '${preAuthIpPermitLimitPerMinute}'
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
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(baseApiEnvVars, corsEnvVars)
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
