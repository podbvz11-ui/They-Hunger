<#
  Starts the level editor (TheyAreBillions.exe -editor) with the They Hunger editor tools, optionally running
  editor commands (see src/TheyHunger.EditorTools/Commands.cs), and waits for them.
  SteamAppId/SteamGameId in the environment make the game run in place instead of restarting through Steam,
  so Steam does not ask to confirm the -editor argument.

  .\tools\run-editor.ps1 -Commands "layout TheyHunger layout-ref.png","open TheyHunger","tab 1","wait 8000","shot th_map.png","exit"
#>
param(
    [string[]]$Commands = @(),
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "E:\Steam\steamapps\common\They Are Billions" }),
    [int]$TimeoutSec = 300
)
$ErrorActionPreference = "Stop"
$exe = Join-Path $GameDir "TheyAreBillions.exe"
$mod = Join-Path $GameDir "Mods\TheyHungerEditor"
$log = Join-Path $mod "TheyHungerEditor.log"
if (-not (Test-Path $mod)) { throw "Editor tools not deployed: dotnet build src/TheyHunger.EditorTools -c Release -p:DeployToGame=true" }

. (Join-Path $PSScriptRoot "dialog-guard.ps1")
Stop-TestGames $GameDir # a window still open from before: a normal exit, killed only when stuck
if ($Commands.Count -gt 0) { $Commands -join "`n" | Set-Content -Encoding ascii (Join-Path $mod "editor-commands.txt") }
if (Test-Path $log) { Remove-Item $log }

$env:SteamAppId = "644930"; $env:SteamGameId = "644930"
$p = Start-Process -FilePath $exe -ArgumentList "-editor" -WorkingDirectory $GameDir -PassThru
Write-Host "Editor started (pid $($p.Id))."
if ($Commands.Count -eq 0) { return }
# Unattended: dialogs of the game window (the mod loader's questions, error boxes) are answered and logged.
$dialogLog = Join-Path $mod "dialogs.log"
if (Test-Path $dialogLog) { Remove-Item $dialogLog }
Start-DialogGuard $dialogLog | Out-Null

$deadline = (Get-Date).AddSeconds($TimeoutSec)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 3
    if ((Test-Path $log) -and (Select-String -Path $log -Pattern "Commands done|Exit\.|No editor" -Quiet)) { break }
    if ($p.HasExited -and -not (Get-Process TheyAreBillions -ErrorAction SilentlyContinue)) { break }
}
if (Test-Path $log) { Get-Content $log } else { Write-Warning "No log written." }
if (Test-Path $dialogLog) { Write-Host "dialogs:"; Get-Content $dialogLog | ForEach-Object { Write-Host "  $_" } }
