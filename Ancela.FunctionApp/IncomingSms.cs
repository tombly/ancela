using System.Net;
using System.Text.Json;
using Ancela.Agent.Services;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using Twilio.Security;

namespace Ancela.FunctionApp;

/// <summary>
/// Handles incoming SMS messages via Twilio web hook.
/// </summary>
public class SmsFunction(ILogger<SmsFunction> _logger, ServiceBusClient _serviceBusClient)
{
    [Function("IncomingSms")]
    public async Task<HttpResponseData> IncomingSms([HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequestData request)
    {
        try
        {
            _logger.LogInformation("IncomingSms triggered");

            var bodyString = await request.ReadAsStringAsync();

            if (!ValidateRequest(request, bodyString, out var checkedUrl))
            {
                // The URL is this app's own address, never anything from the message.
                _logger.LogWarning("Invalid Twilio request signature for {Url}", checkedUrl);
                return request.CreateResponse(HttpStatusCode.Forbidden);
            }

            var formValues = System.Web.HttpUtility.ParseQueryString(bodyString ?? string.Empty);
            var body = formValues["Body"];
            var userPhoneNumber = formValues["From"];
            var agentPhoneNumber = formValues["To"];

            if (string.IsNullOrWhiteSpace(userPhoneNumber) || string.IsNullOrWhiteSpace(agentPhoneNumber))
            {
                var badResponse = request.CreateResponse(HttpStatusCode.BadRequest);
                await badResponse.WriteStringAsync("Missing required parameters.");
                return badResponse;
            }

            // Extract media (URL + content type) if present. Twilio posts MediaUrl{i} and the
            // matching MediaContentType{i}; carrying both lets the agent tell image from non-image
            // without sniffing bytes.
            var media = new List<Media>();
            if (int.TryParse(formValues["NumMedia"], out var numMedia) && numMedia > 0)
            {
                for (int i = 0; i < numMedia; i++)
                {
                    var mediaUrl = formValues[$"MediaUrl{i}"];
                    if (!string.IsNullOrWhiteSpace(mediaUrl))
                        media.Add(new Media(mediaUrl, formValues[$"MediaContentType{i}"] ?? string.Empty));
                }
            }

            var queueMessage = new ChatQueueMessage
            {
                Content = body ?? string.Empty,
                UserPhoneNumber = userPhoneNumber,
                AgentPhoneNumber = agentPhoneNumber,
                Media = [.. media]
            };

            var sender = _serviceBusClient.CreateSender(ChatQueueMessage.QueueName);
            await sender.SendMessageAsync(new ServiceBusMessage(JsonSerializer.SerializeToUtf8Bytes(queueMessage)));

            return request.CreateResponse(HttpStatusCode.OK);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error processing incoming SMS");
            var response = request.CreateResponse(HttpStatusCode.InternalServerError);
            await response.WriteStringAsync($"Error: {exception.Message}");
            return response;
        }
    }

    private static bool ValidateRequest(HttpRequestData request, string? bodyString, out string requestUrl)
    {
        var authToken = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? throw new Exception("TWILIO_AUTH_TOKEN not set");

        Dictionary<string, string>? parameters = null;
        if (!string.IsNullOrWhiteSpace(bodyString))
        {
            var formValues = System.Web.HttpUtility.ParseQueryString(bodyString);
            parameters = formValues.AllKeys.ToDictionary(k => k!, k => formValues[k]!);
        }

        // The URL Twilio signed: the one configured on the number. TWILIO_WEBHOOK_URL names it where
        // the app can't work it out from the request: on Flex Consumption, rebuilding it from the
        // forwarded headers gave a URL Twilio hadn't signed (2026-12-05). Otherwise it is rebuilt.
        requestUrl = Environment.GetEnvironmentVariable("TWILIO_WEBHOOK_URL") is { Length: > 0 } configured
            ? configured
            : GetActualRequestUrl(request);
        if (string.IsNullOrEmpty(requestUrl))
            return false;

        if (!request.Headers.TryGetValues("X-Twilio-Signature", out var sigValues))
            return false;

        var signature = sigValues.FirstOrDefault();
        if (string.IsNullOrEmpty(signature))
            return false;

        var requestValidator = new RequestValidator(authToken);
        return requestValidator.Validate(requestUrl, parameters, signature);
    }

    /// <summary>
    /// Constructs the actual request URL considering possible proxy headers.
    /// This is necessary when the function app is running inside a
    /// container.
    /// </summary>
    private static string GetActualRequestUrl(HttpRequestData request)
    {
        // Check various proxy headers that Azure Functions might use.
        string? host = null;
        string? proto = null;

        // Try X-Forwarded-Host first.
        if (request.Headers.TryGetValues("X-Forwarded-Host", out var forwardedHosts))
            host = forwardedHosts?.FirstOrDefault();

        // Try X-Original-Host if X-Forwarded-Host not present.
        if (string.IsNullOrWhiteSpace(host) && request.Headers.TryGetValues("X-Original-Host", out var originalHosts))
            host = originalHosts?.FirstOrDefault();

        // Try Host header as fallback.
        if (string.IsNullOrWhiteSpace(host) && request.Headers.TryGetValues("Host", out var hosts))
            host = hosts?.FirstOrDefault();

        // Try X-Forwarded-Proto first.
        if (request.Headers.TryGetValues("X-Forwarded-Proto", out var forwardedProtos))
            proto = forwardedProtos?.FirstOrDefault();

        // Try X-ARR-SSL if X-Forwarded-Proto not present (Azure specific).
        if (string.IsNullOrWhiteSpace(proto) && request.Headers.TryGetValues("X-ARR-SSL", out var arrSsl))
            proto = arrSsl?.FirstOrDefault() != null ? "https" : "http";

        // Default to https if host is set but proto isn't.
        if (!string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(proto))
            proto = "https";

        if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(proto))
        {
            var path = request.Url?.PathAndQuery ?? string.Empty;
            return $"{proto}://{host}{path}";
        }

        // Fall back to the request URL if no forwarded headers are present.
        return request.Url?.ToString() ?? string.Empty;
    }
}
