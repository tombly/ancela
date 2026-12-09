// Every Azure resource Ancela runs on, in one resource group: the Functions app on a Flex
// Consumption plan, the managed identity it signs in with, and what it uses (storage, Service Bus
// and its queues, Cosmos, the Key Vault, and the Log Analytics workspace its logs go to).
// deploy.sh deploys it, then the code as a zip. Run locally, the AppHost stands in emulators for
// all of it instead.
//
// Aspire deployed Ancela as a container app until 2026-12-06; Aspire can't deploy Functions to
// Flex (it deploys them as Container Apps, and Flex takes a zip). This file keeps the names,
// properties and role assignment ids Aspire gave the resources it made, so it deploys over them
// unchanged. Cosmos' database and containers are configure_cosmos.sh's.

@description('ANCELA_RESOURCE_PREFIX: every resource is named with it.')
param prefix string

@description('Who deploys (the owner): made a Key Vault Secrets Officer, which is how a secret is set (set_vault_secrets.sh).')
param deployerPrincipalId string

param location string = resourceGroup().location

var prefixNoHyphens = replace(prefix, '-', '')
// The app's name is from the Flex trial (2026-12), when it ran beside the container app.
var appName = '${prefix}-flex'

// Key Vault Secrets Officer.
var secretsOfficer = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7')

// The app's identity, which every connection and Key Vault reference signs in with.
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' = {
  name: '${prefix}-identity-functionapp'
  location: location
}

resource storage 'Microsoft.Storage/storageAccounts@2024-01-01' = {
  name: '${prefixNoHyphens}storage'
  kind: 'StorageV2'
  location: location
  sku: {
    name: 'Standard_GRS'
  }
  properties: {
    accessTier: 'Hot'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    isHnsEnabled: false
    minimumTlsVersion: 'TLS1_2'
    networkAcls: {
      defaultAction: 'Allow'
    }
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2024-01-01' = {
  parent: storage
  name: 'default'
}

// Where Flex keeps the deployed zip.
resource deployments 'Microsoft.Storage/storageAccounts/blobServices/containers@2024-01-01' = {
  parent: blobService
  name: 'flex-deployments'
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-08-15' = {
  name: '${prefix}-cosmos'
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    locations: [
      {
        locationName: location
        failoverPriority: 0
      }
    ]
    capabilities: [
      {
        name: 'EnableServerless'
      }
    ]
    consistencyPolicy: {
      defaultConsistencyLevel: 'Session'
    }
    databaseAccountOfferType: 'Standard'
    disableLocalAuth: true
    enableAutomaticFailover: true
  }
}

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: '${prefix}-servicebus'
  location: location
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    publicNetworkAccess: 'Enabled'
  }
}

resource queues 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = [for queue in [
  'chat-messages'
  'reminders'
  'standing-rules'
  'scheduled-tasks'
]: {
  parent: serviceBus
  name: queue
}]

// The one place the app's secrets live in Azure (set_vault_secrets.sh puts them there).
resource vault 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: '${prefix}-keyvault'
  location: location
  properties: {
    tenantId: tenant().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
  }
}

resource vaultDeployerRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, deployerPrincipalId, secretsOfficer)
  scope: vault
  properties: {
    principalId: deployerPrincipalId
    roleDefinitionId: secretsOfficer
    principalType: 'User'
  }
}

// The identity's roles: in a module, since a role assignment's id is made from the principal id,
// which is known only once the identity exists.
module identityRoles 'identity-roles.bicep' = {
  name: 'identity-roles'
  params: {
    principalId: identity.properties.principalId
    storageName: storage.name
    cosmosName: cosmos.name
    serviceBusName: serviceBus.name
    vaultName: vault.name
  }
}

resource workspace 'Microsoft.OperationalInsights/workspaces@2025-02-01' = {
  name: '${prefix}-law'
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    // Logs are billed by the gigabyte, so a flood of forged webhook calls (refused, but each
    // logged) would cost by the day without a cap: about 4 KB a call, 35 GB a day at 100 calls a
    // second (2026-12-06). Ancela logs 3-4 MB a day; past the cap, logging stops until the next
    // day (UTC).
    workspaceCapping: {
      dailyQuotaGb: json('0.5')
    }
  }
}

// Each environment variable and its secret in the vault: the `settings` list in AppHost.cs, plus
// the OpenAI key, which Aspire.OpenAI reads from Aspire:OpenAI:Key when the connection string has
// none. Keep the two lists together.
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

var blobEndpoint = storage.properties.primaryEndpoints.blob
var serviceBusNamespace = '${serviceBus.name}.servicebus.windows.net'

// The connections the AppHost makes locally, all signed in with the identity.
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
  // The URL Twilio signs, the one its number is set to call: Flex rebuilt a different one from
  // the forwarded headers, so every signature failed (IncomingSms).
  { name: 'TWILIO_WEBHOOK_URL', value: 'https://${appName}.azurewebsites.net/api/IncomingSms' }
]

var secretSettings = [for secret in secrets: {
  name: secret.variable
  value: '@Microsoft.KeyVault(VaultName=${vault.name};SecretName=${secret.name})'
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
      // Nothing deploys over FTP, and with basic publishing off it couldn't sign in anyway.
      ftpsState: 'Disabled'
      appSettings: concat(connectionSettings, secretSettings)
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
        // One instance: with host.json's maxConcurrentCalls 1, that is what makes one message at
        // a time mean overall (ChatQueueProcessor), and the out-of-credit breaker in
        // ModelAvailability is in memory on the same assumption. No always-ready instance: a
        // text after a quiet spell waits for a cold start (about 15 s, two hosts in turn: the
        // webhook's, then the queue's), which the owner found fine (2026-12-06).
        maximumInstanceCount: 1
        instanceMemoryMB: 2048
      }
      runtime: {
        name: 'dotnet-isolated'
        version: '10.0'
      }
    }
  }
  dependsOn: [
    identityRoles
  ]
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

// The app's logs go to the workspace. No Application Insights: it would record each outgoing
// request's URL, and some are built from what a tool read (LoggingDefaults keeps HttpClient at
// Warning for the same reason).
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
