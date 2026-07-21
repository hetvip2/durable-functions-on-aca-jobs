#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
validation_dir="$root/.validation/local-smoke"
container_name="durable-aca-azurite-$$"
pids=()
started_container=false
mkdir -p "$validation_dir"

cleanup() {
  for pid in "${pids[@]:-}"; do kill "$pid" 2>/dev/null || true; done
  if [[ "$started_container" == true ]]; then docker rm --force "$container_name" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

wait_endpoint() {
  local url="$1" pid="$2" name="$3"
  for _ in {1..120}; do
    kill -0 "$pid" 2>/dev/null || { echo "$name exited before becoming ready; see $validation_dir" >&2; exit 1; }
    curl --fail --silent "$url" >/dev/null 2>&1 && return
    sleep 0.5
  done
  echo "$name did not become ready at $url; see $validation_dir" >&2
  exit 1
}

wait_orchestration() {
  local status_url="$1" expected="$2" output_file="$3" separator='?'
  [[ "$status_url" == *'?'* ]] && separator='&'
  for _ in {1..180}; do
    curl --fail --silent "${status_url}${separator}showHistory=true&showHistoryOutput=true" >"$output_file"
    status="$(dotnet run --project "$root/tests/SmokeAssertions/SmokeAssertions.csproj" -- status "$output_file")"
    if [[ "$status" =~ ^(Completed|Failed|Terminated|Canceled)$ ]]; then
      [[ "$status" == "$expected" ]] || { echo "Expected $expected, got $status" >&2; exit 1; }
      return
    fi
    sleep 0.5
  done
  echo "Orchestration did not reach $expected before timeout" >&2
  exit 1
}

if command -v azurite >/dev/null 2>&1; then
  azurite --silent --location "$validation_dir/azurite" >"$validation_dir/azurite.stdout.log" 2>"$validation_dir/azurite.stderr.log" & pids+=("$!")
else
  docker info >/dev/null
  docker run --rm --detach --name "$container_name" -p 10000:10000 -p 10001:10001 -p 10002:10002 mcr.microsoft.com/azure-storage/azurite >/dev/null
  started_container=true
fi

dotnet run --project "$root/tests/ArmStub/ArmStub.csproj" --no-launch-profile >"$validation_dir/arm-stub.stdout.log" 2>"$validation_dir/arm-stub.stderr.log" & stub_pid="$!"; pids+=("$stub_pid")
wait_endpoint http://127.0.0.1:7072/health "$stub_pid" 'ARM stub'

export AzureWebJobsStorage='UseDevelopmentStorage=true' FUNCTIONS_WORKER_RUNTIME='dotnet-isolated'
export ACA_ARM_ENDPOINT='http://127.0.0.1:7072' ACA_ARM_USE_LOCAL_CREDENTIAL='true'
(cd "$root/src/DurableAcaJobs" && func start --port 7071) >"$validation_dir/functions.stdout.log" 2>"$validation_dir/functions.stderr.log" & functions_pid="$!"; pids+=("$functions_pid")
wait_endpoint http://127.0.0.1:7071/admin/host/status "$functions_pid" 'Functions host'

body='{"target":{"subscriptionId":"local-subscription","resourceGroup":"local-resource-group","jobName":"local-job"}}'
for scenario in 'single Completed' 'fanout Completed' 'failure Failed'; do
  read -r mode expected <<<"$scenario"
  curl --fail --silent -X POST -H 'Content-Type: application/json' -d "$body" "http://127.0.0.1:7071/api/aca-jobs/$mode" >"$validation_dir/$mode-start.json"
  status_url="$(dotnet run --project "$root/tests/SmokeAssertions/SmokeAssertions.csproj" -- uri "$validation_dir/$mode-start.json")"
  wait_orchestration "$status_url" "$expected" "$validation_dir/$mode-status.json"
done

curl --fail --silent http://127.0.0.1:7072/_test/state >"$validation_dir/arm-state.json"
dotnet run --project "$root/tests/SmokeAssertions/SmokeAssertions.csproj" -- verify "$validation_dir"