@description('Azure location for the sample ACA Job and supporting resources.')
param location string = resourceGroup().location

@minLength(3)
@description('Prefix used for deterministic resource names.')
param namePrefix string = 'dfaca'

@description('Public container image used by the sample job.')
param acaJobImage string = 'mcr.microsoft.com/k8se/quickstart-jobs:latest'

@description('Optional object ID for the existing orchestrator managed identity. Empty means no role assignment.')
param callerPrincipalId string = ''

var suffix = uniqueString(subscription().subscriptionId, resourceGroup().id)

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${namePrefix}-law-${suffix}'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

resource environment 'Microsoft.App/managedEnvironments@2026-01-01' = {
  name: '${namePrefix}-env-${suffix}'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
  }
}

resource job 'Microsoft.App/jobs@2026-01-01' = {
  name: '${namePrefix}-job-${suffix}'
  location: location
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Manual'
      replicaRetryLimit: 1
      replicaTimeout: 1800
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
    }
    template: {
      containers: [
        {
          name: 'worker'
          image: acaJobImage
          resources: { cpu: json('0.5'), memory: '1Gi' }
        }
      ]
    }
  }
}

resource operatorRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(callerPrincipalId)) {
  name: guid(job.id, callerPrincipalId, 'b9a307c4-5aa3-4b52-ba60-2b17c136cd7b')
  scope: job
  properties: {
    principalId: callerPrincipalId
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b9a307c4-5aa3-4b52-ba60-2b17c136cd7b')
    principalType: 'ServicePrincipal'
  }
}

output acaJobName string = job.name
output acaJobResourceId string = job.id