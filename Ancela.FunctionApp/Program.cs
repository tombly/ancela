using Ancela.Agent;
using Ancela.Agent.Services;
using Ancela.FunctionApp;
using System.ClientModel.Primitives;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.ConfigureFunctionsWebApplication();
builder.AddAzureCosmosClient("cosmos");
builder.AddAzureBlobServiceClient("blobs");
builder.AddAzureServiceBusClient("servicebus");
// Each model request's time goes into the message's timings (MessageTimings).
builder.AddOpenAIClient(connectionName: "chat",
    configureOptions: options => options.AddPolicy(new ModelRequestTiming(), PipelinePosition.PerCall));
builder.AddAncelaAgent();

builder.Services.AddLogging(logging => logging.AddAncelaLogging());

builder.Build().Run();
