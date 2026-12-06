# check_probe.ps1 -- one-shot readiness check for WowsBAProbe
#
# Answers, in order:
#   1. is the probe file installed, and is it the expected version?
#   2. is PnFModsLoader.py non-empty (0-byte loader = mods silently skipped)?
#   3. is the game process running, and was it started AFTER Main.py was written?
#      -> if not, the game is still running old code and must be restarted
#   4. what did the probe log, and are there any result files?
#
# ASCII-only on purpose: Windows PowerShell 5.1 parses .ps1 as ANSI without a BOM.

param(
    [string]$GameRoot = 'J:\Games\World_of_Warships_CN360',
    [string]$GameVersion = '13357822'
)

$resMods = Join-Path $GameRoot "bin\$GameVersion\res_mods"
$probeDir = Join-Path $resMods 'PnFMods\WowsBAProbe'
$probePy = Join-Path $probeDir 'Main.py'
$loader = Join-Path $resMods 'PnFModsLoader.py'

Write-Host "==== WowsBAProbe readiness ===="
Write-Host ""

# ---- 1) installed? ----
if (-not (Test-Path $probePy)) {
    Write-Host "[X] Main.py NOT installed at $probePy"
    Write-Host "    run: powershell -ExecutionPolicy Bypass -File Tools\install_probe.ps1"
    exit 2
}
$probeItem = Get-Item $probePy
$probeMtime = $probeItem.LastWriteTime
Write-Host "[ok] Main.py  $($probeItem.Length) bytes   written $probeMtime"

# ---- 2) loader ----
if (-not (Test-Path $loader)) {
    Write-Host "[X] PnFModsLoader.py MISSING"
} elseif ((Get-Item $loader).Length -eq 0) {
    Write-Host "[X] PnFModsLoader.py is 0 bytes -> custom mods may be skipped"
    Write-Host "    run install_probe.ps1 to fix"
} else {
    Write-Host "[ok] PnFModsLoader.py  $((Get-Item $loader).Length) bytes"
}

# ---- 3) game process vs file time ----
$proc = Get-Process -Name 'WorldOfWarships*' -ErrorAction SilentlyContinue |
        Sort-Object StartTime -Descending | Select-Object -First 1
Write-Host ""
if (-not $proc) {
    Write-Host "[--] game not running -> safe to start it now"
} else {
    Write-Host "[..] game pid=$($proc.Id) started $($proc.StartTime)"
    if ($proc.StartTime -gt $probeMtime) {
        Write-Host "[ok] game started AFTER Main.py was written -> new code IS loaded"
    } else {
        Write-Host "[X] game started BEFORE Main.py was written -> OLD CODE IS RUNNING"
        Write-Host "    You must FULLY CLOSE the game (exit to desktop) and start it again."
        Write-Host "    Going back to port or re-entering a battle does NOT reload mods."
    }
}

# ---- 4) log + results ----
Write-Host ""
$logPath = Join-Path $probeDir 'probe_run.log'
if (Test-Path $logPath) {
    $first = Get-Content $logPath -TotalCount 1
    Write-Host "[..] log first line: $first"
    # accept any v6+ marker; older builds only said "loaded" with no version
    if ($first -match 'v([6-9]|[1-9][0-9])\s+loaded') {
        Write-Host "[ok] versioned build confirmed loaded ($($Matches[0]))"
    } else {
        Write-Host "[X] log has no v6+ marker -> the running process is old code"
    }
    Write-Host ""
    Write-Host "---- probe_run.log ----"
    Get-Content $logPath
    Write-Host "-----------------------"
} else {
    Write-Host "[--] no probe_run.log yet"
}

Write-Host ""
$results = Get-ChildItem $probeDir -File -Filter 'p*.json' -ErrorAction SilentlyContinue
if ($results) {
    Write-Host "[ok] $($results.Count) result file(s):"
    $results | Select-Object Name, Length, LastWriteTime |
        Sort-Object LastWriteTime | Format-Table -AutoSize
} else {
    Write-Host "[--] no p*.json result files yet (no battle captured with new code)"
}
