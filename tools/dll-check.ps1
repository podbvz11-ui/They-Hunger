# Dot-source this file: . (Join-Path $PSScriptRoot "dll-check.ps1")
#
# Windows 11 Smart App Control blocks unsigned DLLs it does not trust, judged per file (hash). The game then starts
# without the mod: the loader logs "An Application Control policy has blocked this file" in ZXLog.txt, and our own log
# stays empty. On 2026-11-30 about one in three fresh builds was blocked. A blocked build loads nowhere on a PC with
# Smart App Control on (also not on a friend's PC), so check before starting the game or releasing.

# Returns $null when the DLL loads, otherwise the reason. Loads it in a separate PowerShell process, so this process
# does not keep the file locked.
function Test-ModDllLoads([string]$Path) {
    if (-not (Test-Path $Path)) { return "not found: $Path" }
    $escaped = $Path.Replace("'", "''")
    $result = & powershell -NoProfile -NonInteractive -Command "try { [void][Reflection.Assembly]::LoadFile('$escaped'); 'OK' } catch { `$e = `$_.Exception; while (`$e.InnerException) { `$e = `$e.InnerException }; 'BLOCKED ' + `$e.Message }"
    $result = ($result | Out-String).Trim()
    if ($result -eq "OK") { return $null }
    return $result
}

# Throws with a clear message when the deployed mod DLL would not load.
function Assert-ModDllLoads([string]$GameDir) {
    $dll = Join-Path $GameDir "Mods\TheyHunger\TheyHunger.dll"
    $why = Test-ModDllLoads $dll
    if ($why) { throw "The mod DLL would not load ($why). Smart App Control? Run tools\deploy.ps1: it rebuilds until Windows accepts the DLL." }
}
