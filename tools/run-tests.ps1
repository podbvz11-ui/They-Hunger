# Unattended determinism test. Starts the game in batches; the mod's AutoRun loads the savegame,
# unpauses, records and closes the game. With -Parallel N each batch runs N instances at the same time
# (each instance claims its own slot, log, savegame copy and run folder).
# Requires in Mods\TheyHunger\TheyHunger.ini:
#   AutoRun = <savegame>, RestoreSaveOnStart = <savegame>,
#   ModeSequence = one entry per batch (each instance keeps its own progress), e.g. MP,MP
# Resets the ModeSequence state, moves old runs aside, and compares all new runs pairwise.
#
#   .\tools\run-tests.ps1 -Runs 2 -Label round5             # 2 runs, one after the other
#   .\tools\run-tests.ps1 -Runs 1 -Parallel 2 -Label par     # 2 instances at the same time
#   -Actions "20:1:Space,25:2:Space,40:1:Space,70:2:Kill"   # scripted test steps, see Invoke-Actions
param(
    [int]$Runs = 2,
    [int]$Parallel = 1,
    [string]$Label = "",
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }),
    [int]$StartTimeoutSec = 180,
    [int]$RunTimeoutSec = 420,
    # Comma-separated "<seconds>:<instance>:<action>", timed from the moment every instance's heartbeat
    # says Running. Actions: Space (post a Space key press to that window; the game drops keys of a window without
    # focus, so it does nothing in a TestBackground window: use PauseKey), PauseKey (the mod treats a trigger file as a pause key press), Kill (end that process), Close (close
    # that window normally; the game saves on exit), SaveTest (host: Esc menu, Save), ExitTest (Exit (no save), then checks the save folder), ChatTest, PingTest, Shot, Freeze, UiTest, QueueTest, DemolishTest, CanarySave-<name> (single-player: save as <name>).
    # Instance k is the k-th game process started in the batch.
    [string]$Actions = "",
    [string]$Save = "alphabeta12",
    [string]$Replay = "",
    # Extra ini settings for this run, e.g. "AutoSession=auto;NetMode=off;TestCameraFollowSelection=true"
    [string]$Extra = "",
    # Experiments: environment variables for the game processes, e.g. "COMPlus_gcServer=1". Then every instance is
    # started directly (not through Steam), so they reach it.
    [string]$Env = ""
)
$ErrorActionPreference = "Stop"
foreach ($kv in ($Env -split ";" | Where-Object { $_.Trim() })) { $k, $v = $kv -split "=", 2; Set-Item -Path "env:$($k.Trim())" -Value $v; Write-Host "env $($k.Trim())=$v" }
$mod = Join-Path $GameDir "Mods\TheyHunger"
$runsDir = Join-Path $mod "runs"
$exe = Join-Path $GameDir "TheyAreBillions.exe"

function Get-GameProcesses { @(Get-Process TheyAreBillions -ErrorAction SilentlyContinue) }

# Watchdog nudge: the game renders only on WM_PAINT and a run can stall without input. Post a synthetic
# mouse move to the game window (does not move the real cursor, does not activate the window).
Add-Type -Namespace TabMp -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
'@
$script:nudges = 0

