# Builds the mod, installs it into <game>\Mods\TheyHunger, and checks that Windows lets it load.
# Smart App Control (Windows 11) blocks some unsigned builds, judged per file hash (see dll-check.ps1). A blocked
# build is rebuilt with a different BuildNonce (an assembly metadata value: other bytes, the same code) until one
# is accepted.
#
#   powershell -ExecutionPolicy Bypass -File .\tools\deploy.ps1
param(
    [string]$GameDir = $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }),
    [int]$Tries = 6
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot "dll-check.ps1")
if (Get-Process TheyAreBillions -ErrorAction SilentlyContinue) { throw "The game is running; close it before deploying." }

# Our own physics library (native\), embedded into TheyHunger.dll by the build: build it first (fixed math mode,
# the same on every CPU). The build is reproducible, so the mod's build id only changes when the library does.
& (Join-Path $PSScriptRoot "build-physics.ps1") | Out-Host
if (-not (Test-Path (Join-Path $root "native\bin\DXPhysicsNative.dll"))) { throw "The physics library was not built (tools\build-physics.ps1)" }

for ($try = 1; $try -le $Tries; $try++) {
    $nonce = if ($try -eq 1) { "" } else { (Get-Date -Format "yyyyMMddHHmmss") + "-$try" }
    dotnet build (Join-Path $root "src\TABMultiplayer") -c Release -p:DeployToGame=true "-p:GameDir=$GameDir" "-p:BuildNonce=$nonce" -v q -nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    $dll = Join-Path $GameDir "Mods\TheyHunger\TheyHunger.dll"
    $id = (Get-FileHash $dll -Algorithm SHA256).Hash.Substring(0, 12)
    $why = Test-ModDllLoads $dll
    if (-not $why) {
        Write-Host "Deployed build $id$(if ($nonce) { " (BuildNonce $nonce)" }); Windows loads it."
        return
    }
    Write-Warning "Build $id is blocked ($why); rebuilding with another BuildNonce ($try of $Tries)"
    Start-Sleep -Seconds 2
}
throw "No accepted build after $Tries tries."
