param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProject = Join-Path $RepoRoot 'src\DefinetlyNotUsageMonitor.App\DefinetlyNotUsageMonitor.App.csproj'
$Dotnet = 'C:\Program Files\dotnet\dotnet.exe'

if (-not (Test-Path $Dotnet)) {
    $DotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $DotnetCmd) {
        throw "64-bit dotnet CLI not found at $Dotnet (and dotnet is not on PATH)"
    }
    $Dotnet = $DotnetCmd.Source
}

Push-Location $RepoRoot
try {
    & $Dotnet restore $AppProject
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed' }

    & $Dotnet build $AppProject -c $Configuration -p:Platform=x64 --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed' }
} finally {
    Pop-Location
}
