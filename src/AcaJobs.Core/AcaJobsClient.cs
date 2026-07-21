using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;

namespace AcaJobs.Core;

public sealed class AcaJobsClient(
    HttpClient httpClient,
    TokenCredential credential,
    TimeProvider? timeProvider = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Uri? armEndpoint = null)
{
    public const string ApiVersion = "2024-03-01";
    public const string UserAgent = "durable-functions-on-aca-jobs/0.1.0";
    public static readonly Uri DefaultArmEndpoint = new("https://management.azure.com/");
    private static readonly HashSet<HttpStatusCode> RetryableStatusCodes =
    [
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;
    private readonly Uri endpoint = ValidateEndpoint(armEndpoint ?? DefaultArmEndpoint);
    private readonly TokenRequestContext tokenContext = new([$"{ValidateEndpoint(armEndpoint ?? DefaultArmEndpoint).GetLeftPart(UriPartial.Authority)}/.default"]);

    public async Task<string> StartAsync(AcaStartRequest request, CancellationToken cancellationToken = default)
    {
        var body = await BuildStartBodyAsync(request, cancellationToken);
        using var response = await SendAsync(
            HttpMethod.Post,
            $"{ResourceUrl(request.Target)}/start?api-version={ApiVersion}",
            body,
            cancellationToken);

        if (response.Content.Headers.ContentLength is > 0)
        {
            using var document = await ParseJsonAsync(response, cancellationToken);
            if (document.RootElement.TryGetProperty("name", out var name) && !string.IsNullOrWhiteSpace(name.GetString()))
            {
                return name.GetString()!;
            }
        }

        var location = response.Headers.Location?.ToString();
        var marker = "/executions/";
        var index = location?.IndexOf(marker, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (index >= 0)
        {
            return Uri.UnescapeDataString(location![(index + marker.Length)..].Split('?', '/')[0]);
        }

        throw new AcaJobsException("ACA start response did not include an execution name in its body or Location header.");
    }

    public async Task<AcaExecutionResult> WaitAsync(AcaWaitRequest request, CancellationToken cancellationToken = default)
    {
        var deadline = clock.GetUtcNow() + (request.Timeout ?? TimeSpan.FromMinutes(30));
        while (clock.GetUtcNow() < deadline)
        {
            var status = await GetStatusAsync(request.Target, request.ExecutionName, cancellationToken);
            if (status == "Succeeded")
            {
                return new(request.ExecutionName, status, request.CorrelationId, clock.GetUtcNow());
            }

            if (status is "Failed" or "Canceled")
            {
                throw new AcaJobsException($"ACA Job execution '{request.ExecutionName}' finished with status '{status}'.");
            }

            if (status is not ("Running" or "Processing" or "Pending" or "Unknown"))
            {
                throw new AcaJobsException($"ACA Job execution '{request.ExecutionName}' returned unknown status '{status}'.");
            }

            await wait(request.PollInterval ?? TimeSpan.FromSeconds(5), cancellationToken);
        }

        throw new AcaJobsException($"Timed out waiting for ACA Job execution '{request.ExecutionName}'.");
    }

    public async Task<string> GetStatusAsync(AcaJobTarget target, string executionName, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            $"{ResourceUrl(target)}/executions/{Uri.EscapeDataString(executionName)}?api-version={ApiVersion}",
            null,
            cancellationToken);
        using var document = await ParseJsonAsync(response, cancellationToken);
        if (document.RootElement.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("status", out var status)
            && !string.IsNullOrWhiteSpace(status.GetString()))
        {
            return status.GetString()!;
        }

        throw new AcaJobsException("ACA execution response did not include properties.status.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        object? body,
        CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(tokenContext, cancellationToken);
        var refreshed = false;
        const int maxRetries = 6;

        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            using var message = new HttpRequestMessage(method, url);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            message.Headers.UserAgent.ParseAdd(UserAgent);
            if (body is not null)
            {
                message.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            var response = await httpClient.SendAsync(message, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                response.Dispose();
                token = await credential.GetTokenAsync(tokenContext, cancellationToken);
                refreshed = true;
                continue;
            }

            if (RetryableStatusCodes.Contains(response.StatusCode) && attempt < maxRetries)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 60));
                response.Dispose();
                await wait(retryAfter, cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new AcaJobsException($"ARM request failed with HTTP {status}.");
            }

            return response;
        }

        throw new AcaJobsException("ARM request exhausted its retry budget.");
    }

    private async Task<JsonObject> BuildStartBodyAsync(AcaStartRequest request, CancellationToken cancellationToken)
    {
        if (request.Overrides is null)
        {
            return [];
        }

        using var response = await SendAsync(
            HttpMethod.Get,
            $"{ResourceUrl(request.Target)}?api-version={ApiVersion}",
            null,
            cancellationToken);
        var root = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellationToken)
            ?? throw new AcaJobsException("ACA Job response was empty.");
        var containers = root["properties"]?["template"]?["containers"]?.AsArray()
            ?? throw new AcaJobsException("ACA Job response did not include template containers.");
        var container = containers
            .OfType<JsonObject>()
            .FirstOrDefault(item => item["name"]?.GetValue<string>() == "worker")?
            .DeepClone()
            .AsObject()
            ?? throw new AcaJobsException("ACA Job definition has no container named 'worker'.");

        if (request.Overrides.Command is not null)
        {
            container["command"] = JsonSerializer.SerializeToNode(request.Overrides.Command);
        }
        if (request.Overrides.Arguments is not null)
        {
            container["args"] = JsonSerializer.SerializeToNode(request.Overrides.Arguments);
        }
        if (request.Overrides.Cpu is not null || request.Overrides.Memory is not null)
        {
            var resources = container["resources"] as JsonObject ?? [];
            if (request.Overrides.Cpu is not null) resources["cpu"] = request.Overrides.Cpu;
            if (request.Overrides.Memory is not null) resources["memory"] = request.Overrides.Memory;
            container["resources"] = resources;
        }

        var environment = (container["env"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(item => item["name"] is not null)
            .ToDictionary(item => item["name"]!.GetValue<string>(), item => item.DeepClone().AsObject());
        foreach (var item in (request.Overrides.Environment ?? []).Append(new("ACA_CORRELATION_ID", request.CorrelationId)))
        {
            var value = new JsonObject { ["name"] = item.Name };
            if (item.Value is not null) value["value"] = item.Value;
            if (item.SecretRef is not null) value["secretRef"] = item.SecretRef;
            environment[item.Name] = value;
        }
        container["env"] = new JsonArray(environment.Values.Select(item => (JsonNode)item).ToArray());
        return new JsonObject { ["containers"] = new JsonArray(container) };
    }

    private static async Task<JsonDocument> ParseJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new AcaJobsException("ARM returned malformed JSON.");
        }
    }

    private string ResourceUrl(AcaJobTarget target) =>
        $"{endpoint.GetLeftPart(UriPartial.Authority)}/subscriptions/{Uri.EscapeDataString(target.SubscriptionId)}" +
        $"/resourceGroups/{Uri.EscapeDataString(target.ResourceGroup)}" +
        $"/providers/Microsoft.App/jobs/{Uri.EscapeDataString(target.JobName)}";

    private static Uri ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The ARM endpoint must be an absolute HTTP or HTTPS URI.", nameof(endpoint));
        }

        return endpoint;
    }
}