# Scripted test steps (-Actions), each reported with Write-Note.
$script:actionList = @()
foreach ($a in ($Actions -split "," | Where-Object { $_.Trim() })) {
    $sec, $inst, $what = $a.Trim() -split ":", 3
    $script:actionList += [pscustomobject]@{ At = [int]$sec; Instance = [int]$inst; What = $what; Done = $false }
}
function Invoke-Actions([double]$sinceRunning) {
    foreach ($a in $script:actionList) {
        if ($a.Done -or $sinceRunning -lt $a.At) { continue }
        $a.Done = $true
        # The mod writes instance[.iN].pid: "instance N" is that process (the Steam-started one is not the first).
        $pidFile = Join-Path $mod ("instance" + $(if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }) + ".pid")
        $proc = if (Test-Path $pidFile) { Get-Process -Id ([int](Get-Content $pidFile -Raw).Trim()) -ErrorAction SilentlyContinue } else { $null }
        if (-not $proc) { Write-Note "ACTION $($a.What) on instance $($a.Instance): not running"; continue }
        switch ($a.What) {
            "Space" {
                [TabMp.Native]::PostMessage($proc.MainWindowHandle, 0x0100, [IntPtr]0x20, [IntPtr]0x00390001) | Out-Null # WM_KEYDOWN VK_SPACE
                [TabMp.Native]::PostMessage($proc.MainWindowHandle, 0x0101, [IntPtr]0x20, [IntPtr]0xC0390001L) | Out-Null # WM_KEYUP
            }
            "Kill" { $proc.Kill() }
            "Close" { $proc.CloseMainWindow() | Out-Null } # a normal exit: the game saves first (host: "host saved" message)
            "Shot" { # screenshot of that window into runs\shot-<instance>-<seconds>.png
                Add-Type -AssemblyName System.Drawing
                Add-Type -Namespace TabMpShot -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
public struct RECT { public int L, T, R, B; }
'@ -ErrorAction SilentlyContinue
                [TabMpShot.Win]::SetProcessDPIAware() | Out-Null # else a scaled display (150%) gives a cropped shot
                $r = New-Object TabMpShot.Win+RECT
                [TabMpShot.Win]::GetWindowRect($proc.MainWindowHandle, [ref]$r) | Out-Null
                $bmp = New-Object Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
                $g = [Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
                [TabMpShot.Win]::PrintWindow($proc.MainWindowHandle, $hdc, 2) | Out-Null
                $g.ReleaseHdc($hdc); $g.Dispose()
                New-Item -ItemType Directory -Force $runsDir | Out-Null
                $bmp.Save((Join-Path $runsDir ("shot-{0}-{1}.png" -f $a.Instance, $a.At))); $bmp.Dispose()
            }
            "UiTest" { # file trigger read by the mod (Determinism/UiTest.cs): checks the local command UI
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "uitest$suffix.trigger") ""
            }
            "DemolishTest" { # file trigger read by the mod (UI/DemolishConfirm.cs): the question before demolishing more than 3 buildings
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "demolishtest$suffix.trigger") ""
            }
            "Freeze" { # file trigger read by the mod (Determinism/UiTest.cs): the main thread hangs 60 s, network stays up
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "freeze$suffix.trigger") ""
            }
            "QueueTest" { # file trigger read by the mod (Determinism/UiTest.cs): train, then cancel via the queue icon
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "queuetest$suffix.trigger") ""
            }
            "GroupChaseTest" { # file trigger read by the mod (Determinism/UiTest.cs): local control group + Chase
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "groupchasetest$suffix.trigger") ""
            }
            "ArmyTest" { # file trigger read by the mod (Determinism/UiTest.cs): army buttons, F2, control groups and the
                # wonder window take only this window's own settlement (needs army units in both settlements: TestSpawnUnits)
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "armytest$suffix.trigger") ""
            }
            "BuildMenuTest" { # file trigger read by the mod (Determinism/UiTest.cs): own build menu, hover, placement
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "buildmenutest$suffix.trigger") ""
            }
            "EnergyAreaTest" { # file trigger read by the mod (Determinism/UiTest.cs): energy areas of settlements are exclusive
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "energyareatest$suffix.trigger") ""
            }
            "EnergyOverlayTest" { # file trigger (Determinism/UiTest.cs): ~8 s in build mode with the camera between the
                # starts; the other settlements' energy areas must show in their colour (UI.EnergyOverlays): add a Shot ~3 s later
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "energyoverlaytest$suffix.trigger") ""
            }
            "MercTest" { # file trigger read by the mod (Determinism/UiTest.cs): the Inn hires the clicked mercenary
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "merctest$suffix.trigger") ""
            }
            "WallTest" { # file trigger read by the mod (Determinism/UiTest.cs): walls on top of each other, ghosts while paused
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "walltest$suffix.trigger") ""
            }
            { $_ -match '^RemoteGhostTest(-(\w+))?$' } { # file trigger (Determinism/UiTest.cs): this window places a building
                # for the teammates' ghosts (UI.PendingBuildGhosts); RemoteGhostTest-occupied places it on the Command Center
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                $mode = ($a.What -split '-', 2)[1] # $Matches of the switch condition does not reach this block
                Set-Content (Join-Path $mod "remoteghosttest$suffix.trigger") $(if ($mode) { $mode } else { "" })
            }
            { $_ -match '^RemoteGhostCheck(-(\w+))?$' } { # file trigger (Determinism/UiTest.cs): this window checks a teammate's
                # ghost: shows now, then goes once the game runs; -applied (default), -expired or -none (versus)
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                $expect = ($a.What -split '-', 2)[1]
                Set-Content (Join-Path $mod "remoteghostcheck$suffix.trigger") $(if ($expect) { $expect } else { "" })
            }
            "GiftTest" { # file trigger read by the mod (Determinism/UiTest.cs): place a mayor's gift while paused
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "gifttest$suffix.trigger") ""
            }
            "PingTest" { # file trigger read by the mod (UI/MapPing.cs): ping the selected entity's cell
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "pingtest$suffix.trigger") ""
            }
            "ChatTest" { # file trigger read by the mod (UI/InGameChat.cs): Enter, type a line, Enter
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "chattest$suffix.trigger") ""
            }
            "TeamChatTest" { # like ChatTest, but sends "/t team hello" (versus team channel) without typing
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "chattest$suffix.trigger") "/t team hello from instance $($a.Instance)"
            }
            "EscTest" { # file trigger read by the mod (UI/SaveButton.cs): the Esc menu stays open for 10 s; ticks must go on
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "esctest$suffix.trigger") ""
            }
            "ExitTest" { # file trigger read by the mod (UI/SaveButton.cs): this window leaves with Exit (no save); checks the save folder
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "exittest$suffix.trigger") ""
            }
            "SaveTest" { # file trigger read by the mod (UI/SaveButton.cs): host opens the Esc menu and presses Save
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "savetest$suffix.trigger") ""
            }
            { $_ -match '^CanarySave(-(.+))?$' } { # file trigger read by the mod (UI/CanaryCheck.cs): a single-player game saves
                # itself as that name (default zz-canary-sp), for test-programme.ps1's canary saves
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                $name = ($a.What -split '-', 2)[1]
                Set-Content (Join-Path $mod "canarysave$suffix.trigger") $(if ($name) { $name } else { "" })
            }
            { $_ -match '^Ui-(.+)$' } { # one ui-check command (UI/MultiplayerMenu.cs RunTestCommand), "_" for a space: Ui-key_F1
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "uicmd$suffix.trigger") ((($a.What -split '-', 2)[1]) -replace '_', ' ')
            }
            "PauseKey" { # file trigger read by the mod (PauseVote); works for a Steam-started instance too
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                Set-Content (Join-Path $mod "pausekey$suffix.trigger") ""
            }
            { $_ -match '^Hover-(\d+)-(\d+)$' } { # file trigger read by the mod (UI/HoverTest.cs): mouse at x%,y% for 4 s
                # (the game reads the real cursor, and only in a focused window; the mod stands in for it)
                $suffix = if ($a.Instance -eq 1) { "" } else { ".i$($a.Instance)" }
                $pct = $a.What -split '-' # $Matches of the switch condition does not reach this block
                Set-Content (Join-Path $mod "hovertest$suffix.trigger") "$($pct[1]),$($pct[2])"
            }
            default { Write-Note "ACTION unknown: $($a.What)"; continue }
        }
        Write-Note ("ACTION at {0:N0} s: {1} on instance {2} (pid {3})" -f $sinceRunning, $a.What, $a.Instance, $proc.Id)
    }
}

