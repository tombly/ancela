// Ancela run locally: the Functions app, with emulators for Cosmos, storage and Service Bus, and
// its settings from user secrets. Deployed, it runs on Azure Functions Flex Consumption, which
// infra/deploy.sh deploys with infra/main.bicep: Aspire can't deploy Functions to Flex (it deploys
// them as Container Apps, as it deployed Ancela until 2026-12-06).
var builder = DistributedApplication.CreateBuilder(args);
if (builder.ExecutionContext.IsPublishMode)
{
    throw new InvalidOperationException("Ancela deploys with ./infra/deploy.sh, not aspire publish or aspire deploy.");
}

// The app's secrets and settings: each environment variable and the name it has in user secrets
// (Parameters:<name>) and in the Key Vault, where the deployed app reads them (the `secrets` list
// in infra/main.bicep; keep the two lists together).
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

var storage = builder.AddAzureStorage("storage").RunAsEmulator();
var blobs = storage.AddBlobs("blobs");

var serviceBus = builder.AddAzureServiceBus("servicebus").RunAsEmulator();
var remindersQueue = serviceBus.AddServiceBusQueue("reminders");
var standingRulesQueue = serviceBus.AddServiceBusQueue("standing-rules");
var scheduledTasksQueue = serviceBus.AddServiceBusQueue("scheduled-tasks");
var chatQueue = serviceBus.AddServiceBusQueue("chat-messages");

var functionApp = builder.AddAzureFunctionsProject<Projects.Ancela_FunctionApp>("functionapp")
    .WithReference(cosmosDb)
    .WithReference(blobs)
    .WithReference(serviceBus)
    .WithHostStorage(storage)
    .WithExternalHttpEndpoints();

foreach (var (variable, name) in settings)
{
    functionApp.WithEnvironment(variable, builder.AddParameter(name, secret: name != "icloud-from-address"));
}
var openai = builder.AddOpenAI("openai").WithApiKey(builder.AddParameter(OpenAiApiKey, secret: true));
functionApp.WithReference(openai.AddModel("chat", "gpt-6-luna"));

builder.Build().Run();
