using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using AcaJobs.Core;
using Xunit;

namespace AcaJobs.Core.Tests;

public sealed class AcaJobsClientTests
{
    private static readonly AcaJobTarget Target = new("subscription", "resource-group", "job");

    [Fact]
    public async Task StartThenWaitPollsTheCapturedExecutionIdentity()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, "{\"name\":\"job-abc\"}"),
            Json(HttpStatusCode.OK, "{\"properties\":{\"status\":\"Running\"}}"),
            Json(HttpStatusCode.OK, "{\"properties\":{\"status\":\"Succeeded\"}}"));
        var client = CreateClient(handler);

        var executionName = await client.StartAsync(new(Target, "durable-instance-1"));
        var result = await client.WaitAsync(new(Target, executionName, "durable-instance-1", TimeSpan.Zero));

        Assert.Equal("job-abc", result.ExecutionName);
        Assert.Single(handler.Requests, request => request.RequestUri!.AbsolutePath.EndsWith("/start"));
        Assert.Equal(2, handler.Requests.Count(request => request.RequestUri!.AbsolutePath.Contains("/executions/job-abc")));
    }

    [Fact]
    public async Task PartialOverridesPreserveContainerDefaults()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, """{"properties":{"template":{"containers":[{"name":"worker","image":"example/work:1","command":["/bin/run"],"resources":{"cpu":0.25,"memory":"512Mi"},"env":[{"name":"KEEP","value":"yes"},{"name":"MODE","value":"old"}]}]}}}"""),
            Json(HttpStatusCode.OK, "{\"name\":\"job-overridden\"}"));
        var client = CreateClient(handler);
        var request = new AcaStartRequest(
            Target,
            "durable-instance-override",
            new(Environment: [new("MODE", "new")], Cpu: 0.5m));

        Assert.Equal("job-overridden", await client.StartAsync(request));

        var container = JsonNode.Parse(handler.Bodies[1]!)!["containers"]!.AsArray().Single()!.AsObject();
        Assert.Equal("example/work:1", container["image"]!.GetValue<string>());
        Assert.Equal("/bin/run", container["command"]!.AsArray().Single()!.GetValue<string>());
        Assert.Equal(0.5m, container["resources"]!["cpu"]!.GetValue<decimal>());
        Assert.Equal("512Mi", container["resources"]!["memory"]!.GetValue<string>());
        Assert.Contains(container["env"]!.AsArray(), item => item!["name"]!.GetValue<string>() == "KEEP");
        Assert.Contains(container["env"]!.AsArray(), item => item!["name"]!.GetValue<string>() == "MODE" && item["value"]!.GetValue<string>() == "new");
        Assert.Contains(container["env"]!.AsArray(), item => item!["name"]!.GetValue<string>() == "ACA_CORRELATION_ID");
    }

    [Fact]
    public async Task RetryAfterAndUnauthorizedRefreshAreBoundedAndSecretSafe()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.Unauthorized, "{\"token\":\"do-not-log\"}"),
            Json(HttpStatusCode.TooManyRequests, "{}", retryAfterSeconds: 2),
            Json(HttpStatusCode.OK, "{\"name\":\"job-retried\"}"));
        var credential = new CountingCredential();
        var delays = new List<TimeSpan>();
        var client = new AcaJobsClient(new HttpClient(handler), credential, delay: (value, _) =>
        {
            delays.Add(value);
            return Task.CompletedTask;
        });

        var executionName = await client.StartAsync(new(Target, "run-2"));

        Assert.Equal("job-retried", executionName);
        Assert.Equal(2, credential.CallCount);
        Assert.Contains(TimeSpan.FromSeconds(2), delays);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Canceled")]
    [InlineData("Mystery")]
    public async Task TerminalFailureAndUnknownStatusFailExplicitly(string status)
    {
        var client = CreateClient(new QueueHandler(Json(HttpStatusCode.OK, $"{{\"properties\":{{\"status\":\"{status}\"}}}}")));

        var exception = await Assert.ThrowsAsync<AcaJobsException>(() =>
            client.WaitAsync(new(Target, "existing-execution", "run-3", TimeSpan.Zero)));

        Assert.Contains(status, exception.Message);
    }

    [Fact]
    public async Task PermanentErrorsDoNotExposeResponseBodiesOrTokens()
    {
        var client = CreateClient(new QueueHandler(Json(HttpStatusCode.Forbidden, "{\"secret\":\"body-secret\"}")));

        var exception = await Assert.ThrowsAsync<AcaJobsException>(() => client.StartAsync(new(Target, "run-4")));

        Assert.Equal("ARM request failed with HTTP 403.", exception.Message);
        Assert.DoesNotContain("body-secret", exception.ToString());
        Assert.DoesNotContain("test-token", exception.ToString());
    }

    [Fact]
    public async Task UsesExplicitEndpointAndMatchingCredentialScope()
    {
        var handler = new QueueHandler(Json(HttpStatusCode.OK, "{\"name\":\"local-execution\"}"));
        var credential = new CountingCredential();
        var client = new AcaJobsClient(
            new HttpClient(handler),
            credential,
            delay: (_, _) => Task.CompletedTask,
            armEndpoint: new Uri("http://127.0.0.1:7072/ignored-path"));

        await client.StartAsync(new(Target, "local-run"));

        Assert.Equal("http://127.0.0.1:7072", handler.Requests.Single().RequestUri!.GetLeftPart(UriPartial.Authority));
        Assert.Equal("http://127.0.0.1:7072/.default", credential.Scopes.Single());
    }

    [Fact]
    public async Task DefaultsToPublicAzureManagementEndpoint()
    {
        var handler = new QueueHandler(Json(HttpStatusCode.OK, "{\"name\":\"azure-execution\"}"));
        var credential = new CountingCredential();
        var client = new AcaJobsClient(new HttpClient(handler), credential);

        await client.StartAsync(new(Target, "azure-run"));

        Assert.Equal("https://management.azure.com", handler.Requests.Single().RequestUri!.GetLeftPart(UriPartial.Authority));
        Assert.Equal("https://management.azure.com/.default", credential.Scopes.Single());
    }

    private static AcaJobsClient CreateClient(QueueHandler handler) =>
        new(new HttpClient(handler), new CountingCredential(), delay: (_, _) => Task.CompletedTask);

    private static HttpResponseMessage Json(HttpStatusCode status, string body, int? retryAfterSeconds = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (retryAfterSeconds is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfterSeconds.Value.ToString());
        }
        return response;
    }

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new(responses);
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            return responses.Dequeue();
        }
    }

    private sealed class CountingCredential : TokenCredential
    {
        public int CallCount { get; private set; }
        public List<string> Scopes { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            GetTokenCore(requestContext);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetTokenCore(requestContext));

        private AccessToken GetTokenCore(TokenRequestContext requestContext)
        {
            CallCount++;
            Scopes.AddRange(requestContext.Scopes);
            return new("test-token", DateTimeOffset.UtcNow.AddHours(1));
        }
    }
}