# Native Windows dialogs of the game processes (#32770), e.g. the mod loader's "the game did not exit
# normally, disable all mods?" prompt, which waits for an answer before the game even starts.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace TabMp {
public static class Dialogs {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
    static string Txt(IntPtr h) { var s = new StringBuilder(2048); GetWindowText(h, s, 2048); return s.ToString(); }

    /// Returns "title | text" of every visible dialog owned by one of the pids. When the text matches
    /// mustContain and a button is labelled like one of answers, that button is clicked ("CLICKED x: ...").
    public static string[] Handle(int[] pids, string mustContain, string[] answers) {
        var result = new List<string>();
        var wanted = new HashSet<uint>();
        foreach (int p in pids) wanted.Add((uint)p);
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (!wanted.Contains(pid) || !IsWindowVisible(h) || Cls(h) != "#32770") return true;
            var text = new StringBuilder();
            var buttons = new List<KeyValuePair<IntPtr, string>>();
            EnumChildWindows(h, (c, l2) => {
                string t = Txt(c);
                if (Cls(c) == "Button") buttons.Add(new KeyValuePair<IntPtr, string>(c, t.Replace("&", "").Trim()));
                else if (t.Length > 0) text.Append(t).Append(' ');
                return true;
            }, IntPtr.Zero);
            string all = Txt(h) + " | " + text.ToString().Trim();
            string clicked = null;
            if (all.IndexOf(mustContain, StringComparison.OrdinalIgnoreCase) >= 0)
                foreach (var b in buttons)
                    foreach (string a in answers)
                        if (clicked == null && string.Equals(b.Value, a, StringComparison.OrdinalIgnoreCase)) {
                            PostMessage(b.Key, 0x00F5, IntPtr.Zero, IntPtr.Zero); // BM_CLICK
                            clicked = b.Value;
                        }
            result.Add(clicked != null ? "CLICKED " + clicked + ": " + all : all);
            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }
}
}
'@
$script:seenDialogs = @{}

