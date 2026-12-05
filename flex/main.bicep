// The Flex Consumption trial (2026-12): the same Functions app on a Flex Consumption plan, beside
// the container app Aspire deploys, to measure what Ancela's replies cost in time and money when
// the app scales to zero. Aspire can't deploy Functions to Flex (it deploys them as Container
// Apps, and Flex takes a zip, not an image), so this file and deploy.sh are its deploy path.
//
// It creates nothing Aspire already has: it uses the resources and the managed identity the
// AppHost made (with that identity's roles on storage, Service Bus, Cosmos and the Key Vault),
// and reads every secret from the vault. See flex/README.md.

@description('ANCELA_RESOURCE_PREFIX: the prefix the AppHost named the resources with.')
param prefix string

@description('Queue functions start disabled, so this app takes no messages until the cutover.')
param queueFunctionsEnabled bool = false

param location string = resourceGroup().location

var prefixNoHyphens = replace(prefix, '-', '')
var appName = '${prefix}-flex'

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${prefix}-identity-functionapp'
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: '${prefixNoHyphens}storage'
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

// Where Flex keeps the deployed zip. The identity's Storage Blob Data Contributor role on the
// account (from the AppHost) covers it.
resource deployments 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'flex-deployments'
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' existing = {
  name: '${prefix}-cosmos'
}

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: '${prefix}-servicebus'
}

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: '${prefix}-keyvault'
}

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: '${prefix}-law'
}

// Each environment variable and its secret in the vault: the `settings` list in AppHost.cs, plus
// the OpenAI key. Keep the two lists together.
var secrets = [
  { variable: 'TWILIO_PHONE_NUMBER', name: 'twilio-phone-number' }
  { variable: 'OWNER_PHONE_NUMBER', name: 'owner-phone-number' }
  { variable: 'TWILIO_ACCOUNT_SID', name: 'twilio-account-sid' }
  { variable: 'TWILIO_AUTH_TOKEN', name: 'twilio-auth-token' }
  { variable: 'ICLOUD_USERNAME', name: 'icloud-username' }
  { variable: 'ICLOUD_APP_PASSWORD', name: 'icloud-app-password' }
  { variable: 'ICLOUD_FROM_ADDRESS', name: 'icloud-from-address' }
  { variable: 'YNAB_ACCESS_TOKEN', name: 'ynab-access-token' }
  { variable: 'TAVILY_API_KEY', name: 'tavily-api-key' }
  { variable: 'UNIFI_API_KEY', name: 'unifi-api-key' }
  { variable: 'REMARKABLE_DEVICE_TOKEN', name: 'remarkable-device-token' }
  { variable: 'GOOGLE_HEALTH_CLIENT_ID', name: 'google-health-client-id' }
  { variable: 'GOOGLE_HEALTH_CLIENT_SECRET', name: 'google-health-client-secret' }
  { variable: 'GOOGLE_HEALTH_REFRESH_TOKEN', name: 'google-health-refresh-token' }
  { variable: 'OWNER_TOTP_SECRET', name: 'owner-totp-secret' }
  { variable: 'Aspire__OpenAI__Key', name: 'openai-api-key' }
]

var queueFunctions = [
  'ChatQueueProcessor'
  'ReminderQueueProcessor'
  'StandingRuleQueueProcessor'
  'ScheduledTaskQueueProcessor'
]

var blobEndpoint = storage.properties.primaryEndpoints.blob
var serviceBusNamespace = '${serviceBus.name}.servicebus.windows.net'

// The same connections the AppHost gives the container app, all signed in with the identity.
var connectionSettings = [
  { name: 'AzureWebJobsStorage__accountName', value: storage.name }
  { name: 'AzureWebJobsStorage__credential', value: 'managedidentity' }
  { name: 'AzureWebJobsStorage__clientId', value: identity.properties.clientId }
  { name: 'blobs__blobServiceUri', value: blobEndpoint }
  { name: 'Aspire__Azure__Storage__Blobs__blobs__ServiceUri', value: blobEndpoint }
  { name: 'cosmos__accountEndpoint', value: cosmos.properties.documentEndpoint }
  { name: 'Aspire__Microsoft__Azure__Cosmos__cosmos__AccountEndpoint', value: cosmos.properties.documentEndpoint }
  { name: 'servicebus__fullyQualifiedNamespace', value: serviceBusNamespace }
  { name: 'servicebus__credential', value: 'managedidentity' }
  { name: 'servicebus__clientId', value: identity.properties.clientId }
  { name: 'Aspire__Azure__Messaging__ServiceBus__servicebus__FullyQualifiedNamespace', value: serviceBusNamespace }
  { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId }
  { name: 'AZURE_TOKEN_CREDENTIALS', value: 'ManagedIdentityCredential' }
  // The URL Twilio signs, set on the number by cutover.sh: rebuilt from the forwarded headers, as
  // the container app does, it didn't match on Flex (IncomingSms).
  { name: 'TWILIO_WEBHOOK_URL', value: 'https://${appName}.azurewebsites.net/api/IncomingSms' }
]

var secretSettings = [for secret in secrets: {
  name: secret.variable
  value: '@Microsoft.KeyVault(VaultName=${vault.name};SecretName=${secret.name})'
}]

var disabledSettings = [for function in queueFunctions: {
  name: 'AzureWebJobs.${function}.Disabled'
  value: queueFunctionsEnabled ? 'false' : 'true'
}]

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${prefix}-flex-plan'
  location: location
  kind: 'functionapp'
  sku: {
    tier: 'FlexConsumption'
    name: 'FC1'
  }
  properties: {
    reserved: true
  }
}

resource app 'Microsoft.Web/sites@2024-04-01' = {
  name: appName
  location: location
  kind: 'functionapp,linux'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identity.id}': {}
    }
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    keyVaultReferenceIdentity: identity.id
    siteConfig: {
      minTlsVersion: '1.2'
      appSettings: concat(connectionSettings, secretSettings, disabledSettings)
    }
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: '${blobEndpoint}${deployments.name}'
          authentication: {
            type: 'UserAssignedIdentity'
            userAssignedIdentityResourceId: identity.id
          }
        }
      }
      scaleAndConcurrency: {
        // One instance, as the container app's one replica: with host.json's
        // maxConcurrentCalls 1, that is what makes one message at a time mean overall.
        maximumInstanceCount: 1
        instanceMemoryMB: 2048
      }
      runtime: {
        name: 'dotnet-isolated'
        version: '10.0'
      }
    }
  }
}

// Deploys sign in with Entra (deploy.sh uses az login); no publishing passwords.
resource ftpCredentials 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: app
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource scmCredentials 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: app
  name: 'scm'
  properties: {
    allow: false
  }
}

// The app's logs go to the workspace the container app's console logs go to. No Application
// Insights: it would record each outgoing request's URL, and some are built from what a tool read
// (LoggingDefaults keeps HttpClient at Warning for the same reason).
resource logs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  scope: app
  name: 'logs-to-workspace'
  properties: {
    workspaceId: workspace.id
    logs: [
      {
        category: 'FunctionAppLogs'
        enabled: true
      }
    ]
  }
}

output appName string = app.name
output webhookUrl string = 'https://${app.properties.defaultHostName}/api/IncomingSms'
