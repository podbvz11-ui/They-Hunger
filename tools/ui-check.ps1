# Checks the multiplayer screen without a person: starts N game windows on the main menu (no AutoRun), then runs a
# timeline of steps and takes screenshots, so the UI can be judged from the images.
#   Steps: comma-separated "<seconds>:<instance>:<action>", timed from when all windows are on the main menu.
#     ui <command>   write uicmd[.iN].trigger (show, close, page N, refresh, host, hostlocal, join addr[:port], ready, start, chat text)
#     shot <name>    screenshot of that instance's window -> <OutDir>\<name>.png
#     kill           end that game process
#   powershell -ExecutionPolicy Bypass -File .\tools\ui-check.ps1 -Instances 2 -Steps "2:1:ui show,4:1:shot find" -OutDir C:\temp\ui
param(
    [int]$Instances = 1,
    [Parameter(Mandatory = $true)][string]$Steps,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }),
    [int]$MenuWaitSec = 35,
    # Extra ini settings, e.g. "Settlements=true"
    [string]$Extra = ""
)
$ErrorActionPreference = "Stop"
$mod = Join-Path $GameDir "Mods\TheyHunger"
$ini = Join-Path $mod "TheyHunger.ini"
$backup = "$ini.before-ui-check"
$exe = Join-Path $GameDir "TheyAreBillions.exe"
New-Item -ItemType Directory -Force $OutDir | Out-Null

function Get-GameProcesses { @(Get-Process TheyAreBillions -ErrorAction SilentlyContinue | Sort-Object StartTime) }
if ((Get-GameProcesses).Count -gt 0) { throw "The game is already running. Close it first." }
. (Join-Path $PSScriptRoot "dll-check.ps1")
Assert-ModDllLoads $GameDir

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace TabMpUi -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
public struct RECT { public int L, T, R, B; }
'@
[TabMpUi.Win]::SetProcessDPIAware() | Out-Null # else a scaled display (150%) gives cropped screenshots

# The mod writes instance[.iN].pid at start: "instance N" is the game process with that id.
function Get-InstanceProcess([int]$n) {
    $suffix = if ($n -eq 1) { "" } else { ".i$n" }
    $file = Join-Path $mod "instance$suffix.pid"
    if (-not (Test-Path $file)) { return $null }
    $id = [int](Get-Content $file -Raw).Trim()
    Get-Process -Id $id -ErrorAction SilentlyContinue
}

# Dialogs of the game windows (the mod loader's questions, error boxes) are answered and logged to <OutDir>\dialogs.log.
. (Join-Path $PSScriptRoot "dialog-guard.ps1")
function Clear-CrashFlag { Clear-LoaderCrashFlag $GameDir }
$dialogLog = Join-Path $OutDir "dialogs.log"
if (Test-Path $dialogLog) { Remove-Item $dialogLog }