# The mod loader asks to disable all mods when the previous game did not exit normally (it sets
# LastGameExitedNormally = false while a game runs, so a second instance would always ask). Answer it
# ourselves: never disable the mods. Any other dialog is reported once as an ERROR.
function Watch-Dialogs {
    $pids = [int[]]@(Get-GameProcesses | ForEach-Object { $_.Id })
    if ($pids.Count -eq 0) { return }
    foreach ($d in [TabMp.Dialogs]::Handle($pids, "mod", [string[]]@("No", "Nee"))) {
        if ($d.StartsWith("CLICKED")) { Write-Note "DIALOG answered: $d"; continue }
        if (-not $script:seenDialogs.ContainsKey($d)) { $script:seenDialogs[$d] = $true; Write-Note "ERROR dialog open: $d" }
    }
}

function Clear-CrashFlag {
    $loaderConfig = Join-Path $GameDir "Mods\ModLoaderConfig.json"
    if (-not (Test-Path $loaderConfig)) { return }
    $json = Get-Content $loaderConfig -Raw
    if ($json -match '"LastGameExitedNormally"\s*:\s*false') {
        [IO.File]::WriteAllText($loaderConfig, ($json -replace '("LastGameExitedNormally"\s*:\s*)false', '${1}true'))
    }
}

# Progress notes also go to a log file, so a monitor can follow the run live.
$progressLog = Join-Path $mod "run-tests.progress.log"
function Write-Note([string]$msg) {
    $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $msg
    Write-Host $line
    # Append with shared access: a monitor may be following the file.
    for ($try = 0; $try -lt 5; $try++) {
        try {
            $fs = [IO.File]::Open($progressLog, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite)
            $bytes = [Text.Encoding]::UTF8.GetBytes($line + "`r`n")
            $fs.Write($bytes, 0, $bytes.Length); $fs.Close(); break
        } catch { Start-Sleep -Milliseconds 50 }
    }
}
Write-Note "=== run-tests started: Runs=$Runs Parallel=$Parallel Label=$Label"
function Send-Nudge {
    foreach ($p in Get-GameProcesses) {
        $h = $p.MainWindowHandle
        if ($h -ne [IntPtr]::Zero) {
            # (20,20) lies in the game's edge-scroll zone and moves the camera; screenshot tests of a fixed spot
            # (TestCenterOnRemoteGhost, TestCameraAt) nudge inside the window instead.
            $nx, $ny = if ($testSettings -and ($testSettings["TestCenterOnRemoteGhost"] -eq "true" -or $testSettings["TestCameraAt"])) { 300, 200 } else { 20, 20 }
            $xy = [IntPtr]((($ny + ($script:nudges % 2)) -shl 16) -bor $nx)
            [TabMp.Native]::PostMessage($h, 0x0200, [IntPtr]::Zero, $xy) | Out-Null # WM_MOUSEMOVE
            $script:nudges++
        }
    }
}

