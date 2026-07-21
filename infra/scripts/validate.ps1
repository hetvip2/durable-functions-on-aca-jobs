$ErrorActionPreference = 'Stop'
dotnet test (Join-Path $PSScriptRoot '..\..\tests\AcaJobs.Core.Tests\AcaJobs.Core.Tests.csproj')
az bicep build --file (Join-Path $PSScriptRoot '..\main.bicep') --stdout | Out-Null