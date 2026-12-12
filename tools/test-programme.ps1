# Release-gate test programme (user, 2026-12-05): the features again in a network setting (two windows on this PC, a
# real LAN lobby: AutoSessionAddress=lan), one batch at a time through run-tests.ps1, each step PASS/FAIL from log lines,
# and canary single-player saves that must survive every step untouched.
#
#   .\tools\test-programme.ps1                           # release gate: 3 batches (coop, replay-verify, features), ~7 min
#   .\tools\test-programme.ps1 -Full                     # + the extra steps (~35 min), after big simulation/network changes
#   .\tools\test-programme.ps1 -Only coop,replay-verify
#   .\tools\test-programme.ps1 -List                     # the steps and what they check; starts nothing
#
# Starts game windows: never while the user plays (CLAUDE.md). Results: <game>\Mods\TheyHunger\runs\_programme\<time>\
# summary.txt, plus per step its run-tests output, both mod logs and checks.txt.
#
# Canary single-player saves: zz-canary-sp (and zz-canary-lost for the save guard check of the coop step) are saved by the game itself the
# first time (step canary-generate: a single-player AutoRun of -CanarySourceSave that saves under that name; a save can't be
# renamed, its password derives from its file name) and kept in Mods\TheyHunger\canary. Before the first step they go
# into every single-player save folder the test windows use (Saves.tests, Saves.tests.i2) and into the fake Documents
# folder of the coop step. After every step: canary files unchanged (SHA256, size, time), no save file deleted from
# those folders, every window's main menu listed the canary (log "Canary: main menu lists zz-canary-sp: yes"), and the
# player's real Saves and Saved Games folders unchanged (read-only listing; full SHA256 at the start and the end).
# Optional campaign canary: -CampaignCanaryFrom <a .zxcampaign file> (or "auto": the newest one in the real Saves, read
# only) is copied into the canary store once and then treated like the save canary.
param(
    [switch]$Full,
    [switch]$Quick, # old name of the default round; does nothing extra
    [string[]]$Only = @(),
    [switch]$List,
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }),
    [switch]$RegenerateCanary,
    [string]$CanarySourceSave = "asd", # a single-player save pinned in Mods\TheyHunger\pinned-saves (copied there by hand, never committed)
    [string]$CampaignCanaryFrom = "",
    [string]$CheckLogs = ""
)
$ErrorActionPreference = "Stop"
$inv = [Globalization.CultureInfo]::InvariantCulture
$mod = Join-Path $GameDir "Mods\TheyHunger"
$runsDir = Join-Path $mod "runs"
$runTests = Join-Path $PSScriptRoot "run-tests.ps1"
$docs = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions"
$canaryStore = Join-Path $mod "canary"
$canaryNamesFile = Join-Path $mod "canary-names.txt"
$canarySave = "zz-canary-sp"
$canaryLost = "zz-canary-lost"

# ---------------------------------------------------------------- the steps ----------------------------------------------
# Common ini pieces (run-tests.ps1 -Extra). Every session step: two windows, instance 1 hosts a real LAN lobby, instance 2
# finds it with the LAN search and joins, like players do.
$net = "AutoSession=auto;AutoSessionPlayers=2;AutoSessionAddress=lan;NetMode=off;ReplayInputs="
$cam = "TestKeepLocalSelection=true;TestCameraFollowSelection=true"
$fuzz = "TestBotEveryMs=500;TestLatencyMs=50;TestSlowFramesInstance2Ms=30"
$coopNew = "AutoSessionMode=coop;AutoSessionSettlements=1,2;RestoreSaveOnStart=;AutoSessionSave=newmap:1,0,2"

# Default round (user, 2026-12-05: "te intensief en te lang. Versimpel!"): three batches, a few minutes. Everything the
# old -Quick checked in 9 batches is folded into them: the save guard rides along in the co-op game (its fake Documents
# folder only touches the guard), and the client's Exit (no save) ends the feature session. -Full adds the extra steps,
# for big simulation or network changes only.
$steps = @(
    [pscustomobject]@{ Name = "coop"; Core = $true; Parallel = 2; Save = "newmap"; Timeout = 420
        What = "co-op new map, bots, 50 ms latency, slow window 2, camera follows the selection: in sync, no DESYNC, RenderSmoothness; plus the save guard on a fake Documents folder"
        Extra = "$net;$cam;$fuzz;$coopNew;RecordTicks=900;TestMaxRunSeconds=300"; Actions = "" }
    [pscustomobject]@{ Name = "replay-verify"; Core = $true; Parallel = 1; Save = "newmap"; Timeout = 420
        What = "one window plays the co-op game's host replay back (FastForwardSpeed=10, VerifyDeterminism): REPLAY VERIFIED, 0 desyncs"
        Extra = ""; Actions = "" }
    [pscustomobject]@{ Name = "features"; Core = $true; Parallel = 2; Save = "newmap"; Timeout = 600
        What = "co-op new map session: QueueTest + UiTest, ChatTest, PingTest both ways, pause vote, EscTest, host SaveTest; then the client leaves with Exit (no save) (ExitTest) and the host plays on"
        # Tight schedule (2026-12-06; the old one took 7.4 min): each test needs 1-3 s (EscTest 10 s, ExitTest ~10 s until
        # the host sees player 2 leave). After its ExitTest window 2 sits on the main menu until TestMaxRunSeconds (counted
        # from the mod's load, ~40 s before "all running"), so that limit ends the step: the host must finish RecordTicks
        # (~28 ticks/s, player 2 leaves near tick 2300) well before it. Only window 1's AutoRun result is checked.
        Extra = "$net;$coopNew;RecordTicks=2800;TestMaxRunSeconds=190"
        Actions = "12:1:QueueTest,16:2:QueueTest,20:1:UiTest,24:2:UiTest,28:1:ChatTest,32:2:ChatTest,37:1:PingTest,39:2:PingTest,42:2:PauseKey,45:1:PauseKey,50:2:PauseKey,54:1:EscTest,67:1:SaveTest,75:2:ExitTest" }

    # ---- -Full only ----
    [pscustomobject]@{ Name = "one-fuzz"; Core = $false; Parallel = 2; Save = "alphabeta12"; Timeout = 420
        What = "one settlement (shared colony) on alphabeta12, bots + latency + slow window 2: in sync, no DESYNC, RenderSmoothness"
        Extra = "$net;$cam;$fuzz;AutoSessionMode=one;AutoSessionSave=alphabeta12;RecordTicks=900;TestMaxRunSeconds=300"; Actions = "" }
    [pscustomobject]@{ Name = "versus-smoke"; Core = $false; Parallel = 2; Save = "newmap"; Timeout = 600
        What = "versus new map with bots and the team chat: in sync, no DESYNC, both team lines sent"
        Extra = "$net;AutoSessionMode=versus;AutoSessionSettlements=1,2;RestoreSaveOnStart=;AutoSessionSave=newmap:1,0,2;TestBotEveryMs=1000;RecordTicks=900;TestMaxRunSeconds=480"
        Actions = "20:1:TeamChatTest,22:2:TeamChatTest" }
    [pscustomobject]@{ Name = "energy-buildmenu"; Core = $false; Parallel = 2; Save = "newmap"; Timeout = 720
        What = "co-op new map: EnergyAreaTest and BuildMenuTest in both windows, incl. the game's real per-frame cursor probes and refunds"
        Extra = "$net;$coopNew;RecordTicks=3300;TestMaxRunSeconds=600"
        # EnergyAreaTest only picks an energy building the settlement can pay (EnergyWoodTower: 200 gold); a new co-op map
        # starts with 100 gold per settlement, so at 25 s window 1 found none. The proven schedule (2026-12-05): 40 s / 75 s.
        Actions = "40:1:BuildMenuTest,40:2:BuildMenuTest,75:1:EnergyAreaTest,75:2:EnergyAreaTest" }
    [pscustomobject]@{ Name = "desync-livefix"; Core = $false; Parallel = 2; Save = "newmap"; Timeout = 600
        What = "co-op new map, window 2 turns 5 zombies at tick 300 (forced desync): DESYNC found, LIVE FIX VERIFIED, no reload, in sync afterwards"
        Extra = "$net;$coopNew;TestDesyncAtTick=300;TestDesyncAngles=5;RecordTicks=1200;TestMaxRunSeconds=420"; Actions = "" }
    [pscustomobject]@{ Name = "desync-reload"; Core = $false; Parallel = 2; Save = "newmap"; Timeout = 660
        What = "co-op new map, +1 gold in window 2 at tick 300 with LiveDesyncFix=false: the host reloads everyone automatically, in sync after the reload"
        Extra = "$net;$coopNew;TestDesyncAtTick=300;LiveDesyncFix=false;RecordTicks=1500;TestMaxRunSeconds=540"; Actions = "" }
    [pscustomobject]@{ Name = "rejoin"; Core = $false; Parallel = 2; Save = "newmap"; Timeout = 660
        What = "co-op new map, window 2 drops its connection at tick 300 and joins again (TestRejoinAtTick): the host reloads (reconnect), in sync afterwards"
        Extra = "$net;$coopNew;TestRejoinAtTick=300;RecordTicks=1200;TestMaxRunSeconds=540"; Actions = "" }
    [pscustomobject]@{ Name = "back-to-back-one"; Core = $false; Parallel = 2; Save = "alphabeta12"; Timeout = 900
        What = "one settlement, 2 games in the same processes (alphabeta12, then a new map), clients leave 10 s after the host: both games start and stay in sync"
        Extra = "$net;AutoSessionMode=one;AutoSessionGames=2;AutoSessionGamesStagger=10;AutoSessionSave=alphabeta12|newmap:1,0,2;RecordTicks=600;TestMaxRunSeconds=420"; Actions = "" }
)
if ($List) {
    foreach ($s in $steps) { "{0,-18} {1,-6} {2}" -f $s.Name, $(if ($s.Core) { "core" } else { "full" }), $s.What }
    "canary-generate    (first run, or -RegenerateCanary): a single-player AutoRun of $CanarySourceSave saves $canarySave and $canaryLost"
    return
}

