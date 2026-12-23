param([string] $EngineDirectory, [string] $Filter)

$ErrorActionPreference = 'Stop'
$projectDir = Split-Path -Parent $PSScriptRoot
if (!$EngineDirectory) { $EngineDirectory = Join-Path $projectDir 'dist\ZIP\engine' }
$arguments = @((Resolve-Path -LiteralPath $EngineDirectory).Path)
if ($Filter) { $arguments += $Filter }
dotnet run --project (Join-Path $projectDir 'tests\ZIP.Tests.csproj') -c Release -- $arguments
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
