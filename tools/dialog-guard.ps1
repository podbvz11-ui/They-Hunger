# Native Windows dialogs of the game processes (#32770) during tests, so none waits on the user's screen (2026-12-12:
# the user kept finding them and had to answer them). Dot-source it for the functions:
#   . (Join-Path $PSScriptRoot "dialog-guard.ps1")
#   Invoke-DialogGuard          answers every open dialog once, returns "ANSWERED <button>: <title> | <text>" lines
#   Start-DialogGuard $log      the same every 0.7 s in a hidden process until this script ends, lines appended to $log
#   Clear-LoaderCrashFlag $dir  the loader's "the game did not exit normally" flag back to true (tests end games by killing)
#
# The answer, by button id, so it works in every Windows language (a Korean Windows does not label them Yes/No):
#   No when there is one: the mod loader's "the game did not shut down normally, disable all mods?" (Yes disables
#   every mod!) and its other questions keep the settings as they are; else OK, else Cancel, else the window is closed.
param([switch]$Watch, [int]$ParentPid = 0, [string]$LogFile = "")
$script:DialogGuardScript = $MyInvocation.MyCommand.Path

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
        "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$script:DialogGuardScript`"", "-Watch", "-ParentPid", $PID, "-LogFile", "`"$Log`"")
}

function Clear-LoaderCrashFlag([string]$Dir) {
    $cfg = Join-Path $Dir "Mods\ModLoaderConfig.json"
    if (-not (Test-Path $cfg)) { return }
    $json = [IO.File]::ReadAllText($cfg)
    if ($json -match '"LastGameExitedNormally"\s*:\s*false') {
        [IO.File]::WriteAllText($cfg, ($json -replace '("LastGameExitedNormally"\s*:\s*)false', '${1}true'))
    }
}

if ($Watch) {
    while (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) {
        foreach ($d in Invoke-DialogGuard) {
            $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $d
            if ($LogFile) { Add-Content -Path $LogFile -Value $line -Encoding UTF8 } else { Write-Host $line }
        }
        Start-Sleep -Milliseconds 700
    }
}
