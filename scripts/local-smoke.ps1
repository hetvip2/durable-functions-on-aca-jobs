[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$functionProject = Join-Path $root 'src/DurableAcaJobs'
$stubProject = Join-Path $root 'tests/ArmStub/ArmStub.csproj'
$validationDirectory = Join-Path $root '.validation/local-smoke'
$containerName = "durable-aca-azurite-$PID"
$processes = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$startedContainer = $false

function Start-LoggedProcess {
    param([string]$FilePath, [string[]]$Arguments, [string]$Name, [string]$WorkingDirectory = $root)

    $stdout = Join-Path $validationDirectory "$Name.stdout.log"
    $stderr = Join-Path $validationDirectory "$Name.stderr.log"
    $process = Start-Process -FilePath $FilePath -ArgumentList $Arguments -WorkingDirectory $WorkingDirectory -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    [void]$processes.Add($process)
    return $process
}

function Wait-Endpoint {
    param([string]$Uri, [System.Diagnostics.Process]$Process, [string]$Name)

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(60)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        if ($Process.HasExited) {
            throw "$Name exited before becoming ready. See $validationDirectory."
        }
        try {
            Invoke-RestMethod -Uri $Uri -TimeoutSec 2 | Out-Null
            return
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }
    throw "$Name did not become ready at $Uri. See $validationDirectory."
}

function Wait-Orchestration {
    param([string]$StatusUri, [string]$ExpectedStatus)

    $historyUri = if ($StatusUri.Contains('?')) { "$StatusUri&showHistory=true&showHistoryOutput=true" } else { "$StatusUri?showHistory=true&showHistoryOutput=true" }
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(90)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        $status = Invoke-RestMethod -Uri $historyUri -TimeoutSec 10
        if ($status.runtimeStatus -in @('Completed', 'Failed', 'Terminated', 'Canceled')) {
            if ($status.runtimeStatus -ne $ExpectedStatus) {
                throw "Expected orchestration status '$ExpectedStatus', got '$($status.runtimeStatus)'."
            }
            return $status
        }
        Start-Sleep -Milliseconds 500
    }
    throw "Orchestration did not reach '$ExpectedStatus' before timeout."
}

function Start-Scenario {
    param([string]$Mode, [string]$ExpectedStatus)

    $body = @{
        target = @{ subscriptionId = 'local-subscription'; resourceGroup = 'local-resource-group'; jobName = 'local-job' }
    } | ConvertTo-Json -Depth 5
    $started = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:7071/api/aca-jobs/$Mode" -ContentType 'application/json' -Body $body
    $status = Wait-Orchestration -StatusUri $started.statusQueryGetUri -ExpectedStatus $ExpectedStatus
    return @{ instanceId = $started.id; status = $status }
}

New-Item -ItemType Directory -Force -Path $validationDirectory | Out-Null

try {
    if (Get-Command azurite -ErrorAction SilentlyContinue) {
        $azurite = Start-LoggedProcess -FilePath 'azurite' -Arguments @('--silent', '--skipApiVersionCheck', '--location', (Join-Path $validationDirectory 'azurite')) -Name 'azurite'
    } else {
        docker info | Out-Null
        docker run --rm --detach --name $containerName -p 10000:10000 -p 10001:10001 -p 10002:10002 mcr.microsoft.com/azure-storage/azurite azurite --skipApiVersionCheck --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Failed to start the Azurite Docker container.' }
        $startedContainer = $true
    }

    $stub = Start-LoggedProcess -FilePath 'dotnet' -Arguments @('run', '--project', 'tests/ArmStub/ArmStub.csproj', '--no-launch-profile') -Name 'arm-stub'
    Wait-Endpoint -Uri 'http://127.0.0.1:7072/health' -Process $stub -Name 'ARM stub'

    $env:AzureWebJobsStorage = 'UseDevelopmentStorage=true'
    $env:FUNCTIONS_WORKER_RUNTIME = 'dotnet-isolated'
    $env:ACA_ARM_ENDPOINT = 'http://127.0.0.1:7072'
    $env:ACA_ARM_USE_LOCAL_CREDENTIAL = 'true'
    $funcCommand = Get-Command func -ErrorAction Stop
    $npmFuncBinary = Join-Path (Split-Path -Parent $funcCommand.Source) 'node_modules/azure-functions-core-tools/bin/func.exe'
    $funcExecutable = if (Test-Path $npmFuncBinary) { $npmFuncBinary } else { $funcCommand.Source }
    $functions = Start-LoggedProcess -FilePath $funcExecutable -Arguments @('start', '--port', '7071') -Name 'functions' -WorkingDirectory $functionProject
    Wait-Endpoint -Uri 'http://127.0.0.1:7071/admin/host/status' -Process $functions -Name 'Functions host'

    $single = Start-Scenario -Mode 'single' -ExpectedStatus 'Completed'
    $fanout = Start-Scenario -Mode 'fanout' -ExpectedStatus 'Completed'
    $failure = Start-Scenario -Mode 'failure' -ExpectedStatus 'Failed'
    $state = Invoke-RestMethod -Uri 'http://127.0.0.1:7072/_test/state'

    $singleExecutions = @($state.executions | Where-Object correlationId -eq $single.instanceId)
    $fanoutExecutions = @($state.executions | Where-Object correlationId -eq $fanout.instanceId)
    $failureExecutions = @($state.executions | Where-Object correlationId -eq $failure.instanceId)
    if ($singleExecutions.Count -ne 1) { throw "Single scenario created $($singleExecutions.Count) executions instead of 1." }
    if ($fanoutExecutions.Count -ne 5) { throw "Fan-out scenario created $($fanoutExecutions.Count) executions instead of 5." }
    if (@($fanoutExecutions.shard | Sort-Object -Unique) -join ',' -ne '0,1,2,3,4') { throw 'Fan-out shard markers were not exactly 0 through 4.' }
    if ($failureExecutions.Count -ne 1 -or $failureExecutions[0].statusQueries -ne 0) { throw 'Failure scenario did not suppress downstream status polling.' }

    $singleHistory = $single.status | ConvertTo-Json -Depth 100 -Compress
    $fanoutHistory = $fanout.status | ConvertTo-Json -Depth 100 -Compress
    $failureHistory = $failure.status | ConvertTo-Json -Depth 100 -Compress
    if ($singleHistory -notmatch 'StartAcaJob' -or $singleHistory -notmatch 'GetAcaJobStatus') { throw 'Single Durable history is missing expected activities.' }
    if (([regex]::Matches($fanoutHistory, 'StartAcaJob')).Count -lt 5) { throw 'Fan-out Durable history does not contain five start activities.' }
    if ($failureHistory -notmatch 'StartAcaJob' -or $failureHistory -match 'GetAcaJobStatus') { throw 'Failure Durable history does not prove downstream suppression.' }

    [pscustomobject]@{
        result = 'PASS'
        singleInstance = $single.instanceId
        fanoutInstance = $fanout.instanceId
        failureInstance = $failure.instanceId
        armExecutions = @($state.executions).Count
    } | ConvertTo-Json
} finally {
    foreach ($process in $processes) {
        if (!$process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    }
    if ($startedContainer) { docker rm --force $containerName | Out-Null }
    Remove-Item Env:AzureWebJobsStorage, Env:FUNCTIONS_WORKER_RUNTIME, Env:ACA_ARM_ENDPOINT, Env:ACA_ARM_USE_LOCAL_CREDENTIAL -ErrorAction SilentlyContinue
}