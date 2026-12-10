# Compares two determinism-test runs (folders under <game>\Mods\TheyHunger\runs).
# Reports the first tick where the state checksum differs and, from the first per-entity
# dump that differs, which entities diverged.
#
#   .\tools\compare-runs.ps1                 # the two most recent runs
#   .\tools\compare-runs.ps1 -A <dir> -B <dir>
param(
    [string]$A,
    [string]$B,
    [string]$RunsDir = "F:\SteamLibrary\steamapps\common\They Are Billions\Mods\TheyHunger\runs",
    [int]$MaxRows = 20
)
$ErrorActionPreference = "Stop"

if (-not $A -or -not $B) {
    $latest = Get-ChildItem $RunsDir -Directory | Where-Object { Test-Path (Join-Path $_.FullName "ticks.csv") } |
        Sort-Object Name | Select-Object -Last 2
    if ($latest.Count -lt 2) { throw "Need two finished runs in $RunsDir" }
    $A = $latest[0].FullName; $B = $latest[1].FullName
}
Write-Host "A: $A"
Write-Host "B: $B"

$ta = Import-Csv (Join-Path $A "ticks.csv")
$tb = Import-Csv (Join-Path $B "ticks.csv")
$n = [Math]::Min($ta.Count, $tb.Count)
Write-Host "Ticks recorded: A=$($ta.Count) B=$($tb.Count), comparing $n"

$firstState = $null; $firstOrdered = $null; $firstCount = $null; $stateDiffs = 0
for ($i = 0; $i -lt $n; $i++) {
    if ($ta[$i].stateHash -ne $tb[$i].stateHash) { $stateDiffs++; if ($null -eq $firstState) { $firstState = $i } }
    if ($null -eq $firstOrdered -and $ta[$i].orderedHash -ne $tb[$i].orderedHash) { $firstOrdered = $i }
    if ($null -eq $firstCount -and $ta[$i].entities -ne $tb[$i].entities) { $firstCount = $i }
}

function Show-Tick($label, $i) {
    if ($null -eq $i) { Write-Host ("{0,-28} identical for all {1} ticks" -f $label, $n) -ForegroundColor Green; return }
    $x = $ta[$i]; $y = $tb[$i]
    Write-Host ("{0,-28} first differs at tick {1} (gameTime A={2:N0} ms, B={3:N0} ms; entities A={4} B={5})" -f `
        $label, $x.tick, [double]$x.gameTime, [double]$y.gameTime, $x.entities, $y.entities) -ForegroundColor Yellow
}
Show-Tick "State checksum:" $firstState
Show-Tick "Ordered hash (order + IDs):" $firstOrdered
Show-Tick "Entity count:" $firstCount
if ($ta[0].PSObject.Properties["ids"] -and $tb[0].PSObject.Properties["ids"]) {
    $firstIds = $null
    for ($i = 0; $i -lt $n; $i++) { if ($ta[$i].ids -ne $tb[$i].ids -or $ta[$i].random -ne $tb[$i].random -or $ta[$i].behaviourRandom -ne $tb[$i].behaviourRandom) { $firstIds = $i; break } }
    Show-Tick "Seeded draws (ids/random):" $firstIds
}
if ($null -ne $firstState) { Write-Host "Ticks with a different state checksum: $stateDiffs of $n" }

$gt = for ($i = 0; $i -lt $n; $i++) { if ($ta[$i].gameTime -ne $tb[$i].gameTime) { $i; break } }
if ($null -ne $gt) { Write-Host "Note: gameTime per tick already differs at tick $($ta[$gt].tick) (tick alignment issue, not necessarily a desync)" -ForegroundColor DarkYellow }

if ($null -eq $firstState) { return }

# First dump tick with differences: compare entity rows without the ID column.
$da = Import-Csv (Join-Path $A "dumps.csv") | Group-Object tick -AsHashTable -AsString
$db = Import-Csv (Join-Path $B "dumps.csv") | Group-Object tick -AsHashTable -AsString
$dumpTicks = $da.Keys | Where-Object { $db.ContainsKey($_) } | ForEach-Object { [int]$_ } | Sort-Object
foreach ($t in $dumpTicks) {
    $ra = $da["$t"] | ForEach-Object { "$($_.template),$($_.x),$($_.y),$($_.angle),$($_.life)" }
    $rb = $db["$t"] | ForEach-Object { "$($_.template),$($_.x),$($_.y),$($_.angle),$($_.life)" }
    $diff = Compare-Object $ra $rb
    if ($diff) {
        Write-Host ""
        Write-Host "First dump with differences: tick $t ($(@($diff).Count) differing rows; <= only in A, => only in B)" -ForegroundColor Yellow
        Write-Host "template,x,y,angle,life"
        $diff | Select-Object -First $MaxRows | ForEach-Object { "{0} {1}" -f $_.SideIndicator, $_.InputObject }
        Write-Host ""
        Write-Host "Differing rows per template:"
        $diff | ForEach-Object { ($_.InputObject -split ',')[0] } | Group-Object | Sort-Object Count -Descending |
            Select-Object -First 15 Count, Name | Format-Table -AutoSize | Out-String | Write-Host
        break
    }
}
