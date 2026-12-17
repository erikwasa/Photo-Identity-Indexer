// The temporary caption Container App (ADR-0011, ADR-0013). See README.md in this folder.
// The environment, its storage mount and the registry must already exist; nothing here creates them.

type allowRule = {
  name: string
  description: string
  @description('IPv4 address range in CIDR form.')
  ipAddressRange: string
}

@description('Addresses that may call the app. Required: an app without rules accepts traffic from anyone. Never commit real addresses.')
@minLength(1)
param allowedIpRules allowRule[]

@description('0 when idle. Use 1 only during a caption burst: a running GPU replica is billed.')
@minValue(0)
@maxValue(1)
param minReplicas int = 0

param location string = 'swedencentral'
param appName string = 'pi-ollama-t4'
param environmentName string = 'pi-caption-gpu-env'
param registryName string = 'picaption937031'

var registrySecretName = '${registryName}azurecrio-${registryName}'
var modelVolumeName = 'ollama-models-volume'

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' existing = {
  name: environmentName

  resource modelStorage 'storages' existing = {
    name: 'ollamamodels'
  }
}

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}

resource captionApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  properties: {
    environmentId: environment.id
    workloadProfileName: 'gpu-t4'
    configuration: {
      activeRevisionsMode: 'Single'
      maxInactiveRevisions: 100
      secrets: [
        {
          name: registrySecretName
          value: registry.listCredentials().passwords[0].value
        }
      ]
      registries: [
        {
          server: '${registryName}.azurecr.io'
          username: registryName
          passwordSecretRef: registrySecretName
        }
      ]
      ingress: {
        external: true
        targetPort: 11434
        transport: 'auto'
        allowInsecure: false
        clientCertificateMode: 'ignore'
        stickySessions: {
          affinity: 'none'
        }
        traffic: [
          {
            latestRevision: true
            weight: 100
          }
        ]
        ipSecurityRestrictions: [
          for rule in allowedIpRules: {
            name: rule.name
            description: rule.description
            ipAddressRange: rule.ipAddressRange
            action: 'Allow'
          }
        ]
      }
    }
    template: {
      containers: [
        {
          name: appName
          image: '${registryName}.azurecr.io/pi-ollama:investigation'
          resources: {
            cpu: 8
            memory: '56Gi'
          }
          env: [
            {
              name: 'OLLAMA_MODELS'
              value: '/models'
            }
          ]
          volumeMounts: [
            {
              volumeName: modelVolumeName
              mountPath: '/models'
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: 1
      }
      volumes: [
        {
          name: modelVolumeName
          storageType: 'AzureFile'
          storageName: environment::modelStorage.name
          // The image runs as the non-root user 10001.
          mountOptions: 'uid=10001,gid=10001,dir_mode=0770,file_mode=0660,mfsymlinks,nobrl'
        }
      ]
    }
  }
}
