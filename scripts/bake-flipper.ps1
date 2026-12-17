param(
    [string]$OutputDirectory,
    [string]$UfbtHome = $env:UFBT_HOME
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = $PSScriptRoot
}

if (-not (Test-Path $OutputDirectory)) {
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
}
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path

$FlipperSource = Join-Path $RepoRoot 'flipper'
$StagingDir = Join-Path $OutputDirectory '.staging'

if (Test-Path $StagingDir) {
    Remove-Item -Recurse -Force $StagingDir
}
New-Item -ItemType Directory -Path $StagingDir -Force | Out-Null

try {
    Copy-Item "$FlipperSource\*" -Destination $StagingDir -Recurse -Force
    Push-Location $StagingDir
    try {
        if ($UfbtHome) {
            $env:UFBT_HOME = $UfbtHome
            $ToolchainPython = Join-Path $UfbtHome 'toolchain\x86_64-windows\python'
            if (Test-Path $ToolchainPython) {
                $env:PATH = "$ToolchainPython;$env:PATH"
            }
        }
        uv tool run --python 3.11 --from ufbt ufbt
        if ($LASTEXITCODE -ne 0) { throw 'ufbt build failed' }

        $BuiltFap = Join-Path $StagingDir 'dist\dnu_monitor.fap'
        if (-not (Test-Path $BuiltFap)) {
            throw "Expected .fap was not produced at $BuiltFap"
        }

        Copy-Item $BuiltFap -Destination (Join-Path $OutputDirectory 'dnu_monitor.fap') -Force
        Write-Host "Baked Flipper app to $(Join-Path $OutputDirectory 'dnu_monitor.fap')"
    } finally {
        Pop-Location
    }
} finally {
    if (Test-Path $StagingDir) {
        Remove-Item -Recurse -Force $StagingDir
    }
}
