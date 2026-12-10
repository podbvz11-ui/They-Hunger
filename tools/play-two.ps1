# Play-test on one PC: two game windows side by side, connected by lockstep over TCP on loopback.
# Window 1 (left, started through Steam) is the host, window 2 (right) the client. Both load the same savegame
# automatically and then leave it to you: give orders in either window, try the pause vote (Space), Esc, etc.
# Close one window to test "the other player left". When both are closed, the original ini is put back.
#
#   powershell -ExecutionPolicy Bypass -File .\tools\play-two.ps1                 # savegame alphabeta12
#   powershell -ExecutionPolicy Bypass -File .\tools\play-two.ps1 -Save MySave
param(
    [string]$Save = "alphabeta12",
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }),
    [switch]$NoBuild,
    # Start both windows on the main menu instead of in a game: use Multiplayer in the menu (host in one window,
    # join in the other via Find game or 127.0.0.1). For testing the lobby by hand.
    [switch]$Menu,
    [int]$Windows = 2
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$mod = Join-Path $GameDir "Mods\TheyHunger"
$ini = Join-Path $mod "TheyHunger.ini"
$backup = Join-Path $mod "TheyHunger.ini.before-play"
$exe = Join-Path $GameDir "TheyAreBillions.exe"

function Get-GameProcesses { @(Get-Process TheyAreBillions -ErrorAction SilentlyContinue) }
function Write-Step([string]$msg) { Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $msg) }

if ((Get-GameProcesses).Count -gt 0) { throw "The game is already running. Close it first." }
$pinned = Join-Path $mod "pinned-saves"
if (-not $Menu -and -not (Test-Path (Join-Path $pinned "$Save.zxsav"))) { throw "Savegame '$Save' not found in $pinned (RestoreSaveOnStart copies it from there)" }

if (-not $NoBuild) { & (Join-Path $PSScriptRoot "deploy.ps1") -GameDir $GameDir }
. (Join-Path $PSScriptRoot "dll-check.ps1")
Assert-ModDllLoads $GameDir

# ---- play settings (the original ini is restored at the end) ----
if (Test-Path $backup) { Write-Step "Found an old $backup (previous run did not finish); keeping it as the original" }
else { Copy-Item $ini $backup }
$settings = [ordered]@{
    DeterministicMode = "true"; NetMode = "auto"; AutoRun = $Save; AutoRunPlay = "true"
    AutoSession = "off"
    RestoreSaveOnStart = $Save; ModeSequence = ""; ReplayInputs = ""
    # Desync hunting: a state checksum every tick and a full entity dump every 150 ticks (5 s), for up to 2 hours,
    # plus inputs.csv with every order. compare-runs.ps1 runs on both recordings when the windows are closed.
    RecordTicks = "216000"; DumpEvery = "150"
    PauseWhenDone = "false"; SteamHost = ""
    TestBackground = "false" # windows the user plays in: normal, visible, with sound
    TestSaveFolder = "true" # saves in Saves.tests[.iN], out of Steam Cloud
}
if ($Menu) { $settings.NetMode = "off"; $settings.AutoRun = ""; $settings.AutoRunPlay = "false" }
$started = Get-Date
$lines = [Collections.Generic.List[string]](Get-Content $backup)
foreach ($key in $settings.Keys) {
    $line = "$key = $($settings[$key])"
    $i = $lines.FindIndex([Predicate[string]] { param($l) $l -match "^\s*$key\s*=" })
    if ($i -ge 0) { $lines[$i] = $line } else { $lines.Add($line) }
}
[IO.File]::WriteAllLines($ini, $lines)
Get-ChildItem $mod -Filter "ModeSequence*.state" -ErrorAction SilentlyContinue | Remove-Item

function Clear-CrashFlag {
    $cfg = Join-Path $GameDir "Mods\ModLoaderConfig.json"
    if (-not (Test-Path $cfg)) { return }
    $json = Get-Content $cfg -Raw
    if ($json -match '"LastGameExitedNormally"\s*:\s*false') {
        [IO.File]::WriteAllText($cfg, ($json -replace '("LastGameExitedNormally"\s*:\s*)false', '${1}true'))
    }
}

