# Durable Functions on Azure Container Apps Jobs

Run ACA Jobs from an existing .NET isolated Durable Functions app without deploying a second orchestration control plane.

> **Existing mode:** `azd` deploys only a sample ACA Job, Container Apps environment, and Log Analytics workspace. It never deploys the customer's Function App, task hub storage, or Durable Functions control plane.

```mermaid
flowchart LR
  C[Existing Durable Functions] --> O[Durable orchestrator]
  O --> A[Start and status activities]
  A --> ARM[Azure Resource Manager]
  ARM --> J[ACA Job executions]
  O --> H[Durable history and timers]
```

## Use This When

Use this for an existing .NET 8 isolated Durable Functions app that needs durable fan-out/fan-in over ACA Jobs. Do not use it when the workload should be an ordinary Function activity, or when you expect this template to host your Function App.

## Prerequisites

- .NET SDK 8.x
- Azure Functions Core Tools 4.x for a real local runtime
- Azure CLI and Azure Developer CLI for deployment
- Bicep CLI through `az bicep`
- An existing Durable Functions app and storage emulator/account

Pinned packages: Functions Worker 2.52.0, Worker SDK 2.0.7, Durable extension 1.18.0, HTTP extension 3.3.0, Azure Identity 1.21.0. ACA ARM resources use stable API `2026-01-01`; the adapter uses Jobs execution API `2024-03-01` for broad compatibility.

## Five-Minute Path

Offline checks, PowerShell:

```powershell
dotnet test
az bicep build --file infra/main.bicep --stdout | Out-Null
```

Linux/macOS:

```bash
dotnet test
az bicep build --file infra/main.bicep --stdout >/dev/null
```

Deploy only the target workload resources after reviewing subscription, region, and cost:

```powershell
azd auth login
azd env new durable-aca-dev
azd env set CALLER_PRINCIPAL_ID '<existing-function-managed-identity-object-id>'
azd up
```

`CALLER_PRINCIPAL_ID` is optional. When supplied, Bicep grants Container Apps Jobs Operator on only the created Job.

## Integrate

Copy `src/AcaJobs.Core` and the functions in `src/DurableAcaJobs/Workflows.cs` into the existing isolated worker solution, register `DefaultAzureCredential` and `AcaJobsClient`, then POST a `WorkflowInput` to one of:

- `/api/aca-jobs/single`
- `/api/aca-jobs/fanout` (1-50 shards; defaults to five)
- `/api/aca-jobs/failure` (starts one execution, deliberately fails, and suppresses polling/downstream work)

The public input supports target subscription/resource group/job, command, args, non-secret environment or `secretRef`, CPU, memory, and correlation through the durable instance ID. Override environment receives `ACA_CORRELATION_ID`; fan-out also receives `ACA_SHARD`.

## Production Concurrency

POST `fanOut` from 1 through 50 to the native Durable fan-out/fan-in route. Omitting it preserves the five-shard default. For 25 shards:

```powershell
$body = @{
  target = @{
    subscriptionId = '<subscription>'
    resourceGroup = '<resource-group>'
    jobName = '<job>'
  }
  fanOut = 25
} | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri 'http://localhost:7071/api/aca-jobs/fanout' -ContentType 'application/json' -Body $body
```

Run `dotnet test` for deterministic evidence that omitted input normalizes to 5 and `fanOut: 25` remains 25; run `./scripts/local-smoke.ps1` (or `./scripts/local-smoke.sh`) for real five-way Durable runtime evidence. Only five-way has live Functions/Durable and Azure execution proof. The 25- and 50-shard configurations are unmeasured for throughput, latency, task-hub load, ARM throttling, ACA quota behavior, and cost. Validate them against your Function App, storage account, and target region, retaining Durable history plus correlated ACA execution records before setting production concurrency.

## Durability And Failure

The start activity returns the ACA execution name. Durable history persists that name before polling begins, so replay resumes the same execution. Polling uses durable timers and does not occupy a worker while waiting. `Succeeded` returns a native result; `Failed`, `Canceled`, timeout, malformed responses, and unknown states fail the orchestration. Cancellation of a Durable instance does not stop ACA automatically because a safe execution-scoped stop API is not used here.

ARM calls retry only `429`, `500`, `502`, `503`, and `504`, at most six times, honor `Retry-After`, and refresh once after `401`. Azure Identity caches and refreshes managed identity tokens. Permanent errors exclude response bodies and authorization values.

## Authentication

Production uses the existing Function App's managed identity. Grant Container Apps Jobs Operator (`b9a307c4-5aa3-4b52-ba60-2b17c136cd7b`) at the Job scope. Local development uses `DefaultAzureCredential` and your developer login; no token or secret belongs in settings or source.

`ACA_ARM_ENDPOINT` is unset by default, so the client always targets `https://management.azure.com`. The local smoke explicitly sets it to a loopback ARM stub. `ACA_ARM_USE_LOCAL_CREDENTIAL=true` selects a fixed, non-secret test credential and is rejected unless the configured endpoint is loopback; never use either setting in Azure.

## Real Local Runtime Smoke

The smoke starts the actual Functions Core Tools host and Durable extension, Azurite, and a controlled local ARM stub. It invokes the public HTTP routes and inspects Durable status/history plus the stub's independent execution records. A global `azurite` command is used when present; otherwise the script starts and removes `mcr.microsoft.com/azure-storage/azurite` with Docker.

PowerShell:

```powershell
./scripts/local-smoke.ps1
```

Linux/macOS:

```bash
./scripts/local-smoke.sh
```

The scripts prove one successful execution, exactly five successful fan-out shards, and a deliberate orchestration failure whose downstream status activity never runs. Sanitized logs and status payloads are written under the gitignored `.validation/local-smoke` directory. `src/DurableAcaJobs/local.settings.example.json` documents the local-only values; it contains no secrets and the scripts do not require copying it.

## Testing And Evidence

Unit tests cover execution identity, polling, failure states, `401`, `429`/`Retry-After`, permanent errors, redaction, and endpoint selection. The local smoke covers the real Functions and Durable runtime without contacting Azure.

Live Azure validation completed a Durable Functions five-way orchestration with five independently matched `Succeeded` ACA executions. CI, clean-clone validation, dedicated secret scanning, independent review, idempotent provisioning, and cleanup are complete. Status: **LIVE VALIDATED**.

## Costs, Limits, Troubleshooting

The deployed resources can incur ACA execution and Log Analytics ingestion charges. Tune durable concurrency and polling to ARM limits; fan-out is bounded to 50. `403` usually means the caller lacks job-scoped Operator. `404` usually means a target mismatch. `429` is retried within the bounded budget. Capacity errors require an approved alternate region, not weaker settings.

## Cleanup

```powershell
azd down --purge
```

This removes only resources created by this template, never the existing Durable Functions control plane.

## Project Structure

- `src/AcaJobs.Core`: reusable ARM client and contracts
- `src/DurableAcaJobs`: isolated worker activities, orchestrator, and HTTP starter
- `tests`: offline xUnit tests
- `infra`: ACA Job, environment, logging, and optional narrow RBAC

Licensed under Apache-2.0.