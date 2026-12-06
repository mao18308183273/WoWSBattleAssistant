# install_probe.ps1 -- install WowsBAProbe into the game (safe to re-run)
#
# Why: installing a mod pack (Aslain / ModForge / TTaroModUtils) rebuilds res_mods
# and wipes custom mods. This script restores ours in one command.
#
# NOTE: messages are ASCII-only on purpose. Windows PowerShell 5.1 reads .ps1 as
# ANSI unless the file has a BOM, so non-ASCII text here breaks parsing.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File Tools\install_probe.ps1
#   powershell -ExecutionPolicy Bypass -File Tools\install_probe.ps1 -GameVersion 13357822

param(
    [string]$GameRoot = 'J:\Games\World_of_Warships_CN360',
    # 留空 = 自动探测：取 bin\ 下「存在 res_mods 且修改时间最新」的版本目录。
    # 之前写死 13357822，游戏升到 13533442 后探针装进了旧目录，实时数据全空还不报错。
    [string]$GameVersion = '',
    [switch]$Clean
)

# ---- 自动探测当前游戏版本 ----
if ([string]::IsNullOrWhiteSpace($GameVersion)) {
    $binDir = Join-Path $GameRoot 'bin'
    if (Test-Path $binDir) {
        $cands = Get-ChildItem $binDir -Directory |
            Where-Object { $_.Name -match '^\d+$' -and (Test-Path (Join-Path $_.FullName 'res_mods')) } |
            Sort-Object LastWriteTime -Descending
        if ($cands.Count -gt 0) {
            $GameVersion = $cands[0].Name
        }
    }
    if ([string]::IsNullOrWhiteSpace($GameVersion)) {
        Write-Host "[x] cannot auto-detect game version under $binDir"
        Write-Host "    pass -GameVersion <number> explicitly"
        exit 1
    }
    Write-Host "[i] auto-detected game version: $GameVersion"
}

$ErrorActionPreference = 'Stop'

$src = Join-Path $PSScriptRoot '..\GameMods\WowsBAProbe\Main.py'
if (-not (Test-Path $src)) {
    Write-Host "[x] source not found: $src"
    exit 1
}

$resMods = Join-Path $GameRoot "bin\$GameVersion\res_mods"
if (-not (Test-Path $resMods)) {
    Write-Host "[x] res_mods not found: $resMods"
    Write-Host "    check -GameRoot / -GameVersion"
    exit 1
}

# 1) the probe mod itself
$dstDir = Join-Path $resMods 'PnFMods\WowsBAProbe'
New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
Copy-Item $src (Join-Path $dstDir 'Main.py') -Force

# 2) PnFModsLoader.py -- activation switch.
#    Observed: some mod-pack installers leave this file at 0 bytes.
#    A 0-byte loader is a common reason custom mods silently do not load.
$loader = Join-Path $resMods 'PnFModsLoader.py'
$len = 0
if (Test-Path $loader) { $len = (Get-Item $loader).Length }
if ($len -eq 0) {
    Set-Content -Path $loader -Value '# ModsAPI activation' -Encoding ASCII
    Write-Host "[!] PnFModsLoader.py was empty/missing -> wrote activation stub"
}

# 3) archive previous probe output instead of deleting it.
#    Deleting was a mistake: a reinstall wiped a whole captured battle before it
#    could be analysed. Old files are now moved to _archive\<timestamp>\.
#    Use -Clean to really delete them.
$archiveRoot = Join-Path $dstDir '_archive'
if ($Clean) {
    Get-ChildItem $dstDir -File | Where-Object { $_.Name -ne 'Main.py' } |
        Remove-Item -Force -ErrorAction SilentlyContinue
    Write-Host "[!] -Clean: previous output deleted"
} else {
    $old = Get-ChildItem $dstDir -File | Where-Object { $_.Name -ne 'Main.py' }
    if ($old) {
        $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
        $dest = Join-Path $archiveRoot $stamp
        New-Item -ItemType Directory -Force -Path $dest | Out-Null
        $old | Move-Item -Destination $dest -Force
        Write-Host "[i] archived $($old.Count) previous file(s) -> _archive\$stamp"
    }
}

$f = Get-Item (Join-Path $dstDir 'Main.py')
Write-Host ""
Write-Host "[ok] WowsBAProbe installed"
Write-Host "     path: $($f.FullName)"
Write-Host "     size: $($f.Length) bytes"
Write-Host "     time: $($f.LastWriteTime)"
Write-Host ""
Write-Host "Mods load only at game startup. RESTART THE GAME, then play one battle."
Write-Host "Output files will be named p<HHMMSS>_t15_pos.json etc."
