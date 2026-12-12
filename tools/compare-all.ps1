# Pairwise comparison of all runs in a folder: first tick where the state checksum differs.
#   .\tools\compare-all.ps1 -Dir "<game>\Mods\TheyHunger\runs\_round7"
param(
    [string]$Dir = "F:\SteamLibrary\steamapps\common\They Are Billions\Mods\TheyHunger\runs"
)
$runs = Get-ChildItem $Dir -Directory | Where-Object { $_.Name -notlike '_*' -and (Test-Path (Join-Path $_.FullName "ticks.csv")) } | Sort-Object Name
if ($runs.Count -lt 2) { Write-Host "Need at least two runs in $Dir"; return }
$ticks = @($runs | ForEach-Object { ,(Import-Csv (Join-Path $_.FullName "ticks.csv")) })
for ($i = 0; $i -lt $runs.Count; $i++) { Write-Host ("[{0}] {1} ({2} ticks)" -f ($i + 1), $runs[$i].Name, $ticks[$i].Count) }
$identical = 0; $pairs = 0
for ($i = 0; $i -lt $runs.Count; $i++) {
    for ($j = $i + 1; $j -lt $runs.Count; $j++) {
        $pairs++
        $n = [Math]::Min($ticks[$i].Count, $ticks[$j].Count)
        $first = $null
        for ($k = 0; $k -lt $n; $k++) { if ($ticks[$i][$k].stateHash -ne $ticks[$j][$k].stateHash) { $first = $k + 1; break } }
        if ($null -eq $first) { $identical++; Write-Host ("[{0}] vs [{1}]: identical for {2} ticks" -f ($i + 1), ($j + 1), $n) -ForegroundColor Green }
        else { Write-Host ("[{0}] vs [{1}]: first difference at tick {2}" -f ($i + 1), ($j + 1), $first) -ForegroundColor Yellow }
    }
}
Write-Host "$identical of $pairs pairs identical"
