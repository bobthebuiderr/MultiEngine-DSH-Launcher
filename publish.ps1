[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\DSHLauncher.csproj'
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Project file not found: $project"
}

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    throw '.NET SDK was not found. Install the .NET 10 SDK, reopen PowerShell, and run publish.ps1 again.'
}

# Confirm that the SDK selected from this project directory supports net10.0.
# `dotnet --list-sdks` can show SDK 10 while a global.json still pins SDK 8,
# so check both the installed list and the SDK actually selected here.
$sdkList = & $dotnet.Source --list-sdks 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "Could not enumerate installed .NET SDKs: $sdkList"
}
$selectedSdk = (& $dotnet.Source --version 2>&1 | Out-String).Trim()
$selectedSdkMajor = 0
if ($selectedSdk -match '^(\d+)\.') { $selectedSdkMajor = [int]$Matches[1] }
if ($LASTEXITCODE -ne 0 -or $selectedSdkMajor -lt 10) {
    $installed = ($sdkList | Out-String).Trim()
    throw @"
This project targets net10.0-windows, but this directory selects .NET SDK '$selectedSdk'.
Installed SDKs:
$installed

Install the .NET 10 SDK or newer, or inspect/remove a global.json that pins an older SDK.
Check with: dotnet --list-sdks
"@
}

$arguments = @(
    'publish', $project,
    '--configuration', 'Release',
    '--runtime', $RuntimeIdentifier,
    '-p:PublishSingleFile=true',
    '-p:PublishReadyToRun=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)
if ($FrameworkDependent) {
    $arguments += @('--self-contained', 'false')
}
else {
    $arguments += @('--self-contained', 'true')
}

& $dotnet.Source @arguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$publishDirectory = Join-Path $PSScriptRoot "src\bin\Release\net10.0-windows\$RuntimeIdentifier\publish"
$exe = Join-Path $publishDirectory 'DSHLauncher.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    throw "Publish reported success, but DSHLauncher.exe was not found at $exe"
}
$distDir = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $distDir -Force | Out-Null
$portableExe = Join-Path $distDir 'DSHLauncher.exe'
Copy-Item -LiteralPath $exe -Destination $portableExe -Force
Write-Host "Published portable EXE: $portableExe" -ForegroundColor Green
