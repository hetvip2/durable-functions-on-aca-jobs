namespace AcaJobs.Core;

public sealed record AcaJobTarget(string SubscriptionId, string ResourceGroup, string JobName);

public sealed record AcaEnvironmentVariable(string Name, string? Value = null, string? SecretRef = null);

public sealed record AcaJobOverrides(
    IReadOnlyList<string>? Command = null,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyList<AcaEnvironmentVariable>? Environment = null,
    decimal? Cpu = null,
    string? Memory = null);

public sealed record AcaStartRequest(
    AcaJobTarget Target,
    string CorrelationId,
    AcaJobOverrides? Overrides = null);

public sealed record AcaWaitRequest(
    AcaJobTarget Target,
    string ExecutionName,
    string CorrelationId,
    TimeSpan? PollInterval = null,
    TimeSpan? Timeout = null);

public sealed record AcaExecutionResult(
    string ExecutionName,
    string Status,
    string CorrelationId,
    DateTimeOffset CompletedAt);

public sealed class AcaJobsException(string message) : Exception(message);