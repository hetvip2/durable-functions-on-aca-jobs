using AcaJobs.Core;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
var configuredEndpoint = Environment.GetEnvironmentVariable("ACA_ARM_ENDPOINT");
var armEndpoint = string.IsNullOrWhiteSpace(configuredEndpoint)
    ? AcaJobsClient.DefaultArmEndpoint
    : new Uri(configuredEndpoint, UriKind.Absolute);
var useLocalCredential = string.Equals(
    Environment.GetEnvironmentVariable("ACA_ARM_USE_LOCAL_CREDENTIAL"),
    "true",
    StringComparison.OrdinalIgnoreCase);

if (useLocalCredential && !armEndpoint.IsLoopback)
{
    throw new InvalidOperationException("ACA_ARM_USE_LOCAL_CREDENTIAL is permitted only with a loopback ACA_ARM_ENDPOINT.");
}

builder.Services.AddSingleton<TokenCredential>(useLocalCredential
    ? new LocalRuntimeCredential()
    : new DefaultAzureCredential());
builder.Services.AddHttpClient<AcaJobsClient>()
    .AddTypedClient((httpClient, services) => new AcaJobsClient(
        httpClient,
        services.GetRequiredService<TokenCredential>(),
        armEndpoint: armEndpoint));
builder.Build().Run();

file sealed class LocalRuntimeCredential : TokenCredential
{
    private static readonly AccessToken Token = new("local-runtime-token", DateTimeOffset.MaxValue);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Token);
}