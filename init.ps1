# Initialize Elvi T3 Suites workspace (create directories, seed configs, build & publish).
param(
    [string]$ElviHome = $PSScriptRoot,
    [string]$RoleName = 'Default',
    [long]$OwnerId = 0,
    [long]$BotId = 0,
    [string]$OneBotWsUrl = 'ws://127.0.0.1:3001',
    [switch]$AllSuites,
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$env:ELVI_HOME = $ElviHome

Write-Host "Initializing Elvi T3 Suites in: $ElviHome"
$dirs = @(
    'Live',
    'Runtime\Emotes',
    'Runtime\Live2D',
    'Runtime\VITS',
    'Runtime\YuNet',
    'Runtime\SFace',
    'Runtime\Embed',
    'Storage\Global',
    "Storage\Character\$RoleName\Memory",
    'Storage\Backups',
    'Temp\Logs'
)
foreach ($d in $dirs) {
    New-Item -ItemType Directory -Path (Join-Path $ElviHome $d) -Force | Out-Null
}

# Seed supervisor.json from template if missing
$supTarget = Join-Path $ElviHome 'Storage\Global\supervisor.json'
if (-not (Test-Path $supTarget)) {
    Copy-Item (Join-Path $ElviHome 'templates\supervisor.example.json') $supTarget
    Write-Host "Seeded $supTarget"
}

if (-not $SkipBuild) {
    $targets = if ($AllSuites) {
        @('QQSuite', 'T3Bridge', 'EventSuite', 'WeatherSuite', 'BlackBoxSuite', 'SpeechSuite', 'PetSuite', 'VisionSuite', 'CamSuite')
    } else {
        @('QQSuite', 'T3Bridge', 'EventSuite', 'WeatherSuite')
    }
    foreach ($name in $targets) {
        $csproj = Join-Path $ElviHome "Suites\$name\Elvi.$name.csproj"
        $outDir = Join-Path $ElviHome "Live\$name"
        Write-Host "Publishing $name -> $outDir"
        dotnet publish $csproj -c Release -r win-x64 --self-contained false -o $outDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $name" }
        Set-Content -Path (Join-Path $outDir 'elvi.role') -Value $RoleName -Encoding UTF8
    }
}

Write-Host ""
Write-Host "Done. Next steps:"
Write-Host "  1. Configure Storage\Global\T3Bridge.json and Storage\Character\$RoleName\QQSuite.json"
if ($OwnerId -gt 0 -or $BotId -gt 0) {
    Write-Host "     (Provided hints: OwnerId=$OwnerId BotId=$BotId OneBotWsUrl=$OneBotWsUrl)"
}
Write-Host "  2. Merge templates\t3-mcp.example.json into your T3 Code MCP settings."
Write-Host "  3. Copy templates\AGENTS.md.example to your T3 workspace as AGENTS.md."
Write-Host "  4. Start supervisor: .\Scripts\elvi-supervisor.ps1"
