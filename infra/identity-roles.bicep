// The app identity's roles on what it uses (main.bicep). Each assignment's name is the id Aspire
// gave it, so a deploy over Aspire's resources finds the one already there.

param principalId string
param storageName string
param cosmosName string
param serviceBusName string
param vaultName string

resource storage 'Microsoft.Storage/storageAccounts@2024-01-01' existing = {
  name: storageName
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-08-15' existing = {
  name: cosmosName
}

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusName
}

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: vaultName
}

func role(id string) string => subscriptionResourceId('Microsoft.Authorization/roleDefinitions', id)

// Storage Blob, Table and Queue Data Contributor: the Functions host's storage and Flex's deployed zip.
resource storageRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for id in [
  'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'
  '974c5e8b-45b9-4653-ba55-5f855dd0fb88'
]: {
  name: guid(storage.id, principalId, role(id))
  scope: storage
  properties: {
    principalId: principalId
    roleDefinitionId: role(id)
    principalType: 'ServicePrincipal'
  }
}]

// Azure Service Bus Data Owner.
resource serviceBusRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(serviceBus.id, principalId, role('090c5cfd-751d-490a-894a-3ce6f1109419'))
  scope: serviceBus
  properties: {
    principalId: principalId
    roleDefinitionId: role('090c5cfd-751d-490a-894a-3ce6f1109419')
    principalType: 'ServicePrincipal'
  }
}

// Key Vault Secrets User: the app's Key Vault references.
resource vaultRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(vault.id, principalId, role('4633458b-17de-408a-b874-0445c86b69e6'))
  scope: vault
  properties: {
    principalId: principalId
    roleDefinitionId: role('4633458b-17de-408a-b874-0445c86b69e6')
    principalType: 'ServicePrincipal'
  }
}

// Cosmos DB Built-in Data Contributor.
resource cosmosDataContributor 'Microsoft.DocumentDB/databaseAccounts/sqlRoleDefinitions@2024-08-15' existing = {
  parent: cosmos
  name: '00000000-0000-0000-0000-000000000002'
}

resource cosmosRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-08-15' = {
  parent: cosmos
  name: guid(principalId, cosmosDataContributor.id, cosmos.id)
  properties: {
    principalId: principalId
    roleDefinitionId: cosmosDataContributor.id
    scope: cosmos.id
  }
}