$Only = @($Only | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$selected = @($steps | Where-Object {
    if ($Only.Count -gt 0) { $Only -contains $_.Name } elseif ($Full) { $true } else { $_.Core } })
foreach ($o in $Only) { if (-not ($steps | Where-Object Name -eq $o)) { throw "Unknown step '$o'. Steps: $(($steps | ForEach-Object Name) -join ', ')" } }
if ($selected.Count -eq 0) { throw "No steps selected" }

# Every check of a step: { Ok, Text }.
function New-Ctx($name, $dir) { [pscustomobject]@{ Name = $name; Dir = $dir; Start = (Get-Date); Logs = @{ 1 = @(); 2 = @() }; Out = @(); Checks = New-Object System.Collections.Generic.List[object] } }
function Need($ctx, [bool]$ok, [string]$text) { $ctx.Checks.Add([pscustomobject]@{ Ok = $ok; Text = $text }) }
function Info($ctx, [string]$text) { $ctx.Checks.Add([pscustomobject]@{ Ok = $null; Text = $text }) }
function Hits($ctx, [int]$w, [string]$pattern) { , @($ctx.Logs[$w] | Where-Object { $_ -match $pattern }) }
function Has($ctx, [int]$w, [string]$pattern) { (Hits $ctx $w $pattern).Count -gt 0 }
function IndexOf($ctx, [int]$w, [string]$pattern) { $l = $ctx.Logs[$w]; for ($i = 0; $i -lt $l.Count; $i++) { if ($l[$i] -match $pattern) { return $i } }; -1 }
function After($ctx, [int]$w, [int]$from, [string]$pattern) { $l = $ctx.Logs[$w]; if ($from -lt 0 -or $from -ge $l.Count - 1) { return , @() }; , @($l[($from + 1)..($l.Count - 1)] | Where-Object { $_ -match $pattern }) }
function Short([string]$s) { if ($s.Length -gt 200) { $s.Substring(0, 200) + "..." } else { $s } }

function Check-Basics($ctx, [int[]]$windows) {
    foreach ($w in $windows) {
        Need $ctx ($ctx.Logs[$w].Count -gt 0) "window ${w}: log written"
        Need $ctx (Has $ctx $w "Recording finished after") "window ${w}: recording finished"
        $f = Hits $ctx $w "AutoRun: FAILED"
        Need $ctx ($f.Count -eq 0) "window ${w}: no AutoRun failure$(if ($f.Count) { ': ' + (Short $f[0]) })"
        $e = Hits $ctx $w "\[ERROR\]"
        if ($e.Count -gt 0) { Info $ctx "window ${w}: $($e.Count) [ERROR] line(s), first: $(Short $e[0])" }
    }
    $t = @($ctx.Out | Where-Object { $_ -match "TIMEOUT batch|ERROR dialog open|EXCEPTION:" })
    Need $ctx ($t.Count -eq 0) "run-tests: no timeout, dialog or exception$(if ($t.Count) { ': ' + (Short $t[0]) })"
}
function Check-Session($ctx) {
    Need $ctx (Has $ctx 1 "AutoSession: host for 2 player") "window 1 hosts the lobby"
    Need $ctx (Has $ctx 2 "AutoSession: game 1 of \d+ starting") "window 2 found the LAN lobby and joined"
    foreach ($w in 1, 2) { Need $ctx (Has $ctx $w "Lockstep: session game as player") "window ${w}: lockstep session game started" }
}
function Check-Sync($ctx) {
    foreach ($w in 1, 2) {
        $d = Hits $ctx $w "Lockstep: DESYNC at tick"
        Need $ctx ($d.Count -eq 0) "window ${w}: no DESYNC$(if ($d.Count) { ' (' + $d.Count + ', first: ' + (Short $d[0]) + ')' })"
        $s = (Hits $ctx $w "Lockstep: in sync with player").Count
        Need $ctx ($s -ge 1) "window ${w}: in sync lines ($s)"
    }
}
function Check-Smoothness($ctx, [switch]$Required) {
    foreach ($w in 1, 2) {
        $lines = Hits $ctx $w "RenderSmoothness: "
        $jitter = @($lines | Where-Object { $_ -match "JITTER" })
        Need $ctx ($jitter.Count -eq 0) "window ${w}: RenderSmoothness below 30%$(if ($jitter.Count) { ': ' + (Short $jitter[0]) })"
        if ($Required) { Need $ctx ($lines.Count -gt 0) "window ${w}: RenderSmoothness measured ($($lines.Count) line(s))" }
        $max = 0.0; $total = ""
        foreach ($l in $lines) {
            if ($l -match "RenderSmoothness: ([\d.]+)% reversals \((\d+) of (\d+)") { if ([int64]$Matches[3] -ge 2000) { $max = [Math]::Max($max, [double]::Parse($Matches[1], $inv)) } }
            if ($l -match "total ([\d.]+)% of (\d+)") { $total = "$($Matches[1])% of $($Matches[2])" }
        }
        if ($lines.Count) { Info $ctx ("window ${w}: RenderSmoothness total {0}, worst 10 s {1:N2}% (normal 0.7-16%)" -f $total, $max) }
    }
}
function Check-CanaryLog($ctx, [int[]]$windows) {
    if (-not $haveCanary) { return }
    foreach ($w in $windows) {
        $no = Hits $ctx $w "Canary: (main menu lists|campaign files list) \S+: no"
        Need $ctx ($no.Count -eq 0) "window ${w}: the main menu never missed a canary$(if ($no.Count) { ': ' + (Short $no[0]) })"
        $yes = (Hits $ctx $w "Canary: main menu lists $canarySave`: yes").Count
        Need $ctx ($yes -ge 1) "window ${w}: the game's own save list showed $canarySave on the main menu ($yes time(s))"
        $inv2 = Hits $ctx $w "Canary: main menu lists .*the game's check: invalid"
        Need $ctx ($inv2.Count -eq 0) "window ${w}: the game's check calls the canary valid$(if ($inv2.Count) { ': ' + (Short $inv2[0]) })"
    }
}

# After every step: canary files, deletions in the canary folders, the real folders.
function Check-Files($ctx, $folderBefore) {
    foreach ($c in $canaryRecords) {
        if (-not (Test-Path $c.Path)) { Need $ctx $false "canary DELETED: $($c.Path)"; continue }
        $f = Get-Item $c.Path
        $sha = (Get-FileHash $c.Path -Algorithm SHA256).Hash
        $same = $sha -eq $c.Sha -and $f.Length -eq $c.Length -and $f.LastWriteTimeUtc -eq $c.Time
        Need $ctx $same "canary unchanged: $($c.Path)$(if (-not $same) { " (sha $($c.Sha.Substring(0,12)) -> $($sha.Substring(0,12)), size $($c.Length) -> $($f.Length), time $($c.Time.ToString('o')) -> $($f.LastWriteTimeUtc.ToString('o')))" })"
    }
    foreach ($folder in $folderBefore.Keys) {
        $now = Get-Listing $folder
        $gone = @($folderBefore[$folder].Keys | Where-Object { $_ -notmatch '\\' -and $_ -match '\.(zxsav|zxcheck|zxcampaign)$' -and -not $now.ContainsKey($_) })
        Need $ctx ($gone.Count -eq 0) "nothing deleted in $folder$(if ($gone.Count) { ': ' + ($gone -join ', ') })"
        $changed = @(Compare-Listing $folderBefore[$folder] $now (Split-Path $folder -Leaf) | Where-Object { $_ -notmatch 'DELETED' })
        if ($changed.Count) { Info $ctx "$($changed.Count) other change(s) in ${folder}: $(Short (($changed | Select-Object -First 4) -join '; '))" }
    }
    foreach ($f in $realFolders) {
        $diff = @(Compare-Listing $realBefore[$f] (Get-Listing $f) "REAL")
        Need $ctx ($diff.Count -eq 0) "real folder unchanged: $f$(if ($diff.Count) { ' -- ' + (($diff | Select-Object -First 5) -join '; ') })"
    }
}

# ---------------------------------------------------------------- the step checks ----------------------------------------
$checks = @{
    "coop" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx; Check-Sync $ctx; Check-Smoothness $ctx -Required
        foreach ($w in 1, 2) { Need $ctx ((Hits $ctx $w "^.*\] Bot: ").Count -ge 5) "window ${w}: the bot gave orders ($((Hits $ctx $w '\] Bot: ').Count))" }
        Need $ctx (Has $ctx 2 "TestSlowFramesInstance2Ms: every frame sleeps") "window 2 is the slow PC"
        Need $ctx (Has $ctx 1 "TestLatencyMs: every lockstep message waits") "latency simulated"
        $rec = Hits $ctx 1 "Replay: recording this game into "
        if ($rec.Count) { $script:replayName = Split-Path (($rec[-1] -split "Replay: recording this game into ", 2)[1].Trim()) -Leaf; Info $ctx "host replay: $script:replayName" }
        Need $ctx ($rec.Count -gt 0) "the host recorded a replay"
        Check-SaveGuard $ctx
    }
    "replay-verify" = {
        param($ctx)
        Check-Basics $ctx 1
        $v = Hits $ctx 1 "REPLAY VERIFIED: 0 DESYNCS"
        Need $ctx ($v.Count -ge 1) "REPLAY VERIFIED$(if ($v.Count) { ': ' + (Short $v[0]) })"
        $d = Hits $ctx 1 "REPLAY DESYNC AT TICK|REPLAY ENDED EARLY"
        Need $ctx ($d.Count -eq 0) "no replay desync$(if ($d.Count) { ': ' + (Short $d[0]) })"
    }
    "one-fuzz" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx; Check-Sync $ctx; Check-Smoothness $ctx -Required
        foreach ($w in 1, 2) { Need $ctx ((Hits $ctx $w "\] Bot: ").Count -ge 5) "window ${w}: the bot gave orders" }
    }
    "versus-smoke" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx; Check-Sync $ctx
        foreach ($w in 1, 2) { Need $ctx (Has $ctx $w "ChatTest: sent '/t team hello") "window ${w}: team chat line sent" }
    }
    "energy-buildmenu" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx; Check-Sync $ctx
        foreach ($w in 1, 2) {
            $f = Hits $ctx $w "UiTest: FAIL"
            Need $ctx ($f.Count -eq 0) "window ${w}: no UiTest FAIL$(if ($f.Count) { ' (' + $f.Count + ', first: ' + (Short $f[0]) + ')' })"
            Need $ctx (Has $ctx $w "UiTest: PASS EnergyArea: A cursor accepts") "window ${w}: energy area: own area accepted (cursor)"
            Need $ctx (Has $ctx $w "UiTest: PASS EnergyArea: B cursor refuses") "window ${w}: energy area: other settlement's area refused (cursor)"
            Need $ctx (Has $ctx $w "UiTest: PASS EnergyArea: the tick refused the building order inside") "window ${w}: energy area: the tick refused the order"
            Need $ctx (Has $ctx $w "UiTest: PASS EnergyArea: the building in the own area") "window ${w}: energy area: the own building stands"
            Need $ctx (Has $ctx $w "UiTest: PASS EnergyArea: refund: every refused order") "window ${w}: energy area: refused orders refunded"
            Need $ctx (Has $ctx $w "UiTest: PASS .*real per-frame cursor accepts") "window ${w}: real per-frame cursor probe accepts in the own area"
            Need $ctx (Has $ctx $w "UiTest: PASS .*real per-frame cursor refuses") "window ${w}: real per-frame cursor probe refuses in the other area"
            Need $ctx (Has $ctx $w "UiTest: PASS .*real cursor used the own settlement") "window ${w}: real cursor used the own grid and Command Center"
            Need $ctx (Has $ctx $w "UiTest: PASS BuildMenu: build categories shown") "window ${w}: build menu shows categories"
            Need $ctx (Has $ctx $w "UiTest: PASS BuildMenu: .* can be placed next to the own Command Center") "window ${w}: build menu placement next to the own Command Center"
        }
    }
    "features" = {
        param($ctx)
        # Window 2 leaves with Exit (no save) at the end, so only the host must record to the end.
        Check-Basics $ctx 1; Check-Session $ctx; Check-Sync $ctx
        foreach ($w in 1, 2) {
            # A new map starts with only the Command Center: no building that trains, so the queue test has nothing to
            # cancel (it needs a save with a Barracks, like the upstream author's alphabeta12). Logged, not failed.
            $noTrainer = Has $ctx $w "UiTest: FAIL queue test: no building that trains"
            $f = @(Hits $ctx $w "UiTest: FAIL" | Where-Object { $_ -notmatch "queue test: no building that trains" })
            Need $ctx ($f.Count -eq 0) "window ${w}: no UiTest FAIL$(if ($f.Count) { ' (' + $f.Count + ', first: ' + (Short $f[0]) + ')' })"
            if ($noTrainer) { Info $ctx "window ${w}: QueueTest skipped (new map: no building that trains)" }
            else { Need $ctx (Has $ctx $w "UiTest: PASS queue icon click cancels one order through lockstep") "window ${w}: QueueTest" }
            Need $ctx ((Hits $ctx $w "UiTest: PASS").Count -ge 3) "window ${w}: UiTest checks passed ($((Hits $ctx $w 'UiTest: PASS').Count))"
            $cf = Hits $ctx $w "ChatTest: FAIL"
            Need $ctx ($cf.Count -eq 0 -and (Hits $ctx $w "ChatTest: PASS").Count -ge 5) "window ${w}: ChatTest ($((Hits $ctx $w 'ChatTest: PASS').Count) PASS, $($cf.Count) FAIL)"
        }
        Need $ctx (Has $ctx 1 "MapPing: player 2 pinged cell") "window 1 received window 2's ping"
        Need $ctx (Has $ctx 2 "MapPing: player 1 pinged cell") "window 2 received window 1's ping"
        Need $ctx ((Has $ctx 1 "PauseVote: Game paused: all players agreed") -or (Has $ctx 2 "PauseVote: Game paused: all players agreed")) "pause vote: paused after both agreed"
        Need $ctx ((Has $ctx 1 "PauseVote: .*resumed the game") -or (Has $ctx 2 "PauseVote: .*resumed the game")) "pause vote: resumed"
        $esc = Hits $ctx 1 "EscTest: (\d+) ticks ran in 10 s"
        $n = 0; if ($esc.Count -and $esc[0] -match "EscTest: (\d+) ticks") { $n = [int]$Matches[1] }
        Need $ctx ($n -ge 150) "EscTest: the game ran on with the menu open ($n ticks in 10 s)"
        Need $ctx (Has $ctx 1 "SaveButton: saved at tick") "SaveTest: the host saved"
        Need $ctx (Has $ctx 2 "PauseVote: the host saved the game as") "SaveTest: the client was told"
        $as = Hits $ctx 1 "SaveButton: saving as '(.+)' at tick"
        if ($as.Count -and $as[0] -match "saving as '(.+)' at tick") {
            $file = Join-Path $docs "Saves.tests\Multiplayer\$($Matches[1]).zxsav"
            Need $ctx ((Test-Path $file) -and (Get-Item $file).LastWriteTime -ge $ctx.Start) "SaveTest: the save is in the host's multiplayer folder ($file)"
            $sp = Join-Path $docs "Saves.tests\$($Matches[1]).zxsav"
            Need $ctx (-not (Test-Path $sp) -or (Get-Item $sp).LastWriteTime -lt $ctx.Start) "SaveTest: nothing written into the single-player folder ($sp)"
        }
        Check-Exit $ctx 2 1 "Lockstep: player 2 left"
    }
    "desync-livefix" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx
        Need $ctx (Has $ctx 2 "Test: instance 2 makes a deliberate desync at tick 300") "window 2 made the desync"
        Need $ctx ((Has $ctx 1 "Lockstep: DESYNC at tick 300") -or (Has $ctx 2 "Lockstep: DESYNC at tick 300")) "the DESYNC was found at tick 300"
        Need $ctx ((Has $ctx 1 "LIVE FIX VERIFIED") -or (Has $ctx 2 "LIVE FIX VERIFIED")) "LIVE FIX VERIFIED"
        foreach ($w in 1, 2) {
            $bad = Hits $ctx $w "LIVE FIX FAILED|Session: RESYNC"
            Need $ctx ($bad.Count -eq 0) "window ${w}: no failed fix and no reload$(if ($bad.Count) { ': ' + (Short $bad[0]) })"
            $later = @((Hits $ctx $w "Lockstep: in sync with player \d+ at tick (\d+)") | Where-Object { $_ -match "at tick (\d+)" -and [int]$Matches[1] -gt 300 })
            Need $ctx ($later.Count -ge 1) "window ${w}: in sync after the fix ($($later.Count) line(s))"
        }
    }
    "desync-reload" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx
        Need $ctx ((Has $ctx 1 "Lockstep: DESYNC at tick 300") -or (Has $ctx 2 "Lockstep: DESYNC at tick 300")) "the DESYNC was found at tick 300"
        Need $ctx (Has $ctx 1 "Session: automatic resync 1 of at most 3") "the host started the automatic reload"
        Need $ctx (Has $ctx 2 "Session: RESYNC: the host reloads the game") "the client reloaded"
        Need $ctx (Has $ctx 1 "Session: Reloaded from the host's game") "the host reloaded the game"
        $at = IndexOf $ctx 1 "Session: RESYNC \("
        Need $ctx ((After $ctx 1 $at "Lockstep: in sync with player 2").Count -ge 1) "window 1: in sync with player 2 after the reload"
        $at2 = IndexOf $ctx 2 "Session: RESYNC: the host reloads"
        Need $ctx ((After $ctx 2 $at2 "Lockstep: in sync with player 1").Count -ge 1) "window 2: in sync with the host after the reload"
        foreach ($w in 1, 2) { $i = IndexOf $ctx $w "Session: RESYNC"; $d = After $ctx $w $i "Lockstep: DESYNC"; Need $ctx ($i -ge 0 -and $d.Count -eq 0) "window ${w}: no DESYNC after the reload$(if ($d.Count) { ': ' + (Short $d[0]) })" }
    }
    "rejoin" = {
        param($ctx)
        Check-Basics $ctx 1, 2; Check-Session $ctx
        Need $ctx (Has $ctx 2 "Session: test breaks the connection to the host at tick") "window 2 dropped its connection"
        Need $ctx (Has $ctx 2 "AutoSession: rejoin test joins") "window 2 joined again"
        Need $ctx (Has $ctx 1 "Session: RESYNC \(reconnect\)") "the host reloaded for the returning player"
        Need $ctx (Has $ctx 2 "Session: RESYNC: the host reloads") "window 2 loaded the host's game again"
        $at = IndexOf $ctx 1 "Session: RESYNC \(reconnect\)"
        Need $ctx ((After $ctx 1 $at "Lockstep: in sync with player 2").Count -ge 1) "in sync with player 2 after the rejoin"
        foreach ($w in 1, 2) { $d = Hits $ctx $w "Lockstep: DESYNC"; Need $ctx ($d.Count -eq 0) "window ${w}: no DESYNC$(if ($d.Count) { ': ' + (Short $d[0]) })" }
    }
    "back-to-back-one" = { param($ctx); Check-BackToBack $ctx }
}
# The save guard (CampaignGuard) on the fake Documents folder of the co-op step (TestDocumentsFolder).
function Check-SaveGuard($ctx) {
    if (-not $haveCanary) { Need $ctx $false "no canary: the save guard check needs one"; return }
    foreach ($w in 1, 2) { Need $ctx (Has $ctx $w "guard works on TestDocumentsFolder") "window ${w}: the guard worked on the fake Documents folder" }
    Need $ctx ((Has $ctx 1 "CampaignGuard: RECOVERED $canaryLost") -or (Has $ctx 2 "CampaignGuard: RECOVERED $canaryLost")) "the guard reported RECOVERED $canaryLost"
    $src = Join-Path $fakeDocs "Saves.i2\$canaryLost.zxsav"
    $dst = Join-Path $fakeDocs "Saves\$canaryLost.zxsav"
    Need $ctx (Test-Path $dst) "$canaryLost is back in the fake Saves"
    if ((Test-Path $dst) -and (Test-Path $src)) {
        Need $ctx ((Get-FileHash $dst).Hash -eq (Get-FileHash $src).Hash) "the recovered save is an exact copy"
        Need $ctx (Test-Path ([IO.Path]::ChangeExtension($dst, ".zxcheck"))) "its .zxcheck came along"
    }
    Need $ctx (Test-Path $src) "the source in Saves.i2 is still there (copied, never moved)"
    foreach ($w in 1, 2) { $d = Hits $ctx $w "CampaignGuard: DeleteSaveGames.*REFUSED"; if ($d.Count) { Info $ctx "window ${w}: refused delete: $(Short $d[0])" } }
    if ($campaignCanary) {
        $m = Join-Path $fakeDocs "_WinSavedGames\Saves\$($campaignCanary.Name)"
        Need $ctx (Test-Path $m) "the campaign canary is mirrored to the fake Saved Games ($m)"
    }
}
function Check-BackToBack($ctx) {
    Check-Basics $ctx 1, 2; Check-Session $ctx; Check-Sync $ctx
    Need $ctx (Has $ctx 1 "AutoSession: everyone is ready, starting game 2 of 2") "the host started game 2 in the same process"
    Need $ctx (Has $ctx 2 "AutoSession: game 2 of 2 starting") "the client joined game 2 in the same process"
    foreach ($w in 1, 2) {
        Need $ctx ((Hits $ctx $w "Recording finished after").Count -ge 2) "window ${w}: both games recorded to the end ($((Hits $ctx $w 'Recording finished after').Count))"
        $g2 = IndexOf $ctx $w "AutoSession: (everyone is ready, starting game 2|game 2 of 2 starting)"
        Need $ctx ((After $ctx $w $g2 "Lockstep: in sync with player").Count -ge 1) "window ${w}: in sync in game 2"
        if ($haveCanary) { Need $ctx ((Hits $ctx $w "Canary: main menu lists $canarySave`: yes").Count -ge 2) "window ${w}: the canary was listed on the main menu before both games" }
    }
}
function Check-Exit($ctx, [int]$leaver, [int]$stayer, [string]$stayerLine) {
    # The basics, session and sync checks are the caller's (features).
    Need $ctx ($ctx.Logs[$leaver].Count -gt 0) "window ${leaver}: log written"
    Need $ctx (Has $ctx $leaver "ExitTest: (host|client) leaves with Exit \(no save\)") "window ${leaver} left with Exit (no save)"
    Need $ctx (Has $ctx $leaver "ExitTest: on the main menu .*: PASS") "window ${leaver}: the main menu lists its own saves at once"
    Need $ctx (Has $ctx $leaver "ExitTest: PASS after the session ended") "window ${leaver}: save folder and list right after the session ended"
    $f = Hits $ctx $leaver "ExitTest: .*FAIL"
    Need $ctx ($f.Count -eq 0) "window ${leaver}: no ExitTest FAIL$(if ($f.Count) { ': ' + (Short $f[0]) })"
    Need $ctx (Has $ctx $stayer $stayerLine) "window ${stayer} saw the other leave"
}

