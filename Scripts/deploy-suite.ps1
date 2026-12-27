# Generic build & deploy script for a single Elvi T3 Suite.
# Supports single-source workflow: publish from this repo directly into a separate $TargetLiveRoot.
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('QQSuite', 'T3Bridge', 'EventSuite', 'WeatherSuite', 'BlackBoxSuite', 'SpeechSuite', 'PetSuite', 'VisionSuite', 'CamSuite')]
    [string]$Name,
    [string]$TargetLiveDir = '',
    [string]$RoleName = '',
    [int]$HealthPort = 0,
    [switch]$SelfContained,
    [switch]$SkipSelfTest,
    [switch]$NoStop
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Csproj = Join-Path $RepoRoot "Suites\$Name\Elvi.$Name.csproj"
if (-not (Test-Path $Csproj)) { throw "Project not found: $Csproj" }

if ([string]::IsNullOrWhiteSpace($TargetLiveDir)) {
    $elviHome = if ($env:ELVI_HOME) { $env:ELVI_HOME } else { $RepoRoot }
    $TargetLiveDir = Join-Path $elviHome "Live\$Name"
}
$ExeName = "Elvi.$Name.exe"
$ExePath = Join-Path $TargetLiveDir $ExeName

# Stop running instance inside target directory only
if (-not $NoStop -and (Test-Path $TargetLiveDir)) {
    $normDir = [IO.Path]::GetFullPath($TargetLiveDir).TrimEnd('\') + '\'
    $running = Get-CimInstance Win32_Process | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.StartsWith($normDir, [StringComparison]::OrdinalIgnoreCase)
    }
    foreach ($p in $running) {
        Write-Host "Stopping PID $($p.ProcessId): $($p.Name)"
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($running) { Start-Sleep -Seconds 1 }
}

$stageDir = Join-Path ([IO.Path]::GetTempPath()) ("elvi-deploy-$Name-" + [Guid]::NewGuid().ToString('N'))
try {
    $scArg = if ($SelfContained) { 'true' } else { 'false' }
    Write-Host "Publishing $Name (Release, self-contained=$scArg)..."
    dotnet publish $Csproj -c Release -r win-x64 --self-contained $scArg -o $stageDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Name" }

    if (-not $SkipSelfTest) {
        $stageExe = Join-Path $stageDir $ExeName
        Write-Host "Running self-test: $stageExe --self-test"
        & $stageExe --self-test
        if ($LASTEXITCODE -ne 0) { throw "Self-test failed for $Name; target was NOT overwritten." }
    }

    New-Item -ItemType Directory -Path $TargetLiveDir -Force | Out-Null
    robocopy $stageDir $TargetLiveDir /E /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

    if (-not [string]::IsNullOrWhiteSpace($RoleName)) {
        Set-Content -Path (Join-Path $TargetLiveDir 'elvi.role') -Value $RoleName -Encoding UTF8
    }

    Write-Host "Deployed $Name -> $TargetLiveDir"
    if ($HealthPort -gt 0) {
        Write-Host "Waiting up to 12s for http://127.0.0.1:$HealthPort/health (via supervisor or manual launch)..."
        for ($i = 0; $i -lt 12; $i++) {
            try {
                $r = Invoke-RestMethod -Uri "http://127.0.0.1:$HealthPort/health" -TimeoutSec 2
                if ($r.ok) {
                    Write-Host "Health OK on :$HealthPort"
                    return
                }
            } catch {}
            Start-Sleep -Seconds 1
        }
        Write-Host "Note: :$HealthPort did not respond within 12s (ensure supervisor or suite is started)."
    }
} finally {
    if (Test-Path $stageDir) {
        Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
