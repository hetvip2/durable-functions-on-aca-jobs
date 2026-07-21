using System.Collections.Concurrent;
using System.Text.Json;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("ARM_STUB_URL") ?? "http://127.0.0.1:7072");
var app = builder.Build();
var executions = new ConcurrentDictionary<string, StubExecution>();
var sequence = 0;

app.MapGet("/health", () => Results.Ok(new { status = "ready" }));

app.MapPost("/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.App/jobs/{jobName}/start",
    async (HttpRequest request, string subscriptionId, string resourceGroup, string jobName) =>
    {
        if (!HasLocalAuthorization(request))
        {
            return Results.Unauthorized();
        }

        using var body = await JsonDocument.ParseAsync(request.Body);
        var environment = ReadEnvironment(body.RootElement);
        var executionName = $"local-execution-{Interlocked.Increment(ref sequence):D3}";
        executions[executionName] = new StubExecution(
            executionName,
            subscriptionId,
            resourceGroup,
            jobName,
            environment.GetValueOrDefault("ACA_CORRELATION_ID"),
            environment.GetValueOrDefault("ACA_SHARD"));
        return Results.Ok(new { name = executionName });
    });

app.MapGet("/subscriptions/{subscriptionId}/resourceGroups/{resourceGroup}/providers/Microsoft.App/jobs/{jobName}/executions/{executionName}",
    (HttpRequest request, string executionName) =>
    {
        if (!HasLocalAuthorization(request))
        {
            return Results.Unauthorized();
        }

        if (!executions.TryGetValue(executionName, out var execution))
        {
            return Results.NotFound();
        }

        var queryCount = Interlocked.Increment(ref execution.StatusQueries);
        return Results.Ok(new { name = executionName, properties = new { status = queryCount == 1 ? "Running" : "Succeeded" } });
    });

app.MapGet("/_test/state", () => Results.Ok(new
{
    executions = executions.Values.OrderBy(value => value.Name).Select(value => new
    {
        value.Name,
        value.CorrelationId,
        value.Shard,
        statusQueries = value.StatusQueries
    })
}));

app.Run();

static bool HasLocalAuthorization(HttpRequest request) =>
    string.Equals(request.Headers.Authorization, "Bearer local-runtime-token", StringComparison.Ordinal);

static Dictionary<string, string?> ReadEnvironment(JsonElement root)
{
    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
    if (!root.TryGetProperty("containers", out var containers) || containers.GetArrayLength() == 0
        || !containers[0].TryGetProperty("env", out var environment))
    {
        return values;
    }

    foreach (var item in environment.EnumerateArray())
    {
        if (item.TryGetProperty("Name", out var name) && item.TryGetProperty("Value", out var value))
        {
            values[name.GetString() ?? string.Empty] = value.GetString();
        }
    }

    return values;
}

sealed record StubExecution(
    string Name,
    string SubscriptionId,
    string ResourceGroup,
    string JobName,
    string? CorrelationId,
    string? Shard)
{
    public int StatusQueries;
}