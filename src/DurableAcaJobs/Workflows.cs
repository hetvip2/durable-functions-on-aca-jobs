using System.Net;
using AcaJobs.Core;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;

namespace DurableAcaJobs;

public sealed record WorkflowInput(AcaJobTarget Target, AcaJobOverrides? Overrides = null, int FanOut = 1, bool FailAfterStart = false);

public sealed class Workflows(AcaJobsClient client)
{
    [Function(nameof(AcaJobOrchestrator))]
    public static async Task<IReadOnlyList<AcaExecutionResult>> AcaJobOrchestrator(
        [OrchestrationTrigger] TaskOrchestrationContext context)
    {
        var input = context.GetInput<WorkflowInput>() ?? throw new InvalidOperationException("Workflow input is required.");
        if (input.FanOut is < 1 or > 100)
        {
            throw new InvalidOperationException("FanOut must be between 1 and 100.");
        }

        var correlationId = context.InstanceId;
        var starts = Enumerable.Range(0, input.FanOut).Select(shard =>
        {
            var shardEnvironment = (input.Overrides?.Environment ?? [])
                .Append(new AcaEnvironmentVariable("ACA_SHARD", shard.ToString()))
                .ToArray();
            var overrides = (input.Overrides ?? new AcaJobOverrides()) with { Environment = shardEnvironment };
            return context.CallActivityAsync<string>(nameof(StartAcaJob), new AcaStartRequest(input.Target, correlationId, overrides));
        });
        var executionNames = await Task.WhenAll(starts);

        if (input.FailAfterStart)
        {
            throw new InvalidOperationException($"Deliberate failure branch for correlation '{correlationId}'. Downstream polling was suppressed.");
        }

        var waits = executionNames.Select(name => WaitForTerminalAsync(context, input.Target, name, correlationId));
        return await Task.WhenAll(waits);
    }

    [Function(nameof(StartAcaJob))]
    public async Task<string> StartAcaJob([ActivityTrigger] AcaStartRequest request, CancellationToken cancellationToken) =>
        await client.StartAsync(request, cancellationToken);

    [Function(nameof(GetAcaJobStatus))]
    public async Task<string> GetAcaJobStatus([ActivityTrigger] AcaWaitRequest request, CancellationToken cancellationToken) =>
        await client.GetStatusAsync(request.Target, request.ExecutionName, cancellationToken);

    [Function(nameof(StartWorkflow))]
    public static async Task<HttpResponseData> StartWorkflow(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "aca-jobs/{mode}")] HttpRequestData request,
        string mode,
        [DurableClient] DurableTaskClient durableClient)
    {
        var input = await request.ReadFromJsonAsync<WorkflowInput>()
            ?? throw new InvalidOperationException("A JSON WorkflowInput body is required.");
        input = mode.ToLowerInvariant() switch
        {
            "single" => input with { FanOut = 1, FailAfterStart = false },
            "fanout" => input with { FanOut = 5, FailAfterStart = false },
            "failure" => input with { FanOut = 1, FailAfterStart = true },
            _ => throw new InvalidOperationException("Mode must be single, fanout, or failure.")
        };
        var instanceId = await durableClient.ScheduleNewOrchestrationInstanceAsync(nameof(AcaJobOrchestrator), input);
        return await durableClient.CreateCheckStatusResponseAsync(request, instanceId);
    }

    private static async Task<AcaExecutionResult> WaitForTerminalAsync(
        TaskOrchestrationContext context,
        AcaJobTarget target,
        string executionName,
        string correlationId)
    {
        var deadline = context.CurrentUtcDateTime.AddMinutes(30);
        while (context.CurrentUtcDateTime < deadline)
        {
            var request = new AcaWaitRequest(target, executionName, correlationId);
            var status = await context.CallActivityAsync<string>(nameof(GetAcaJobStatus), request);
            if (status == "Succeeded")
            {
                return new(executionName, status, correlationId, context.CurrentUtcDateTime);
            }
            if (status is "Failed" or "Canceled")
            {
                throw new AcaJobsException($"ACA Job execution '{executionName}' finished with status '{status}'.");
            }
            if (status is not ("Running" or "Processing" or "Pending" or "Unknown"))
            {
                throw new AcaJobsException($"ACA Job execution '{executionName}' returned unknown status '{status}'.");
            }
            await context.CreateTimer(context.CurrentUtcDateTime.AddSeconds(5), CancellationToken.None);
        }
        throw new AcaJobsException($"Timed out waiting for ACA Job execution '{executionName}'.");
    }
}