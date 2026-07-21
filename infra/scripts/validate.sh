#!/usr/bin/env sh
set -eu
repo_dir=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
dotnet test "$repo_dir/tests/AcaJobs.Core.Tests/AcaJobs.Core.Tests.csproj"
az bicep build --file "$repo_dir/infra/main.bicep" --stdout >/dev/null