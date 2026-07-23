namespace AcaJobs.Core;

public sealed record AcaJobTarget(string SubscriptionId, string ResourceGroup, string JobName);

public sealed record AcaEnvironmentVariable(string Name, string? Value = null, string? SecretRef = null);

public sealed record AcaJobOverrides(
    IReadOnlyList<string>? Command = null,
    IReadOnlyList<string>? Arguments = null,
    IReadOnlyList<AcaEnvironmentVariable>? Environment = null,
    decimal? Cpu = null,
    string? Memory = null);

public sealed record WorkflowInput(
    AcaJobTarget Target,
    AcaJobOverrides? Overrides = null,
    int FanOut = 5,
    bool FailAfterStart = false)
{
    public WorkflowInput ForMode(string mode)
    {
        var normalized = mode.ToLowerInvariant() switch
        {
            "single" => this with { FanOut = 1, FailAfterStart = false },
            "fanout" => this with { FailAfterStart = false },
            "failure" => this with { FanOut = 1, FailAfterStart = true },
            _ => throw new InvalidOperationException("Mode must be single, fanout, or failure.")
        };

        if (normalized.FanOut is < 1 or > 50)
        {
            throw new InvalidOperationException("FanOut must be between 1 and 50.");
        }

        return normalized;
    }
}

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