# On a stall: dump every managed thread's stack of that instance (tools\StackDump), to find hangs and deadlocks.
$stackDumpExe = Join-Path $PSScriptRoot "StackDump\bin\Release\net8.0\StackDump.exe"
# Several dumps a few seconds apart (with the process's CPU time in between) tell a slow step from a hang: a hung
# thread shows the same frames every time, and a deadlock uses no CPU.
function Save-StackDump([string]$heartbeatName, [int]$count = 1) {
    if (-not (Test-Path $stackDumpExe)) { Write-Note "no stack dump: build tools\StackDump first (dotnet build -c Release)"; return }
    $pidFile = Join-Path $mod ($heartbeatName -replace '^heartbeat', 'instance' -replace '\.txt$', '.pid')
    if (-not (Test-Path $pidFile)) { return }
    $procId = [int](Get-Content $pidFile -Raw).Trim()
    New-Item -ItemType Directory -Force $runsDir | Out-Null
    for ($n = 1; $n -le $count; $n++) {
        $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
        if (-not $proc) { return } # closed meanwhile (finished): nothing to dump
        if ($n -gt 1) { $cpu0 = $proc.TotalProcessorTime; Start-Sleep -Seconds 6; $proc.Refresh(); Write-Note ("pid {0} used {1:N1} s of CPU in the last 6 s" -f $procId, ($proc.TotalProcessorTime - $cpu0).TotalSeconds) }
        $out = Join-Path $runsDir ("stackdump-{0}-{1:HHmmss}.txt" -f ($heartbeatName -replace '\.txt$', ''), (Get-Date))
        try { & $stackDumpExe $procId 60 --native *> $out } catch { Write-Note "stack dump of pid $procId failed: $_"; return }
        Write-Note "stack dump $n/$count of pid $procId -> $out"
    }
}

