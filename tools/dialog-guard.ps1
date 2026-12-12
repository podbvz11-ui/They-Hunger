# Native Windows dialogs of the game processes (#32770) during tests, so none waits on the user's screen (2026-12-12:
# the user kept finding them and had to answer them). Dot-source it for the functions:
#   . (Join-Path $PSScriptRoot "dialog-guard.ps1")
#   Invoke-DialogGuard          answers every open dialog once, returns "ANSWERED <button>: <title> | <text>" lines
#   Start-DialogGuard $log      the same every 0.7 s in a hidden process (dialog-watch.ps1) until this script ends,
#                               lines appended to $log
#   Stop-TestGames $dir         ends the game windows normally (quit trigger), kills only what does not end
#   Clear-LoaderCrashFlag $dir  the loader's "the game did not exit normally" flag back to true (after a kill)
#
# The answer, by button id, so it works in every Windows language (a Korean Windows does not label them Yes/No):
#   No when there is one: the mod loader's "the game did not shut down normally, disable all mods?" (Yes disables
#   every mod!) and its other questions keep the settings as they are; else OK, else Cancel, else the window is closed.
# No param block: dot-sourced, it would set the caller's variables (run-tests has its own $watch).
$script:DialogGuardWatcher = Join-Path $PSScriptRoot "dialog-watch.ps1"

if (-not ("TabMp.DialogGuard" -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
namespace TabMp {
public static class DialogGuard {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
    static string Txt(IntPtr h) { var s = new StringBuilder(4096); GetWindowText(h, s, 4096); return s.ToString(); }
    static readonly HashSet<IntPtr> Answered = new HashSet<IntPtr>();

    public static string[] Answer(int[] pids) {
        var result = new List<string>();
        var wanted = new HashSet<uint>();
        foreach (int p in pids) wanted.Add((uint)p);
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (!wanted.Contains(pid) || !IsWindowVisible(h) || Cls(h) != "#32770" || Answered.Contains(h)) return true;
            var text = new StringBuilder();
            var buttons = new Dictionary<int, KeyValuePair<IntPtr, string>>();
            EnumChildWindows(h, (c, l2) => {
                string t = Txt(c);
                if (Cls(c) == "Button") buttons[GetDlgCtrlID(c)] = new KeyValuePair<IntPtr, string>(c, t.Replace("&", "").Trim());
                else if (t.Length > 0) text.Append(t.Replace("\r", " ").Replace("\n", " ")).Append(' ');
                return true;
            }, IntPtr.Zero);
            string what = "closed";
            foreach (int id in new[] { 7 /* IDNO */, 1 /* IDOK */, 2 /* IDCANCEL */ })
                if (buttons.ContainsKey(id)) {
                    PostMessage(buttons[id].Key, 0x00F5, IntPtr.Zero, IntPtr.Zero); // BM_CLICK
                    what = buttons[id].Value;
                    break;
                }
            if (what == "closed") PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
            Answered.Add(h);
            result.Add("ANSWERED " + what + ": " + Txt(h) + " | " + text.ToString().Trim());
            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }
}
}
'@
}

function Invoke-DialogGuard {
    $pids = [int[]]@(Get-Process TheyAreBillions -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
    if ($pids.Count -eq 0) { return @() }
    return [TabMp.DialogGuard]::Answer($pids)
}

function Start-DialogGuard([string]$Log) {
    Start-Process powershell -WindowStyle Hidden -PassThru -ArgumentList @(
        "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$script:DialogGuardWatcher`"", "-ParentPid", $PID, "-LogFile", "`"$Log`"")
}

# Ends the game windows the way a player would, not by killing them: quit[.iN].trigger makes the mod call
# Environment.Exit (QuitTrigger.cs), so the loader records a normal exit and nothing asks at the next start. A window
# that is still there after $TimeoutSec (stuck, or a build without QuitTrigger) is killed, and the loader's crash flag
# is reset. Instance N is the process whose id is in <mod>\instance[.iN].pid. -Processes limits it to those processes.
function Stop-TestGames([string]$Dir, [int]$TimeoutSec = 20, [System.Diagnostics.Process[]]$Processes = $null) {
    $mod = Join-Path $Dir "Mods\TheyHunger"
    $running = @(Get-Process TheyAreBillions -ErrorAction SilentlyContinue)
    if ($Processes) { $ids = @($Processes | ForEach-Object { $_.Id }); $running = @($running | Where-Object { $ids -contains $_.Id }) }
    if ($running.Count -eq 0) { Clear-LoaderCrashFlag $Dir; return }
    $written = @()
    foreach ($pidFile in Get-ChildItem $mod -Filter "instance*.pid" -ErrorAction SilentlyContinue) {
        $id = 0
        if (-not [int]::TryParse(([IO.File]::ReadAllText($pidFile.FullName)).Trim(), [ref]$id)) { continue }
        if (-not ($running | Where-Object { $_.Id -eq $id })) { continue }
        $trigger = Join-Path $mod (($pidFile.BaseName -replace "^instance", "quit") + ".trigger")
        [IO.File]::WriteAllText($trigger, "quit")
        $written += $trigger
    }
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline -and @($running | Where-Object { -not $_.HasExited }).Count -gt 0) {
        Invoke-DialogGuard | Out-Null # a dialog of a closing window must not hold it open
        Start-Sleep -Milliseconds 300
    }
    $killed = 0
    foreach ($p in $running) { if (-not $p.HasExited) { try { $p.Kill(); $killed++ } catch { } } }
    if ($killed -gt 0) { Start-Sleep -Seconds 2 }
    foreach ($t in $written) { if (Test-Path $t) { Remove-Item $t -ErrorAction SilentlyContinue } } # not for the next game
    Clear-LoaderCrashFlag $Dir
    if ($killed -gt 0) { Write-Host "Stop-TestGames: $killed window(s) did not end within $TimeoutSec s and were killed" }
}

function Clear-LoaderCrashFlag([string]$Dir) {
    $cfg = Join-Path $Dir "Mods\ModLoaderConfig.json"
    if (-not (Test-Path $cfg)) { return }
    $json = [IO.File]::ReadAllText($cfg)
    if ($json -match '"LastGameExitedNormally"\s*:\s*false') {
        [IO.File]::WriteAllText($cfg, ($json -replace '("LastGameExitedNormally"\s*:\s*)false', '${1}true'))
    }
}
