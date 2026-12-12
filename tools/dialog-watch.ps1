# The watcher half of dialog-guard.ps1: answers the game's dialogs every 0.7 s until the process -ParentPid ends.
# Started by Start-DialogGuard.
param([int]$ParentPid, [string]$LogFile = "")
. (Join-Path $PSScriptRoot "dialog-guard.ps1")
while (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) {
    foreach ($d in Invoke-DialogGuard) {
        $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $d
        if ($LogFile) { Add-Content -Path $LogFile -Value $line -Encoding UTF8 } else { Write-Host $line }
    }
    Start-Sleep -Milliseconds 700
}