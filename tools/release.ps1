# Publishes a new version of the mod as a GitHub release of the public repo. Every player's game picks it up at its
# next start (Updater.cs: checks the latest release, downloads TheyHunger.zip, restarts the game).
#
#   powershell -ExecutionPolicy Bypass -File .\tools\release.ps1 -Notes "Lobby password, Steam invites"
#
# Builds (and installs into your own game too, so you run exactly the released build), packs TheyHunger.zip
# (folder TABMultiplayer with TheyHunger.dll + ModInfos.json), and creates release "build-<yyyyMMdd-HHmm>" whose
# text starts with "build <id>" (the first 12 hex digits of the DLL's SHA256, the same as BuildInfo.Id in the game).
# Refuses to run with uncommitted or unpushed changes: a release always matches a commit on GitHub.
param(
    [string]$Notes = "",
    [string]$Repo = "podbvz11-ui/They-Hunger"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    if (git status --porcelain) { throw "There are uncommitted changes. Commit (and push) first." }
    git fetch -q origin
    $branch = git rev-parse --abbrev-ref HEAD
    if ((git rev-parse HEAD) -ne (git rev-parse "origin/$branch")) { throw "HEAD is not pushed to origin/$branch. Push first." }

    # Builds, installs into your game, and rebuilds (other BuildNonce) until Smart App Control accepts the DLL: a
    # blocked DLL would not load for friends with Smart App Control on either.
    & (Join-Path $PSScriptRoot "deploy.ps1")

    $built = Join-Path $root "build\Mods\TheyHunger"
    $stage = Join-Path $root "build\release\TheyHunger"
    if (Test-Path (Split-Path $stage -Parent)) { Remove-Item (Split-Path $stage -Parent) -Recurse -Force }
    New-Item -ItemType Directory -Force $stage | Out-Null
    foreach ($f in "TheyHunger.dll", "ModInfos.json") { Copy-Item (Join-Path $built $f) $stage }
    # The DLL embeds our physics library (Chipmunk2D, musl): MIT requires their notices in every copy.
    foreach ($f in "LICENSE", "THIRD-PARTY-NOTICES.md") { Copy-Item (Join-Path $root $f) $stage }
    foreach ($f in "native\chipmunk\LICENSE.txt|LICENSE-chipmunk.txt", "native\mathf\COPYRIGHT|LICENSE-musl.txt") {
        $src, $dst = $f -split '\|'; Copy-Item (Join-Path $root $src) (Join-Path $stage $dst)
    }
    $zip = Join-Path $root "build\TheyHunger.zip"
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path $stage -DestinationPath $zip

    $id = (Get-FileHash (Join-Path $stage "TheyHunger.dll") -Algorithm SHA256).Hash.Substring(0, 12)
    $tag = "build-" + (Get-Date -Format "yyyyMMdd-HHmm")
    $commit = git rev-parse --short HEAD
    $text = "build $id`n`nCommit $commit." + $(if ($Notes) { "`n`n$Notes" } else { "" }) +
        "`n`nInstall: unzip into <game>\Mods (see docs/install.md). Installed mods update themselves at game start."
    gh release create $tag $zip --repo $Repo --target $branch --title "TAB Multiplayer build $id" --notes $text
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
    # Your own game runs this build: name the release next to it (BuildInfo.Release, shown in the multiplayer screen).
    $gameMod = Join-Path $(if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { "F:\SteamLibrary\steamapps\common\They Are Billions" }) "Mods\TheyHunger"
    if (Test-Path $gameMod) { Set-Content (Join-Path $gameMod "release.txt") "$tag $id" -Encoding ascii }
    Write-Host "Released $tag (build $id). Your own game has this build installed too."
}
finally {
    Pop-Location
}