# Offline: evaluate one step's checks on logs that already exist (no game started), e.g. to re-judge a batch:
#   .\tools\test-programme.ps1 -CheckLogs <folder with TheyHunger.log and TABMultiplayer.i2.log> -Only coop
if ($CheckLogs) {
    $haveCanary = $true; $canaryRecords = @(); $realFolders = @(); $fakeDocs = Join-Path $CheckLogs "fake-docs"
    foreach ($name in $Only) {
        $ctx = New-Ctx $name $CheckLogs
        $ctx.Start = (Get-Date).AddYears(-1)
        foreach ($w in 1, 2) { $file = Join-Path $CheckLogs $(if ($w -eq 1) { "TheyHunger.log" } else { "TheyHunger.i$w.log" }); if (Test-Path $file) { $ctx.Logs[$w] = @(Get-Content $file) } }
        $rt = Join-Path $CheckLogs "run-tests.txt"; if (Test-Path $rt) { $ctx.Out = @(Get-Content $rt) }
        & $checks[$name] $ctx
        Check-CanaryLog $ctx $(if (($steps | Where-Object Name -eq $name).Parallel -eq 1) { @(1) } else { @(1, 2) })
        Write-Host "== $name"
        $ctx.Checks | ForEach-Object { Write-Host ("{0}  {1}" -f $(if ($_.Ok -eq $true) { "PASS" } elseif ($_.Ok -eq $false) { "FAIL" } else { "info" }), $_.Text) }
    }
    return
}
# ---------------------------------------------------------------- safety first -------------------------------------------
if (@(Get-Process TheyAreBillions -ErrorAction SilentlyContinue).Count -gt 0) { throw "The game is running. Close it first (and make sure the user is not playing)." }
$iniPath = Join-Path $mod "TheyHunger.ini"
if (Test-Path "$iniPath.before-run-tests") {
    throw "$iniPath.before-run-tests exists: an earlier run did not finish. Restore it first: Copy-Item '$iniPath.before-run-tests' '$iniPath' -Force; Remove-Item '$iniPath.before-run-tests'"
}
$lock = Join-Path $mod "test-programme.lock"
if (Test-Path $lock) {
    $other = (Get-Content $lock -Raw).Trim()
    if ($other -and (Get-Process -Id ([int]$other) -ErrorAction SilentlyContinue)) { throw "Another test programme runs (pid $other)" }
}
Set-Content $lock $PID
$iniHashBefore = (Get-FileHash $iniPath -Algorithm SHA256).Hash

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$outDir = Join-Path $runsDir "_programme\$stamp"
New-Item -ItemType Directory -Force $outDir | Out-Null
$fakeDocs = Join-Path $outDir "fake-docs"
$progressFile = Join-Path $outDir "programme.log"
function Say([string]$msg) {
    $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $msg
    Write-Host $line -ForegroundColor Cyan
    # A reader (tail -f, an editor, antivirus) can hold the file a moment: retry, and never abort the programme for a log line.
    for ($i = 0; $i -lt 20; $i++) { try { [System.IO.File]::AppendAllText($progressFile, $line + "`r`n"); break } catch { Start-Sleep -Milliseconds 100 } }
}

