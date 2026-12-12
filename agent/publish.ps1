#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$OutputDirectory = '',
    [ValidateSet('win-x64','win-arm64','win-x86')]
    [string]$Runtime = 'win-x64',
    [ValidateSet('Release','Debug')]
    [string]$Configuration = 'Release',
    [switch]$Zip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $PSScriptRoot "artifacts/EasyGet.Agent-$Runtime"
}
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$target = [IO.Path]::GetFullPath($target).TrimEnd('\','/')
if ((Test-Path -LiteralPath $target) -and
    (-not (Test-Path -LiteralPath $target -PathType Container) -or
     (Get-ChildItem -LiteralPath $target -Force | Select-Object -First 1))) {
    throw "Choose a new or empty folder for the portable Agent: $target"
}
if ($Zip -and (Test-Path -LiteralPath "$target.zip")) {
    throw "Archive already exists: $target.zip"
}

$cli = Join-Path $PSScriptRoot 'src/EasyGet.Agent.Cli'
$project = Join-Path $cli 'EasyGet.Agent.Cli.csproj'
$output = Join-Path $cli "bin/$Configuration/net8.0-windows/$Runtime/portable"
# Publish only the CLI graph. Copy one self-contained runtime and the reviewed public files.
dotnet publish $project -c $Configuration -r $Runtime --self-contained true -o $output `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:PublishReadyToRun=false `
    -p:DebugSymbols=false -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw "Publishing EasyGet Agent failed ($LASTEXITCODE)." }

$runtimeDir = Join-Path $target 'runtime'
[void][IO.Directory]::CreateDirectory($runtimeDir)
$exe = Join-Path $runtimeDir 'easyget-agent.exe'
Copy-Item -LiteralPath (Join-Path $output 'easyget-agent.exe') -Destination $exe
foreach ($file in @(
    'README.md',
    'skills/easyget-download/SKILL.md',
    'skills/easyget-download/agents/openai.yaml',
    'skills/easyget-download/scripts/easyget.py',
    'skills/easyget-download/scripts/easyget_mcp.py',
    'skills/easyget-download/scripts/requirements-mcp.txt'
)) {
    $path = Join-Path $target $file
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $path
}

if ($Runtime -eq 'win-x64' -and [Environment]::Is64BitOperatingSystem) {
    # This probe uses only local route classification, no login or network call.
    $probe = & $exe plan 'https://example.org/lesson.pdf' | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $probe.protocol -ne 1 -or -not $probe.ok -or $probe.items[0].engine -ne 'http') {
        throw 'Standalone Agent smoke test failed.'
    }
}
if ($Zip) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($target, "$target.zip", [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "Agent archive: $target.zip"
}
Write-Host "Standalone EasyGet Agent: $target"
