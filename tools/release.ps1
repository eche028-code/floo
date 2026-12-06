<#
.SYNOPSIS
Builds, signs and publishes a Floo release on GitHub.

.DESCRIPTION
Run it on the PC that holds the release key, from a clean checkout of main that matches
origin/main, after raising <Version> in Directory.Build.props. It runs the tests, builds
FlooInstall.exe, signs it, and creates the GitHub release "v<version>" with two files:
FlooInstall.exe and floo-update.json. Installed copies of Floo find it the next time they
check (when Floo opens, and every 6 hours) and install it when someone presses Update.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File tools\release.ps1 -Notes "Adds the Update button."
#>
param(
    [Parameter(Mandatory = $true)][string]$Notes,
    [string]$Repository = "eche028-code/floo",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# Windows PowerShell 5.1 turns a native program's stderr into a terminating error under
# "Stop", even when the program succeeds. Native programs are judged by exit code instead.
function Invoke-Step([string]$What, [scriptblock]$Command) {
    Write-Host "== $What"
    $ErrorActionPreference = "Continue"
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

function Test-Release([string]$Tag) {
    $ErrorActionPreference = "Continue"
    & $gh release view $Tag --repo $Repository 2>&1 | Out-Null
    return $LASTEXITCODE -eq 0
}

$gh = Join-Path $env:ProgramFiles "GitHub CLI\gh.exe"
if (-not (Test-Path $gh)) { $gh = (Get-Command gh -ErrorAction Stop).Source }

# A release must be exactly a commit that anyone can see.
if (git status --porcelain) { throw "There are uncommitted changes. Commit and push first: a release must match a pushed commit." }
Invoke-Step "Fetching origin" { git fetch origin main --quiet }
$head = (git rev-parse HEAD).Trim()
if ($head -ne (git rev-parse origin/main).Trim()) { throw "This checkout is not what origin/main has. Push main first." }

if (-not $SkipTests) {
    Invoke-Step "Running the tests" { dotnet test Floo.slnx -c Release --nologo -v q }
}

if (Test-Path build\app) { Remove-Item build\app -Recurse -Force }
$app = @("-c", "Release", "-r", "win-x64", "--self-contained", "true", "-p:DebugType=embedded",
         "-p:SatelliteResourceLanguages=en", "-o", "build/app", "--nologo", "-v", "q")
Invoke-Step "Building floo-host" { dotnet publish src/Floo.Host @app }
Invoke-Step "Building floo-viewer" { dotnet publish src/Floo.Viewer @app }
Invoke-Step "Building Floo" { dotnet publish src/Floo.App @app }
Invoke-Step "Building FlooInstall.exe" {
    dotnet publish src/Floo.Setup -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
        -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true -p:PackPayload=true -p:DebugType=embedded `
        -o publish --nologo -v q
}

$installer = Join-Path $root "publish\FlooInstall.exe"
$stamp = (Get-Item $installer).VersionInfo.ProductVersion
$version = $stamp.Split("+")[0]
if (-not $stamp.EndsWith($head)) { throw "The installer is stamped $stamp, not commit $head." }

if (Test-Release "v$version") { throw "v$version is already released. Raise <Version> in Directory.Build.props, commit, push and run this again." }

Invoke-Step "Signing Floo $version" {
    dotnet run --project tools/Floo.Release -c Release -- sign $installer --notes $Notes --out publish/floo-update.json
}
Invoke-Step "Checking the signature" {
    dotnet run --project tools/Floo.Release -c Release --no-build -- verify publish/floo-update.json $installer
}

Invoke-Step "Publishing v$version on GitHub" {
    & $gh release create "v$version" $installer publish/floo-update.json --repo $Repository --target $head `
        --title "Floo $version" --notes $Notes --latest
}

Write-Host ""
Write-Host "Released Floo $version. Installed copies offer it the next time they check: when Floo opens, and every 6 hours."