function Wait-ForCount([int]$count, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        Watch-Dialogs
        if ((Get-GameProcesses).Count -ge $count) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Start-GameInstance([int]$expected) {
    Clear-CrashFlag # per instance: the instances already running have set it to false again
    if ($expected -eq 1 -and -not $Env) {
        Start-Process "steam://rungameid/644930"
        if (Wait-ForCount 1 $StartTimeoutSec) { return }
        throw "The game did not start within $StartTimeoutSec s"
    }
    # Steam usually refuses a second launch of a running game, so start further instances directly.
    # Steam itself sets these when it launches a game; with them the Steam API doesn't restart the
    # process through the Steam client (which would drop the second instance).
    $env:SteamAppId = "644930"
    $env:SteamGameId = "644930"
    Start-Process -FilePath $exe -WorkingDirectory $GameDir
    if (Wait-ForCount $expected 60) { return }
    Write-Warning "Direct start did not give instance $expected; trying through Steam"
    Start-Process "steam://rungameid/644930"
    if (Wait-ForCount $expected 60) { return }
    throw "Could not start instance $expected (Steam may block a second instance)"
}

if ((Get-GameProcesses).Count -gt 0) { throw "The game is already running. Close it first." }
. (Join-Path $PSScriptRoot "dll-check.ps1")
Assert-ModDllLoads $GameDir # a build blocked by Smart App Control would only show up as a timeout

# ---- test settings for this run (the player's ini is restored at the end) ----
$iniPath = Join-Path $mod "TheyHunger.ini"
$iniBackup = "$iniPath.before-run-tests"
if (-not (Test-Path $iniBackup)) { Copy-Item $iniPath $iniBackup }
# The game saves its options on exit; a test window with different options must not overwrite the player's.
$gameConfig = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Configuration.txt"
$gameConfigBackup = "$gameConfig.before-run-tests"
if ((Test-Path $gameConfig) -and -not (Test-Path $gameConfigBackup)) { Copy-Item $gameConfig $gameConfigBackup }
# RestoreSaveOnStart puts the pinned test copy of $Save into the player's Saves folder (instance 1), and the game saves
# over it on exit: keep the player's own save of that name and put it back afterwards (2026-11-29: a test overwrote
# the save of a real game with a friend, so that game could not be replayed).
$playerSaves = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
$saveBackups = @()
# With TestSaveFolder (the default below) the test windows never write into Saves: then nothing is written there either
# (test-programme.ps1 checks that Saves stays byte-identical).
$testSaveFolderOff = $Extra -match '(^|;)\s*TestSaveFolder\s*=\s*(false|0)\s*(;|$)'
foreach ($ext in $(if ($testSaveFolderOff) { ".zxsav", ".zxcheck" } else { @() })) {
    $file = Join-Path $playerSaves "$Save$ext"
    $backup = "$file.before-run-tests"
    if ((Test-Path $file) -and -not (Test-Path $backup)) { Copy-Item $file $backup }
    if (Test-Path $backup) { $saveBackups += [pscustomobject]@{ File = $file; Backup = $backup } }
}
$testSettings = [ordered]@{
    DeterministicMode = "true"; RecordTicks = "3600"; DumpEvery = "30"; PauseWhenDone = "true"
    ModeSequence = ((1..$Runs | ForEach-Object { "MP" }) -join ","); RestoreSaveOnStart = $Save; AutoRun = $Save
    ReplayInputs = $Replay; NetMode = "auto"; NetPlayers = [string]$Parallel; AutoSession = "off"; AutoUpdate = "false"
    TestSaveFolder = "true" # saves in Saves.tests[.iN]: Steam Cloud syncs Saves, and test saves there caused cloud conflicts
    # Silent background windows (Determinism/BackgroundTest.cs): windowed 1280x720, never activated or raised, no cursor clip,
    # no sound, Configuration.txt untouched. -Extra "TestBackground=false" for a visible run.
    TestBackground = "true"
}
foreach ($pair in ($Extra -split ";" | Where-Object { $_.Trim() })) { $k, $v = $pair -split "=", 2; $testSettings[$k.Trim()] = $v.Trim() }
$iniLines = [Collections.Generic.List[string]](Get-Content $iniBackup)
foreach ($key in $testSettings.Keys) {
    $line = "$key = $($testSettings[$key])"
    $k = $key
    $at = $iniLines.FindIndex([Predicate[string]] { param($l) $l.Contains("=") -and ($l.Split("=")[0]).Trim() -eq $k }.GetNewClosure())
    if ($at -ge 0) { $iniLines[$at] = $line } else { $iniLines.Add($line) }
}
[IO.File]::WriteAllLines($iniPath, $iniLines)
try {

# Fresh sequence state (all instances); previous runs go to runs\_previous-<time>
Get-ChildItem $mod -Filter "ModeSequence*.state" -ErrorAction SilentlyContinue | Remove-Item
$old = Get-ChildItem $runsDir -Directory -ErrorAction SilentlyContinue | Where-Object Name -notlike '_*'
if ($old) {
    $dest = Join-Path $runsDir ("_previous-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    New-Item -ItemType Directory -Force $dest | Out-Null
    $old | Move-Item -Destination $dest
}

for ($i = 1; $i -le $Runs; $i++) {
    # After a crash the mod loader asks "The game did not shut down normally... disable all mods?" and waits.
    # Answering "No" just keeps the mods enabled; skip the question by marking the last exit as normal.
    $batchStart = Get-Date
    # Settlement sidecars (*.zxsettle) left in the test save folders by an earlier co-op/versus run made the next co-op
    # run desync from tick 30 (2026-12-04): every batch starts without them.
    $docs = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions"
    $staleSettle = @(Get-ChildItem $docs -Directory -Filter "Saves.tests*" -ErrorAction SilentlyContinue | ForEach-Object { Get-ChildItem $_.FullName -Recurse -File -Filter "*.zxsettle" -ErrorAction SilentlyContinue })
    if ($staleSettle.Count -gt 0) { $staleSettle | Remove-Item -Force -ErrorAction SilentlyContinue; Write-Note "removed $($staleSettle.Count) stale .zxsettle file(s) from Saves.tests*" }
    Write-Note "== Batch $i/${Runs}: starting $Parallel instance(s)"
    for ($k = 1; $k -le $Parallel; $k++) {
        Start-GameInstance $k
        Write-Host "   instance $k started"
        if ($k -lt $Parallel) { for ($s = 0; $s -lt 10; $s++) { Start-Sleep -Seconds 1; Watch-Dialogs } } # stagger: loader start-up writes shared files
    }

    # Watch: every second read each instance's heartbeat ("<state>,<tick>", rewritten every 0.5 s by the mod
    # from the frame). No heartbeat or no tick progress for 2 s -> nudge; for 5 s -> report a STALL.
    $deadline = (Get-Date).AddSeconds($RunTimeoutSec)
    $watch = @{}
    $logPos = @{}
    $lastReport = Get-Date
    $allRunningSince = $null
    foreach ($a in $script:actionList) { $a.Done = $false }
    while ((Get-GameProcesses).Count -gt 0) {
        if ((Get-Date) -gt $deadline) {
            Write-Note "TIMEOUT batch $i did not finish within $RunTimeoutSec s; closing the windows"
            foreach ($p in Get-GameProcesses) { $p.CloseMainWindow() | Out-Null }
            Start-Sleep -Seconds 30
            foreach ($p in Get-GameProcesses) { $p.Kill() }
            break
        }
        Start-Sleep -Seconds 1
        $now = Get-Date
        Watch-Dialogs
        # Forward new errors and desyncs from the mod logs as they happen.
        foreach ($log in Get-ChildItem $mod -Filter "TheyHunger*.log" -ErrorAction SilentlyContinue) {
            if (-not $logPos.ContainsKey($log.Name)) { $logPos[$log.Name] = if ($log.LastWriteTime -lt $batchStart) { $log.Length } else { 0 } }
            if ($log.Length -lt $logPos[$log.Name]) { $logPos[$log.Name] = 0 }
            if ($log.Length -eq $logPos[$log.Name]) { continue }
            try {
                $fs = [IO.File]::Open($log.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
                $fs.Seek($logPos[$log.Name], [IO.SeekOrigin]::Begin) | Out-Null
                $reader = New-Object IO.StreamReader($fs)
                $newText = $reader.ReadToEnd()
                $logPos[$log.Name] = $fs.Position
                $reader.Close()
                foreach ($line in ($newText -split "`r?`n")) {
                    if ($line -match "\[ERROR\]|DESYNC|LIVE FIX|RESYNC|Build refund") { Write-Note ("{0}: {1}" -f $log.Name, $line.Substring(0, [Math]::Min(300, $line.Length))) }
                }
            } catch { }
        }
        foreach ($hb in Get-ChildItem $mod -Filter "heartbeat*.txt" -ErrorAction SilentlyContinue) {
            if ($hb.LastWriteTime -lt $batchStart) { continue } # from an earlier batch
            $text = (Get-Content $hb.FullName -ErrorAction SilentlyContinue) -join ""
            $state, $tick, $reason = $text -split ",", 3
            $key = $hb.Name
            if (-not $watch.ContainsKey($key)) { $watch[$key] = @{ Tick = $tick; Since = $now; Stalled = $false; State = $state; StateSince = $now; Failed = $false } }
            $w = $watch[$key]
            if ($state -ne $w.State) { $w.State = $state; $w.StateSince = $now; $w.StateDumped = $false }
            if ($state -eq "Error") {
                if (-not $w.Failed) {
                    $w.Failed = $true
                    Write-Note ("ERROR {0}: {1} (tick {2})" -f $key, $reason, $tick)
                }
                continue
            }
            # Menu and loading take seconds; staying there much longer means the run is not going anywhere.
            $stateLimit = @{ WaitForMenu = 60; Loading = 60 }[$state] # a host loads the 512 map in up to ~35 s
            # Its own flag: a frame stall noticed earlier (Stalled) must not keep the dump of a load that never ends away.
            if ($stateLimit -and ($now - $w.StateSince).TotalSeconds -ge $stateLimit -and -not $w.StateDumped) {
                $w.StateDumped = $true
                $w.Stalled = $true
                Write-Note ("STALL {0}: still in state {1} after {2:N0} s" -f $key, $state, ($now - $w.StateSince).TotalSeconds)
                Save-StackDump $key 3
            }
            # No frames while a level loads (LoadDrawPause), so the heartbeat stands still: only the state limit above applies.
            if ($state -eq "Loading") { continue }
            $fresh = ($now - $hb.LastWriteTime).TotalSeconds -lt 2
            $progressing = $fresh -and ($state -ne "Running" -or $tick -ne $w.Tick)
            if ($progressing -and $stateLimit -and $w.Stalled) { continue } # keep the stall until the state changes
            if ($progressing) {
                if ($w.Stalled) { Write-Note ("RECOVERED {0} after {1:N0} s (state {2}, tick {3})" -f $key, ($now - $w.Since).TotalSeconds, $state, $tick) }
                $w.Tick = $tick; $w.Since = $now; $w.Stalled = $false
                continue
            }
            $stuck = ($now - $w.Since).TotalSeconds
            if ($stuck -ge 2) { Send-Nudge }
            if ($stuck -ge 5 -and -not $w.Stalled) {
                $w.Stalled = $true
                $w.Dumped = $false
                Write-Note ("STALL {0}: no progress for {1:N0} s (state {2}, tick {3}, heartbeat age {4:N1} s)" -f $key, $stuck, $state, $tick, ($now - $hb.LastWriteTime).TotalSeconds)
            }
            # A game stuck while running (a hang or deadlock in the logic): every thread's stack, once per stall.
            if ($stuck -ge 45 -and $w.Stalled -and -not $w.Dumped) {
                $w.Dumped = $true
                Save-StackDump $key 3
            }
        }
        if ($script:actionList.Count -gt 0) {
            if (-not $allRunningSince -and $watch.Count -ge $Parallel -and @($watch.Values | Where-Object { $_.State -ne "Running" }).Count -eq 0) {
                $allRunningSince = $now
                Write-Note "all $Parallel instance(s) running; scripted actions start now"
            }
            if ($allRunningSince) { Invoke-Actions ($now - $allRunningSince).TotalSeconds }
        }
        if (($now - $lastReport).TotalSeconds -ge 10) {
            $lastReport = $now
            $summary = ($watch.Keys | Sort-Object | ForEach-Object { "$_ $($watch[$_].State) tick $($watch[$_].Tick)" }) -join "; "
            if ($summary) { Write-Note "progress: $summary" }
        }
    }
    # Keep this batch's mod logs: the next batch's game start overwrites them.
    $logKeep = Join-Path $runsDir ("_logs\" + $batchStart.ToString("yyyyMMdd-HHmmss") + "-batch$i")
    New-Item -ItemType Directory -Force $logKeep | Out-Null
    Get-ChildItem $mod -Filter "TheyHunger*.log" | Copy-Item -Destination $logKeep
    $elapsed = [int]((Get-Date) - $batchStart).TotalSeconds
    Write-Note "batch $i took $elapsed s ($($script:nudges) watchdog nudges so far)"
    Get-ChildItem $mod -Filter "TheyHunger*.log" | ForEach-Object {
        $name = $_.Name
        Get-Content $_.FullName | Select-String 'instance|AutoRun|finished|ERROR|LIVE FIX|RESYNC' | ForEach-Object { "   [$name] " + $_.Line }
    }
    Start-Sleep -Seconds 5 # let Steam register the exit before the next launch
}

$done = Get-ChildItem $runsDir -Directory | Where-Object { $_.Name -notlike '_*' -and (Test-Path (Join-Path $_.FullName "ticks.csv")) } | Sort-Object Name
Write-Host "== $($done.Count) finished runs"
if ($done.Count -ge 2) {
    & (Join-Path $PSScriptRoot "compare-all.ps1") -Dir $runsDir
    & (Join-Path $PSScriptRoot "compare-runs.ps1") -A $done[0].FullName -B $done[1].FullName
}
if ($Label) {
    $dest = Join-Path $runsDir ("_" + $Label)
    New-Item -ItemType Directory -Force $dest | Out-Null
    $done | Move-Item -Destination $dest
    Write-Host "Runs moved to $dest"
}
}
finally {
    # The player's own settings back, and no unfinished test sequence left behind (it would auto-start a game).
    if (Test-Path $iniBackup) { Copy-Item $iniBackup $iniPath -Force; Remove-Item $iniBackup }
    if (Test-Path $gameConfigBackup) { Copy-Item $gameConfigBackup $gameConfig -Force; Remove-Item $gameConfigBackup }
    foreach ($s in $saveBackups) { Copy-Item $s.Backup $s.File -Force; Remove-Item $s.Backup }
    Get-ChildItem $mod -Filter "ModeSequence*.state" -ErrorAction SilentlyContinue | Remove-Item
    Write-Host "ini and save restored"
}
