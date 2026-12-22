<#
.SYNOPSIS
    Builds and packages kWiz into a deployable distribution directory with SHA-256 checksums.

.PARAMETER Configuration
    MSBuild configuration (Release by default).

.PARAMETER SelfContained
    Bundles the .NET Windows Desktop runtime into a zero-dependency single-file win-x64 executable.
    When omitted, produces a lightweight framework-dependent single-file executable.

.PARAMETER OutputDir
    Target output folder (defaults to ./dist relative to repository root).

.PARAMETER StampVersion
    Auto-stamps assembly and file version as YYYY.MM.DD.<BuildNum> (reads $env:BUILD_NUMBER or defaults to 1).
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SelfContained,

    [string]$OutputDir = './dist',

    [switch]$StampVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjectFile = Join-Path $RepoRoot 'src\kWiz\kWiz.csproj'

if (-not (Test-Path $ProjectFile)) {
    throw "Project file not found at '$ProjectFile'."
}

$ResolvedOut = if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir
} else {
    [System.IO.Path]::GetFullPath((Join-Path $RepoRoot $OutputDir))
}

$StagingDir = Join-Path $ResolvedOut '_publish_staging'
if (Test-Path $ResolvedOut) {
    Get-ChildItem -Path $ResolvedOut -Force | Where-Object { $_.Name -ne '_publish_staging' } | ForEach-Object {
        $Item = $_
        try {
            Remove-Item -Path $Item.FullName -Recurse -Force -ErrorAction Stop
        } catch {
            if ($Item.Extension -eq '.exe') {
                $BackupName = "$($Item.BaseName).running.$([Guid]::NewGuid().ToString('N').Substring(0,6)).old"
                Rename-Item -Path $Item.FullName -NewName $BackupName -ErrorAction Stop
                Write-Warning "[kWiz] Existing '$($Item.Name)' is currently running; renamed running image to '$BackupName' so the new binary can be placed."
            } else {
                throw
            }
        }
    }
}
if (Test-Path $StagingDir) {
    Remove-Item -Path $StagingDir -Recurse -Force
}
New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null

$VersionArgs = @()
$StampedVersion = '1.0.0.0'
if ($StampVersion) {
    $BuildNum = if ($env:BUILD_NUMBER -and ($env:BUILD_NUMBER -match '^\d+$')) { $env:BUILD_NUMBER } else { '1' }
    $Now = Get-Date
    # Note: PE Version fields are UInt16; YYYY.MM.DD.BuildNum is valid for all modern years <= 65534
    $StampedVersion = '{0:yyyy}.{0:MM}.{0:dd}.{1}' -f $Now, $BuildNum
    # Strip leading zeros from month/day segments so MSBuild NuGet SemVer & FileVersion parsers accept e.g. 2026.12.21.1
    $StampedVersion = ($StampedVersion.Split('.') | ForEach-Object { [int]$_ }) -join '.'
    $VersionArgs = @(
        "-p:Version=$StampedVersion",
        "-p:AssemblyVersion=$StampedVersion",
        "-p:FileVersion=$StampedVersion"
    )
    Write-Host "[kWiz] Version stamp enabled: $StampedVersion" -ForegroundColor Cyan
}

$ScValue = if ($SelfContained.IsPresent) { 'true' } else { 'false' }
$PublishArgs = @(
    'publish',
    $ProjectFile,
    '-c', $Configuration,
    '-r', 'win-x64',
    '--self-contained', $ScValue,
    '-p:PublishSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-o', $StagingDir
)

if ($SelfContained.IsPresent) {
    $PublishArgs += '-p:IncludeNativeLibrariesForSelfExtract=true'
    $PublishArgs += '-p:EnableCompressionInSingleFile=true'
}

$PublishArgs += $VersionArgs

Write-Host "[kWiz] Publishing ($Configuration, win-x64, SelfContained=$ScValue)..." -ForegroundColor Cyan
& dotnet @PublishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# Copy deliverables from staging into clean dist root
Get-ChildItem -Path $StagingDir -File | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $ResolvedOut $_.Name) -Force
}
Remove-Item -Path $StagingDir -Recurse -Force

# Generate SHA-256 checksum manifest
$ChecksumFile = Join-Path $ResolvedOut 'checksums.sha256'
$Lines = New-Object System.Collections.Generic.List[string]

Get-ChildItem -Path $ResolvedOut -File |
    Where-Object { $_.Name -ne 'checksums.sha256' -and $_.Extension -ne '.old' } |
    Sort-Object Name |
    ForEach-Object {
        $Hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $Lines.Add("$Hash  $($_.Name)")
    }

[System.IO.File]::WriteAllLines($ChecksumFile, $Lines, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "[kWiz] Package ready at: $ResolvedOut" -ForegroundColor Green
Get-ChildItem -Path $ResolvedOut | Select-Object Name, Length | Format-Table -AutoSize