function Save-Shot($proc, [string]$name) {
    $proc.Refresh()
    $h = $proc.MainWindowHandle
    # PrintWindow with PW_RENDERFULLCONTENT (2) draws the window itself, also when another window covers it.
    $r = New-Object TabMpUi.Win+RECT
    [TabMpUi.Win]::GetWindowRect($h, [ref]$r) | Out-Null
    $w = $r.R - $r.L; $hgt = $r.B - $r.T
    $bmp = New-Object Drawing.Bitmap $w, $hgt
    $g = [Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    [TabMpUi.Win]::PrintWindow($h, $hdc, 2) | Out-Null
    $g.ReleaseHdc($hdc)
    $g.Dispose()
    $small = New-Object Drawing.Bitmap $bmp, ([int]($w * 0.6)), ([int]($hgt * 0.6))
    $file = Join-Path $OutDir "$name.png"
    $small.Save($file)
    Write-Host "shot $file"
}

Copy-Item $ini $backup -Force
# The game saves its options on exit (a TestBackground window does not, but a run with TestBackground=false does).
$gameConfig = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Configuration.txt"
$gameConfigBackup = "$gameConfig.before-ui-check"
if ((Test-Path $gameConfig) -and -not (Test-Path $gameConfigBackup)) { Copy-Item $gameConfig $gameConfigBackup }
try {
    $lines = [Collections.Generic.List[string]](Get-Content $backup)
    # TestBackground: silent background windows (windowed 1280x720, never activated, no sound); "TestBackground=false" in -Extra to watch.
    $set = [ordered]@{ AutoRun = ""; ModeSequence = ""; NetMode = "off"; AutoSession = "off"; SteamHost = ""; TestSaveFolder = "true"; TestBackground = "true" }
    foreach ($pair in ($Extra -split ";" | Where-Object { $_.Trim() })) { $k, $v = $pair -split "=", 2; $set[$k.Trim()] = $v.Trim() }
    foreach ($key in $set.Keys) {
        $line = "$key = $($set[$key])"
        $i = $lines.FindIndex([Predicate[string]] { param($l) $l -match "^\s*$key\s*=" })
        if ($i -ge 0) { $lines[$i] = $line } else { $lines.Add($line) }
    }
    [IO.File]::WriteAllLines($ini, $lines)
    Get-ChildItem $mod -Filter "*.trigger" -ErrorAction SilentlyContinue | Remove-Item
    Start-DialogGuard $dialogLog | Out-Null # ends by itself with this script

    for ($k = 1; $k -le $Instances; $k++) {
        Clear-CrashFlag
        if ($k -eq 1) { Start-Process "steam://rungameid/644930" }
        else { $env:SteamAppId = "644930"; $env:SteamGameId = "644930"; Start-Process -FilePath $exe -WorkingDirectory $GameDir }
        $deadline = (Get-Date).AddSeconds(120)
        while ((Get-GameProcesses).Count -lt $k -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 1 }
        Start-Sleep -Seconds 8
    }
    Write-Host "waiting $MenuWaitSec s for the main menu"
    Start-Sleep -Seconds $MenuWaitSec

    $start = Get-Date
    $list = foreach ($s in ($Steps -split ",")) {
        $sec, $inst, $action = $s.Trim() -split ":", 3
        [pscustomobject]@{ At = [double]$sec; Instance = [int]$inst; Action = $action }
    }
    foreach ($step in ($list | Sort-Object At)) {
        $wait = $step.At - ((Get-Date) - $start).TotalSeconds
        if ($wait -gt 0) { Start-Sleep -Milliseconds ([int]($wait * 1000)) }
        $proc = Get-InstanceProcess $step.Instance
        if (-not $proc) { Write-Host "instance $($step.Instance) not running"; continue }
        $verb, $rest = $step.Action -split " ", 2
        switch ($verb) {
            "ui" {
                $suffix = if ($step.Instance -eq 1) { "" } else { ".i$($step.Instance)" }
                Add-Content (Join-Path $mod "uicmd$suffix.trigger") $rest
                Write-Host ("{0,5:N1}s instance {1}: ui {2}" -f ((Get-Date) - $start).TotalSeconds, $step.Instance, $rest)
            }
            "shot" { Save-Shot $proc $rest }
            "kill" { $proc.Kill() }
        }
    }
}
finally {
    Stop-TestGames $GameDir # a normal exit: no "did not shut down normally" question at the next start
    Copy-Item $backup $ini -Force
    Remove-Item $backup
    if (Test-Path $gameConfigBackup) { Copy-Item $gameConfigBackup $gameConfig -Force; Remove-Item $gameConfigBackup }
    Clear-CrashFlag
    Get-ChildItem $mod -Filter "*.trigger" -ErrorAction SilentlyContinue | Remove-Item
    Write-Host "ini restored"
    if (Test-Path $dialogLog) { Write-Host "dialogs:"; Get-Content $dialogLog | ForEach-Object { Write-Host "  $_" } }
}