function Get-SavedGamesSaves {
    $root = $null
    try {
        $v = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders" -ErrorAction Stop)."{4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4}"
        if ($v) { $root = [Environment]::ExpandEnvironmentVariables($v) }
    } catch { }
    if (-not $root) { $root = Join-Path $env:USERPROFILE "Saved Games" }
    Join-Path $root "My Games\They Are Billions\Saves"
}
$realFolders = @((Join-Path $docs "Saves"), (Get-SavedGamesSaves))

# Read-only listing of a folder tree: relative path -> "length|lastWriteUtcTicks[|sha256]".
function Get-Listing([string]$root, [switch]$Hash) {
    $map = @{}
    if (-not (Test-Path $root)) { return $map }
    foreach ($f in Get-ChildItem $root -Recurse -File -Force -ErrorAction SilentlyContinue) {
        # Steam's own Auto-Cloud bookkeeping: Steam rewrites it whenever it launches the game (window 1 starts through
        # Steam), so it changes in every step; it is not a save and the mod never writes it.
        if ($f.Name -ieq "steam_autocloud.vdf") { continue }
        $rel = $f.FullName.Substring($root.Length).TrimStart('\')
        $v = "{0}|{1}" -f $f.Length, $f.LastWriteTimeUtc.Ticks
        if ($Hash) { try { $v += "|" + (Get-FileHash $f.FullName -Algorithm SHA256).Hash } catch { $v += "|unreadable" } }
        $map[$rel] = $v
    }
    $map
}
function Compare-Listing($before, $after, [string]$label) {
    $diff = @()
    foreach ($k in $before.Keys) {
        if (-not $after.ContainsKey($k)) { $diff += "$label\${k}: DELETED" }
        elseif ($before[$k] -ne $after[$k]) { $diff += "$label\${k}: CHANGED ($($before[$k]) -> $($after[$k]))" }
    }
    foreach ($k in $after.Keys) { if (-not $before.ContainsKey($k)) { $diff += "$label\${k}: ADDED ($($after[$k]))" } }
    $diff | Sort-Object
}

# ---------------------------------------------------------------- cleanup (also on Ctrl+C) -------------------------------
$script:aborted = $true
$script:results = New-Object System.Collections.Generic.List[object]
$realBefore = @{}
$realBeforeHash = @{}
$canaryRecords = @()
$canaryFolders = @()

function Write-Summary {
    $lines = @()
    $lines += "Test programme $stamp ($(if ($Only.Count) { 'only ' + ($Only -join ',') } elseif ($Full) { 'full' } else { 'core' })), mod folder $mod"
    $lines += ""
    $lines += "{0,-18} {1,-6} {2,7}  {3}" -f "Step", "Result", "Minutes", "Details"
    $lines += "{0,-18} {1,-6} {2,7}  {3}" -f "----", "------", "-------", "-------"
    foreach ($r in $script:results) { $lines += "{0,-18} {1,-6} {2,7:N1}  {3}" -f $r.Step, $r.Result, $r.Minutes, $r.Detail }
    $fails = @($script:results | Where-Object { $_.Result -eq "FAIL" }).Count
    $lines += ""
    $lines += $(if ($script:aborted) { "PROGRAMME ABORTED (Ctrl+C or an error): not a release gate result" } elseif ($fails -eq 0) { "ALL PASS" } else { "$fails STEP(S) FAILED" })
    $lines += "Per step: $outDir\<step>\checks.txt (every check), run-tests.txt, TheyHunger*.log"
    Set-Content -Path (Join-Path $outDir "summary.txt") -Value $lines -Encoding UTF8
    Write-Host ""
    $lines | ForEach-Object { Write-Host $_ }
}

try {
# ---------------------------------------------------------------- canary: generate once ----------------------------------
Say "=== test programme: $($selected.Count) step(s): $(($selected | ForEach-Object Name) -join ', ')"
Say "results in $outDir"
New-Item -ItemType Directory -Force $canaryStore | Out-Null
$haveCanary = (Test-Path (Join-Path $canaryStore "$canarySave.zxsav")) -and (Test-Path (Join-Path $canaryStore "$canaryLost.zxsav"))

function Invoke-RunTests($step, [string]$stepDir, [string]$extra, [string]$actions, [string]$save, [int]$parallel, [int]$timeout) {
    Get-ChildItem $mod -Filter "*.trigger" -ErrorAction SilentlyContinue | Remove-Item -Force
    # A window of the previous step may still be closing.
    $deadline = (Get-Date).AddSeconds(90)
    while (@(Get-Process TheyAreBillions -ErrorAction SilentlyContinue).Count -gt 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }
    $out = Join-Path $stepDir "run-tests.txt"
    $params = @{ Runs = 1; Parallel = $parallel; Save = $save; Extra = $extra; GameDir = $GameDir; RunTimeoutSec = $timeout }
    if ($actions) { $params.Actions = $actions }
    Set-Content $out "run-tests.ps1 -Runs 1 -Parallel $parallel -Save '$save' -RunTimeoutSec $timeout -Extra '$extra' -Actions '$actions'" -Encoding UTF8
    $err = $null
    try { & $runTests @params *>&1 | ForEach-Object { $s = "$_"; Add-Content -Path $out -Value $s -Encoding UTF8 -ErrorAction SilentlyContinue; Write-Host $s } }
    catch { $err = $_.Exception.Message; Add-Content $out "EXCEPTION: $err" -Encoding UTF8 }
    $err
}

# The mod logs of the step's batch (run-tests keeps them in runs\_logs\<batch start>-batch1).
function Get-StepLogs([datetime]$since, [string]$stepDir) {
    $logs = @{ 1 = @(); 2 = @() }
    $keep = Get-ChildItem (Join-Path $runsDir "_logs") -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.CreationTime -ge $since.AddSeconds(-5) } | Sort-Object Name | Select-Object -Last 1
    if (-not $keep) { return $logs }
    foreach ($w in 1, 2) {
        $name = if ($w -eq 1) { "TheyHunger.log" } else { "TheyHunger.i$w.log" }
        $file = Join-Path $keep.FullName $name
        if (Test-Path $file) { Copy-Item $file $stepDir; $logs[$w] = @(Get-Content $file) }
    }
    $logs
}

if ($RegenerateCanary -or -not $haveCanary) {
    $t0 = Get-Date
    $stepDir = Join-Path $outDir "canary-generate"; New-Item -ItemType Directory -Force $stepDir | Out-Null
    $own = Join-Path $docs "Saves.tests"
    foreach ($n in $canarySave, $canaryLost) { foreach ($ext in ".zxsav", ".zxcheck") { Remove-Item (Join-Path $own "$n$ext") -Force -ErrorAction SilentlyContinue } }
    Say "== canary-generate: a single-player AutoRun of '$CanarySourceSave' saves $canarySave and $canaryLost"
    $err = Invoke-RunTests $null $stepDir "NetMode=off;AutoSession=off;RecordTicks=600;TestMaxRunSeconds=240" "6:1:CanarySave-$canarySave,10:1:CanarySave-$canaryLost" $CanarySourceSave 1 400
    $logs = Get-StepLogs $t0 $stepDir
    $valid = @($logs[1] | Where-Object { $_ -match "Canary: saved single-player save .*\(exists True, the game's check: valid\)" }).Count
    $ok = -not $err -and $valid -ge 2
    foreach ($n in $canarySave, $canaryLost) { foreach ($ext in ".zxsav", ".zxcheck") { if (-not (Test-Path (Join-Path $own "$n$ext"))) { $ok = $false } } }
    if ($ok) {
        foreach ($n in $canarySave, $canaryLost) { foreach ($ext in ".zxsav", ".zxcheck") { Copy-Item (Join-Path $own "$n$ext") $canaryStore -Force } }
        $haveCanary = $true
    }
    $script:results.Add([pscustomobject]@{ Step = "canary-generate"; Result = $(if ($ok) { "PASS" } else { "FAIL" }); Minutes = ((Get-Date) - $t0).TotalMinutes
        Detail = $(if ($ok) { "saved by the game, valid; kept in $canaryStore" } else { "no valid canary ($valid valid save line(s); $err): canary checks are off" }) })
    Say "canary-generate: $($script:results[$script:results.Count - 1].Result)"
}

# Optional campaign canary: a real campaign file, copied once (read only from its source).
if ($CampaignCanaryFrom) {
    $src = $CampaignCanaryFrom
    if ($src -eq "auto") {
        $src = Get-ChildItem (Join-Path $docs "Saves") -Filter "*.zxcampaign" -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -notmatch '~' } |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if ($src -and (Test-Path $src)) {
        Get-ChildItem $canaryStore -Filter "*.zxcampaign" | Remove-Item -Force
        Copy-Item $src $canaryStore
        Say "campaign canary: $(Split-Path $src -Leaf) copied into the canary store"
    } else { Say "campaign canary: '$CampaignCanaryFrom' not found; none used" }
}
$campaignCanary = Get-ChildItem $canaryStore -Filter "*.zxcampaign" -File -ErrorAction SilentlyContinue | Select-Object -First 1

# ---------------------------------------------------------------- canary: put in place, record ---------------------------
Say "real folders (read only): $($realFolders -join '; ')"
foreach ($f in $realFolders) { $realBefore[$f] = Get-Listing $f; $realBeforeHash[$f] = Get-Listing $f -Hash }
Say ("real folders: {0} file(s) hashed" -f (($realBeforeHash.Values | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum))

$canaryFolders = @((Join-Path $docs "Saves.tests"), (Join-Path $docs "Saves.tests.i2"), (Join-Path $fakeDocs "Saves"))
if ($haveCanary) {
    foreach ($folder in $canaryFolders) {
        New-Item -ItemType Directory -Force $folder | Out-Null
        foreach ($ext in ".zxsav", ".zxcheck") { Copy-Item (Join-Path $canaryStore "$canarySave$ext") $folder -Force }
        if ($campaignCanary) { Copy-Item $campaignCanary.FullName $folder -Force }
    }
    # The save guard's case: a single-player save that only exists in an old instance folder (Saves.i2) of the fake Documents.
    $lostDir = Join-Path $fakeDocs "Saves.i2"
    New-Item -ItemType Directory -Force $lostDir | Out-Null
    foreach ($ext in ".zxsav", ".zxcheck") { Copy-Item (Join-Path $canaryStore "$canaryLost$ext") $lostDir -Force }
    foreach ($folder in $canaryFolders + @($lostDir)) {
        foreach ($f in Get-ChildItem $folder -File | Where-Object { $_.Name -like "zz-canary*" -or ($campaignCanary -and $_.Name -eq $campaignCanary.Name) }) {
            $canaryRecords += [pscustomobject]@{ Path = $f.FullName; Length = $f.Length; Time = $f.LastWriteTimeUtc; Sha = (Get-FileHash $f.FullName -Algorithm SHA256).Hash }
        }
    }
    $names = @($canarySave) + $(if ($campaignCanary) { @($campaignCanary.Name) } else { @() })
    Set-Content $canaryNamesFile $names
    $canaryRecords | ForEach-Object { "{0}  {1}  {2:o}  {3}" -f $_.Sha, $_.Length, $_.Time, $_.Path } | Set-Content (Join-Path $outDir "canary-before.txt")
    Say "canary in place: $($canaryRecords.Count) file(s) in $($canaryFolders.Count + 1) folder(s); campaign canary: $(if ($campaignCanary) { $campaignCanary.Name } else { 'none (-CampaignCanaryFrom)' })"
} else {
    Remove-Item $canaryNamesFile -Force -ErrorAction SilentlyContinue
    Say "NO CANARY: canary checks are off for this programme"
}

# ---------------------------------------------------------------- run ----------------------------------------------------
$script:replayName = $null
foreach ($step in $selected) {
    $t0 = Get-Date
    $stepDir = Join-Path $outDir $step.Name; New-Item -ItemType Directory -Force $stepDir | Out-Null
    $ctx = New-Ctx $step.Name $stepDir
    $extra = $step.Extra
    if ($step.Name -eq "replay-verify") {
        $name = $script:replayName
        if (-not $name) {
            # Not in this programme: the newest host replay (not -iN) with recorded hashes.
            $name = Get-ChildItem (Join-Path $mod "replays") -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -notmatch '-i\d+$' -and $_.Name -notlike 'zip-*' -and (Test-Path (Join-Path $_.FullName "replay.txt")) } |
                Sort-Object Name | Select-Object -Last 1 -ExpandProperty Name
            if ($name) { Info $ctx "no co-op replay in this programme; using the newest host replay $name" }
        }
        if (-not $name) { $script:results.Add([pscustomobject]@{ Step = $step.Name; Result = "SKIP"; Minutes = 0; Detail = "no replay to verify" }); continue }
        $replayFile = Join-Path $mod "replays\$name\replay.txt"
        if (-not (Test-Path $replayFile)) { $script:results.Add([pscustomobject]@{ Step = $step.Name; Result = "FAIL"; Minutes = 0; Detail = "replay file missing: $replayFile" }); continue }
        $last = 0
        foreach ($l in [IO.File]::ReadLines($replayFile)) { if ($l.StartsWith("H`t")) { $last = [int]($l.Split("`t")[1]) } }
        if ($last -eq 0) { $script:results.Add([pscustomobject]@{ Step = $step.Name; Result = "FAIL"; Minutes = 0; Detail = "replay $name has no recorded state hashes" }); continue }
        $extra = "NetMode=off;AutoSession=off;RestoreSaveOnStart=;PlayReplay=$name;FastForwardSpeed=10;VerifyDeterminism=true;RecordTicks=$($last + 90);TestMaxRunSeconds=360"
        Info $ctx "replay $name, recorded hashes up to tick $last"
    }
    if ($step.Name -eq "coop") {
        $extra += ";TestDocumentsFolder=$fakeDocs"
    }
    Say "== $($step.Name): $($step.What)"
    # Canary folders' contents before the step (deletions are a FAIL).
    $folderBefore = @{}
    foreach ($f in $canaryFolders + @((Join-Path $fakeDocs "Saves.i2"))) { $folderBefore[$f] = Get-Listing $f }
    $err = Invoke-RunTests $step $stepDir $extra $step.Actions $step.Save $step.Parallel $step.Timeout
    if ($err) { Need $ctx $false "run-tests failed: $err" }
    $ctx.Out = @(Get-Content (Join-Path $stepDir "run-tests.txt"))
    $ctx.Logs = Get-StepLogs $t0 $stepDir
    try { & $checks[$step.Name] $ctx } catch { Need $ctx $false "check script failed: $($_.Exception.Message)" }
    Check-CanaryLog $ctx $(if ($step.Parallel -eq 1) { @(1) } else { @(1, 2) })
    Check-Files $ctx $folderBefore
    $failed = @($ctx.Checks | Where-Object { $_.Ok -eq $false })
    $ctx.Checks | ForEach-Object { "{0}  {1}" -f $(if ($_.Ok -eq $true) { "PASS" } elseif ($_.Ok -eq $false) { "FAIL" } else { "info" }), $_.Text } | Set-Content (Join-Path $stepDir "checks.txt") -Encoding UTF8
    $result = if ($failed.Count -eq 0) { "PASS" } else { "FAIL" }
    $detail = if ($failed.Count -eq 0) { "$(@($ctx.Checks | Where-Object { $_.Ok }).Count) checks" } else { "$($failed.Count) failed: " + (Short (($failed | Select-Object -First 2 | ForEach-Object Text) -join " | ")) }
    $script:results.Add([pscustomobject]@{ Step = $step.Name; Result = $result; Minutes = ((Get-Date) - $t0).TotalMinutes; Detail = $detail })
    Say "$($step.Name): $result ($detail)"
}

# ---------------------------------------------------------------- the end: full hashes ----------------------------------
$t0 = Get-Date
$ctx = New-Ctx "final" $outDir
foreach ($f in $realFolders) {
    $diff = @(Compare-Listing $realBeforeHash[$f] (Get-Listing $f -Hash) "REAL")
    Need $ctx ($diff.Count -eq 0) "real folder byte-identical (SHA256): $f$(if ($diff.Count) { ' -- ' + (($diff | Select-Object -First 5) -join '; ') })"
}
Check-Files $ctx @{}
$failed = @($ctx.Checks | Where-Object { $_.Ok -eq $false })
$ctx.Checks | ForEach-Object { "{0}  {1}" -f $(if ($_.Ok) { "PASS" } else { "FAIL" }), $_.Text } | Set-Content (Join-Path $outDir "final-checks.txt") -Encoding UTF8
$script:results.Add([pscustomobject]@{ Step = "final-saves"; Result = $(if ($failed.Count) { "FAIL" } else { "PASS" }); Minutes = ((Get-Date) - $t0).TotalMinutes
    Detail = $(if ($failed.Count) { Short (($failed | Select-Object -First 2 | ForEach-Object Text) -join " | ") } else { "real Saves and Saved Games byte-identical, canary unchanged" }) })
$script:aborted = $false
}
finally {
    # Whatever happened (also Ctrl+C): the player's ini and options back, no test state left behind.
    $leftover = @(Get-Process TheyAreBillions -ErrorAction SilentlyContinue)
    if ($script:aborted -and $leftover.Count -gt 0) {
        Write-Host "aborted: closing $($leftover.Count) test window(s)"
        . (Join-Path $PSScriptRoot "dialog-guard.ps1")
        Stop-TestGames $GameDir # quit trigger (a normal exit), killed only when stuck
    }
    if (Test-Path "$iniPath.before-run-tests") { Copy-Item "$iniPath.before-run-tests" $iniPath -Force; Remove-Item "$iniPath.before-run-tests" -Force; Write-Host "ini restored from the run-tests backup" }
    $gameConfig = Join-Path $docs "Configuration.txt"
    if (Test-Path "$gameConfig.before-run-tests") { Copy-Item "$gameConfig.before-run-tests" $gameConfig -Force; Remove-Item "$gameConfig.before-run-tests" -Force }
    Get-ChildItem $mod -Filter "ModeSequence*.state" -ErrorAction SilentlyContinue | Remove-Item -Force
    Get-ChildItem $mod -Filter "*.trigger" -ErrorAction SilentlyContinue | Remove-Item -Force
    Remove-Item $canaryNamesFile -Force -ErrorAction SilentlyContinue
    Remove-Item $lock -Force -ErrorAction SilentlyContinue
    # The normal play ini (CLAUDE.md): AutoRun empty, NetMode=off (or absent: off is the default), RecordTicks=0.
    $ini = @{}
    foreach ($l in Get-Content $iniPath -ErrorAction SilentlyContinue) { if ($l -match '^\s*(\w+)\s*=\s*(.*)$') { $ini[$Matches[1]] = $Matches[2].Trim() } }
    $iniSame = (Get-FileHash $iniPath -Algorithm SHA256).Hash -eq $iniHashBefore
    $iniNormal = (-not $ini["AutoRun"]) -and (-not $ini["NetMode"] -or $ini["NetMode"] -eq "off") -and ($ini["RecordTicks"] -eq "0" -or -not $ini["RecordTicks"])
    $script:results.Add([pscustomobject]@{ Step = "ini-restored"; Result = $(if ($iniSame) { "PASS" } else { "FAIL" }); Minutes = 0
        Detail = "$(if ($iniSame) { 'byte-identical to before' } else { 'DIFFERS from before' }); AutoRun='$($ini['AutoRun'])' NetMode='$($ini['NetMode'])' RecordTicks='$($ini['RecordTicks'])'$(if (-not $iniNormal) { ' (not the normal play ini)' })" })
    Write-Summary
}
