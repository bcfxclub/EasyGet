#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'artifacts/source/EasyGet.Agent'),
    [switch]$Zip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The same script works in a checkout and in a previously exported source tree.
$sharedRoot = Join-Path $PSScriptRoot 'shared'
if (-not (Test-Path -LiteralPath (Join-Path $sharedRoot 'Directory.Build.props') -PathType Leaf)) {
    $sharedRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
}

$provider = $null
$drive = $null
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath(
    $OutputDirectory, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem' -or $target.StartsWith('\\') -or
    [string]::IsNullOrWhiteSpace($OutputDirectory)) {
    throw 'OutputDirectory must be a local filesystem directory.'
}
$target = [System.IO.Path]::GetFullPath($target)
$volume = [System.IO.Path]::GetPathRoot($target)
if ($target -eq $volume -or [System.IO.DriveInfo]::new($volume).DriveType -eq 'Network') {
    throw 'Choose a local subdirectory as OutputDirectory.'
}
$target = $target.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
for ($parent = [System.IO.DirectoryInfo]::new($target); $null -ne $parent; $parent = $parent.Parent) {
    if ($parent.Exists -and ($parent.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        throw "OutputDirectory cannot traverse a directory link: $parent"
    }
}
if ((Test-Path -LiteralPath $target) -and
    (-not (Test-Path -LiteralPath $target -PathType Container) -or
     (Get-ChildItem -Force -LiteralPath $target | Select-Object -First 1))) {
    throw "OutputDirectory must be new or empty: $target"
}
$zipPath = "$target.zip"
if ($Zip -and (Test-Path -LiteralPath $zipPath)) {
    throw "Archive already exists: $zipPath"
}

# Resolve the entire allowlist before writing anything. In particular never recurse
# through an agent checkout, an arbitrary shared/ directory, or a build output.
$manifest = [ordered]@{}
$skipAttributes = [System.IO.FileAttributes]::Hidden -bor [System.IO.FileAttributes]::System -bor
    [System.IO.FileAttributes]::ReparsePoint
if ([System.IO.File]::GetAttributes($sharedRoot) -band $skipAttributes) {
    throw 'Shared sources must be in a regular directory.'
}

function Add-RequiredSourceFile([string]$Entry) {
    $source = $PSScriptRoot
    $relative = $Entry
    if ($Entry.StartsWith('shared/')) {
        $source = $sharedRoot
        $relative = $Entry.Substring('shared/'.Length)
    }
    foreach ($part in $relative.Split('/')) {
        $source = Join-Path $source $part
        $attributes = [System.IO.File]::GetAttributes($source)
        if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
            (($attributes -band $skipAttributes) -and $Entry -ne '.gitignore')) {
            throw "Required source must be a regular file outside hidden directories: $Entry"
        }
    }
    if ($attributes -band [System.IO.FileAttributes]::Directory) {
        throw "Expected a file: $Entry"
    }
    $manifest.Add($Entry, $source)
}

function Add-ProjectSourceFiles([string]$Folder, [string]$Prefix) {
    foreach ($item in Get-ChildItem -LiteralPath $Folder) {
        if ($item.Name.StartsWith('.') -or ($item.Attributes -band $skipAttributes)) { continue }
        $entry = "$Prefix/$($item.Name)"
        if ($item.PSIsContainer) {
            if ($item.Name -in @('bin', 'obj', 'artifacts', 'output', 'TestResults', 'packages',
                'node_modules', '__pycache__', 'cache', 'config', 'credentials', 'secrets')) { continue }
            Add-ProjectSourceFiles $item.FullName $entry
        } elseif ($item.Extension -eq '.cs') {
            $manifest.Add($entry, $item.FullName)
        }
    }
}

foreach ($entry in @(
    '.gitignore', 'README.md', 'publish.ps1', 'export-source.ps1',
    'src/Directory.Build.props', 'shared/Directory.Build.props', 'tests/test-agent.py',
    'skills/easyget-download/SKILL.md', 'skills/easyget-download/agents/openai.yaml',
    'skills/easyget-download/scripts/easyget.py', 'skills/easyget-download/scripts/easyget_mcp.py',
    'skills/easyget-download/scripts/requirements-mcp.txt'
)) {
    Add-RequiredSourceFile $entry
}
foreach ($project in @(
    'src/EasyGet.Agent', 'src/EasyGet.Agent.Cli',
    'shared/EasyGet.Core', 'shared/EasyGet.Application', 'shared/EasyGet.Infrastructure'
)) {
    $projectFile = "$project/$([System.IO.Path]::GetFileName($project)).csproj"
    Add-RequiredSourceFile $projectFile
    $folder = Split-Path -Parent $manifest[$projectFile]
    if ($target.StartsWith($folder + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "OutputDirectory cannot be inside a source project: $folder"
    }
    $before = $manifest.Count
    Add-ProjectSourceFiles $folder $project
    if ($manifest.Count -eq $before) {
        throw "No C# sources found in $folder"
    }
}

foreach ($entry in $manifest.Keys) {
    $file = Join-Path $target $entry
    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($file))
    [System.IO.File]::Copy($manifest[$entry], $file, $false)
}
Write-Host "Exported $($manifest.Count) source files to $target"

if ($Zip) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $manifest.Keys) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, (Join-Path $target $entry), $entry)
        }
    } finally {
        $archive.Dispose()
    }
    Write-Host "Created $zipPath"
}
