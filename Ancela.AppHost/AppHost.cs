using Ancela.AppHost;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.KeyVault;
using Azure.Provisioning.ServiceBus;
using Azure.Provisioning.Storage;
using Microsoft.Extensions.DependencyInjection;

var builder = DistributedApplication.CreateBuilder(args);

builder.Services.Configure<AzureProvisioningOptions>(options =>
{
    options.ProvisioningBuildOptions.InfrastructureResolvers.Insert(0, new FixedNameInfrastructureResolver());
});

builder.AddAzureContainerAppEnvironment("env");

// The app's secrets and settings: each environment variable and the name it has in user secrets
// (Parameters:<name>) and in the Key Vault. A deployed app reads them from the vault (below).
(string Variable, string Name)[] settings =
[
    ("TWILIO_PHONE_NUMBER", "twilio-phone-number"),
    ("OWNER_PHONE_NUMBER", "owner-phone-number"),
    ("TWILIO_ACCOUNT_SID", "twilio-account-sid"),
    ("TWILIO_AUTH_TOKEN", "twilio-auth-token"),
    // The owner's mail, calendar and contacts are iCloud's (V2 step 5; Microsoft 365's, through
    // Graph, until 2026-11): the full iCloud Mail address (…@icloud.com, not the Apple Account
    // email) and an app-specific password, which reaches all three. Changing the Apple Account
    // password revokes it.
    ("ICLOUD_USERNAME", "icloud-username"),
    ("ICLOUD_APP_PASSWORD", "icloud-app-password"),
    // The address Ancela sends from: the owner's own domain, never the iCloud address above (the
    // owner's rule; ImapMailClient refuses to send without it). Not a secret, but the owner's
    // address, so it is kept with the others rather than written here.
    ("ICLOUD_FROM_ADDRESS", "icloud-from-address"),
    ("YNAB_ACCESS_TOKEN", "ynab-access-token"),
    ("TAVILY_API_KEY", "tavily-api-key"),
    // Site Manager API key from unifi.ui.com (Settings -> API Keys); reads the home UniFi console
    // through Ubiquiti's cloud Connector.
    ("UNIFI_API_KEY", "unifi-api-key"),
    ("REMARKABLE_DEVICE_TOKEN", "remarkable-device-token"),
    ("GOOGLE_HEALTH_CLIENT_ID", "google-health-client-id"),
    ("GOOGLE_HEALTH_CLIENT_SECRET", "google-health-client-secret"),
    // One-time bootstrap seed from `ancela health auth`. After first use the agent caches the
    // (durable) refresh token in Cosmos; change this value to re-consent.
    ("GOOGLE_HEALTH_REFRESH_TOKEN", "google-health-refresh-token"),
    // Required for access management: the owner's Base32 TOTP secret. invite/revoke require a
    // current code and fail closed without this, so set it (the rest of the agent runs without
    // it). Generate one with `ancela enroll` and scan the QR into an authenticator app.
    ("OWNER_TOTP_SECRET", "owner-totp-secret"),
];
const string OpenAiApiKey = "openai-api-key";

var cosmosDb = builder.AddAzureCosmosDB("cosmos")
                      .RunAsEmulator(configureContainer: container =>
                      {
                          container.WithDataExplorer();
                      });

var storage = builder.AddAzureStorage("storage")
                     .RunAsEmulator()
                     .ConfigureInfrastructure((infrastructure) =>
                     {
                         var storageAccount = infrastructure.GetProvisionableResources()
                                                            .OfType<StorageAccount>()
                                                            .FirstOrDefault(r => r.BicepIdentifier == "storage")
                             ?? throw new InvalidOperationException($"Could not find configured storage account with name 'storage'");
                         storageAccount.AllowBlobPublicAccess = false;
                     });

var blobs = storage.AddBlobs("blobs");