function Wait-ForCount([int]$count, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if ((Get-GameProcesses).Count -ge $count) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

Add-Type -AssemblyName System.Windows.Forms
Add-Type -Namespace TabMp -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool repaint);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
'@

try {
    Write-Step "Starting window 1 (host) through Steam"
    Clear-CrashFlag
    Start-Process "steam://rungameid/644930"
    if (-not (Wait-ForCount 1 180)) { throw "The game did not start" }
    Start-Sleep -Seconds 10 # loader start-up writes shared files

    Write-Step "Starting window 2 (client)"
    Clear-CrashFlag
    $env:SteamAppId = "644930"; $env:SteamGameId = "644930"
    Start-Process -FilePath $exe -WorkingDirectory $GameDir
    if (-not (Wait-ForCount 2 60)) { throw "Window 2 did not start" }
    for ($k = 3; $k -le $Windows; $k++) {
        Start-Sleep -Seconds 8
        Write-Step "Starting window $k"
        Clear-CrashFlag
        Start-Process -FilePath $exe -WorkingDirectory $GameDir
        if (-not (Wait-ForCount $k 60)) { throw "Window $k did not start" }
    }
    if ($Menu) { Write-Step "All windows start on the main menu: choose Multiplayer, host in one window and join from the others." }

    # The game keeps its own window size and position (moving/resizing it has no effect), so we don't try.
    # Keep both windows visible: a hidden window draws no frames, and lockstep then makes the other one wait.
    Write-Step "Both windows are up: the first one is the host (player 1), the second the client (player 2). Have fun!"
    Write-Step "Waiting until both windows are closed..."
    while ((Get-GameProcesses).Count -gt 0) { Start-Sleep -Seconds 2 }
}
finally {
    if (Test-Path $backup) { Copy-Item $backup $ini -Force; Remove-Item $backup }
    Get-ChildItem $mod -Filter "ModeSequence*.state" -ErrorAction SilentlyContinue | Remove-Item
    Write-Step "Original ini restored."
    $logs = Get-ChildItem $mod -Filter "TheyHunger*.log"
    foreach ($log in $logs) {
        Write-Host "== $($log.Name)"
        Get-Content $log.FullName | Select-String "Lockstep:|PauseVote:|DESYNC|ERROR|AutoRun:" | ForEach-Object { "   " + $_.Line }
    }

    # Compare the two recordings of this session: first differing tick, which entities, and the orders before it.
    $runs = @(Get-ChildItem (Join-Path $mod "runs") -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notlike '_*' -and $_.CreationTime -gt $started -and (Test-Path (Join-Path $_.FullName "ticks.csv")) } |
        Sort-Object Name)
    $host1 = $runs | Where-Object { $_.Name -notlike '*-i2' } | Select-Object -Last 1
    $client = $runs | Where-Object { $_.Name -like '*-i2' } | Select-Object -Last 1
    if ($host1 -and $client) {
        Write-Host ""
        Write-Host "== Recordings: $($host1.Name) vs $($client.Name)"
        & (Join-Path $PSScriptRoot "compare-runs.ps1") -A $host1.FullName -B $client.FullName
        foreach ($r in $host1, $client) {
            $inputs = @(Get-Content (Join-Path $r.FullName "inputs.csv") -ErrorAction SilentlyContinue | Where-Object { $_ -and -not $_.StartsWith("#") })
            Write-Host "$($r.Name): $($inputs.Count) orders in inputs.csv"
        }
        # Keep this session's recordings together, out of the way of run-tests.ps1.
        $dest = Join-Path $mod ("runs\_play-" + $started.ToString("yyyyMMdd-HHmmss"))
        New-Item -ItemType Directory -Force $dest | Out-Null
        $host1, $client | Move-Item -Destination $dest
        Write-Host "Recordings moved to $dest"
    }
    else {
        Write-Host "No pair of recordings found for this session (did both windows load the savegame?)"
    }
}
