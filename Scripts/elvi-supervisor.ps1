# Generic T3-lifecycle-bound supervisor for Elvi T3 Suites.
# Reads suite definitions from $ELVI_HOME\Storage\Global\supervisor.json if present.
param(
    [string]$ElviHome = $(if ($env:ELVI_HOME) { $env:ELVI_HOME } else { Split-Path -Parent $PSScriptRoot }),
    [int]$IntervalSeconds = 5,
    [string]$HostProcessName = 'T3 Code (Beta)'
)

$ErrorActionPreference = 'Continue'
$env:ELVI_HOME = $ElviHome
$LiveRoot = Join-Path $ElviHome 'Live'
$LogDir = Join-Path $ElviHome 'Temp\Logs'
$LogFile = Join-Path $LogDir 'supervisor.log'
$CfgFile = Join-Path $ElviHome 'Storage\Global\supervisor.json'
New-Item -ItemType Directory -Path $LogDir -Force | Out-Null

function Write-Log([string]$msg) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $msg"
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
}

$suites = @(
    @{ LiveDir = 'QQSuite';      Exe = 'Elvi.QQSuite.exe';      Port = 18767 },
    @{ LiveDir = 'WeatherSuite'; Exe = 'Elvi.WeatherSuite.exe'; Port = 18771 },
    @{ LiveDir = 'EventSuite';   Exe = 'Elvi.EventSuite.exe';   Port = 18772 },
    @{ LiveDir = 'T3Bridge';     Exe = 'Elvi.T3Bridge.exe';     Port = 18776 }
)

if (Test-Path $CfgFile) {
    try {
        $cfg = Get-Content $CfgFile -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($cfg.HostProcessName) { $HostProcessName = $cfg.HostProcessName }
        if ($cfg.Suites) {
            $suites = @()
            foreach ($s in $cfg.Suites) {
                $suites += @{ LiveDir = $s.LiveDir; Exe = $s.Exe; Port = [int]$s.Port; Enabled = ($s.Enabled -ne $false) }
            }
        }
    } catch {
        Write-Log "Failed to load supervisor.json: $($_.Exception.Message)"
    }
}

function Test-PortHealth([int]$port) {
    try {
        $r = Invoke-RestMethod -Uri "http://127.0.0.1:$port/health" -TimeoutSec 2
        return [bool]$r.ok
    } catch {
        return $false
    }
}

function Start-SuiteHidden([string]$workDir, [string]$exeName) {
    $exePath = Join-Path $workDir $exeName
    if (-not (Test-Path $exePath)) { return }
    $si = New-CimInstance -ClassName Win32_ProcessStartup -Property @{ ShowWindow = [uint16]0 } -ClientOnly
    Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = "`"$exePath`""
        CurrentDirectory = $workDir
        ProcessStartupInformation = $si
    } | Out-Null
}

function Stop-AllSuites {
    foreach ($s in $suites) {
        $dir = Join-Path $LiveRoot $s.LiveDir
        Get-CimInstance Win32_Process | Where-Object {
            $_.ExecutablePath -and $_.ExecutablePath.StartsWith($dir, [StringComparison]::OrdinalIgnoreCase)
        } | ForEach-Object {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
}

# Single instance guard
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Global\ElviT3SuitesSupervisor', [ref]$createdNew)
if (-not $createdNew) {
    Write-Log 'Another supervisor instance is already running. Exiting.'
    exit 0
}

Write-Log "Supervisor started. ELVI_HOME=$ElviHome Host=$HostProcessName"
try {
    while ($true) {
        $hostAlive = [bool](Get-Process -Name $HostProcessName -ErrorAction SilentlyContinue)
        if (-not $hostAlive) {
            Write-Log "Host process '$HostProcessName' exited. Stopping all suites."
            Stop-AllSuites
            break
        }

        foreach ($s in $suites) {
            if ($s.ContainsKey('Enabled') -and -not $s.Enabled) { continue }
            $workDir = Join-Path $LiveRoot $s.LiveDir
            $exePath = Join-Path $workDir $s.Exe
            if (-not (Test-Path $exePath)) { continue }
            if (-not (Test-PortHealth -port $s.Port)) {
                Write-Log "Suite $($s.LiveDir) (:$($s.Port)) unhealthy -> launching."
                Start-SuiteHidden -workDir $workDir -exeName $s.Exe
            }
        }
        Start-Sleep -Seconds $IntervalSeconds
    }
} finally {
    $mutex.ReleaseMutex() | Out-Null
    $mutex.Dispose()
    Write-Log 'Supervisor stopped.'
}