var serviceBus = builder.AddAzureServiceBus("servicebus")
                        .RunAsEmulator()
                        .ConfigureInfrastructure(infrastructure =>
                        {
                            var ns = infrastructure.GetProvisionableResources()
                                                   .OfType<ServiceBusNamespace>()
                                                   .FirstOrDefault()
                                ?? throw new InvalidOperationException($"Could not find configured Service Bus namespace with name 'servicebus'");
                            ns.Sku = new ServiceBusSku
                            {
                                Name = ServiceBusSkuName.Standard,
                                Tier = ServiceBusSkuTier.Standard,
                            };
                        });
var remindersQueue = serviceBus.AddServiceBusQueue("reminders");
var standingRulesQueue = serviceBus.AddServiceBusQueue("standing-rules");
var scheduledTasksQueue = serviceBus.AddServiceBusQueue("scheduled-tasks");
var chatQueue = serviceBus.AddServiceBusQueue("chat-messages");

var functionApp = builder.AddAzureFunctionsProject<Projects.Ancela_FunctionApp>("functionapp")
    .WithReference(cosmosDb)
    .WithReference(blobs)
    .WithReference(serviceBus)
    .WithHostStorage(storage)
    .WithExternalHttpEndpoints()
    .PublishAsAzureContainerApp((infrastructure, app) =>
    {
        // Cap scale-out at one replica so queue bursts can't bill extra replicas. Aspire
        // already sets minReplicas to 1, keeping a live host for the Service Bus triggers.
        // One replica is also what makes host.json's maxConcurrentCalls: 1 mean one message at
        // a time overall (a second replica would take messages alongside the first), and the
        // out-of-credit breaker in ModelAvailability is in-memory on the same assumption.
        app.Template.Scale.MaxReplicas = 1;
    });

if (builder.ExecutionContext.IsPublishMode)
{
    // Deployed, every value lives in one place, the Key Vault, which the app reads with its
    // managed identity. TRANSITIONAL: AddSecret copies each value from the deploy cache into the
    // vault on this deploy; the next commit reads them with GetSecret and drops the parameters.
    var vault = builder.AddAzureKeyVault("keyvault")
        .ConfigureInfrastructure(infrastructure =>
        {
            // Whoever deploys (the owner) may also set secrets, which is how one is changed:
            // scripts/set-vault-secrets.sh. Aspire fills this parameter with the deploying user.
            var keyVault = infrastructure.GetProvisionableResources().OfType<KeyVaultService>().Single();
            var deployer = new ProvisioningParameter(AzureBicepResource.KnownParameters.UserPrincipalId, typeof(string));
            infrastructure.Add(deployer);
            infrastructure.Add(keyVault.CreateRoleAssignment(KeyVaultBuiltInRole.KeyVaultSecretsOfficer, RoleManagementPrincipalType.User, deployer));
        });
    IAzureKeyVaultSecretReference VaultSecret(string name) =>
        vault.AddSecret($"{name}-secret", name, builder.AddParameter(name, secret: true)).Resource;
    foreach (var (variable, name) in settings)
    {
        functionApp.WithEnvironment(variable, VaultSecret(name));
    }
    // The OpenAI client (Aspire.OpenAI) reads its key from Aspire:OpenAI:Key when the connection
    // string has none, so the key needn't be written into a connection string.
    functionApp.WithEnvironment("Aspire__OpenAI__Key", VaultSecret(OpenAiApiKey));
}
else
{
    // Run locally, the values come from the AppHost's user secrets (Parameters:<name>).
    foreach (var (variable, name) in settings)
    {
        functionApp.WithEnvironment(variable, builder.AddParameter(name, secret: name != "icloud-from-address"));
    }
    var openai = builder.AddOpenAI("openai").WithApiKey(builder.AddParameter(OpenAiApiKey, secret: true));
    functionApp.WithReference(openai.AddModel("chat", "gpt-6-luna"));
}

builder.Build().Run();
