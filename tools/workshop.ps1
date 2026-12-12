# Uploads the latest GitHub release of the mod to the Steam Workshop (They Are Billions, app 644930).
#
#   .\tools\release.ps1 -Notes "..."        # first: the GitHub release (stages build\release\TheyHunger)
#   .\tools\workshop.ps1                    # then: the same build to the Workshop
#   .\tools\workshop.ps1 -Visibility public # only when the user says so
#
# TABModLoader installs a subscribed item from the ModPackage.zip in it into Mods\<item id> and reinstalls it only when
# ModInfos.json's Version is higher, so every upload stamps Version 1.<yyyyMMdd>.<HHmm>. The mod then keeps its data in
# Documents\My Games\They Are Billions\TABMultiplayer (the loader wipes the folder on updates) and skips its GitHub
# updater (ModEntry.IsWorkshopCopy).
#
# Uploads through the running Steam client (tools\WorkshopUpload), so no password is asked; the account must own the
# game. The item id is kept in tools\workshop-item.txt; without it a new item is created (private). Visibility is only
# changed when -Visibility is given.
param(
    [string]$ChangeNote = "",
    [ValidateSet("", "private", "friends", "public")][string]$Visibility = "",
    [string]$Repo = "podbvz11-ui/They-Hunger",
    [switch]$DryRun  # build the package in build\workshop, upload nothing
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    $stage = Join-Path $root "build\release\TheyHunger"
    $dll = Join-Path $stage "TheyHunger.dll"
    if (-not (Test-Path $dll)) { throw "No staged release in $stage. Run tools\release.ps1 first." }

    # Only a build that is also the latest GitHub release goes to the Workshop (released builds are tested builds).
    $id = (Get-FileHash $dll -Algorithm SHA256).Hash.Substring(0, 12)
    $latest = gh release view --repo $Repo --json tagName,body | ConvertFrom-Json
    if ($latest.body -notmatch "build $id") { throw "The staged DLL ($id) is not the latest GitHub release ($($latest.tagName)). Run tools\release.ps1 first." }
    if (-not $ChangeNote) { $ChangeNote = "$($latest.tagName) (build $id)" }
    # Builds before 2026-12-04 keep their data in the mod folder (wiped by every Workshop update) and run the GitHub updater.
    $text = [Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($dll))
    if (-not $text.Contains("Steam Workshop copy")) { throw "Build $id predates Workshop support (ModEntry.IsWorkshopCopy). Release a newer build first." }

    # Package: ModPackage.zip with the release files at its root, ModInfos.json with a rising Version.
    $work = Join-Path $root "build\workshop"
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    $pkg = Join-Path $work "package"; $content = Join-Path $work "content"
    New-Item -ItemType Directory -Force $pkg, $content | Out-Null
    Copy-Item (Join-Path $stage "*") $pkg
    $version = "1." + (Get-Date).ToString("yyyyMMdd") + "." + [int](Get-Date).ToString("HHmm")
    $infoPath = Join-Path $pkg "ModInfos.json"
    $info = Get-Content $infoPath -Raw
    $info = [regex]::Replace($info, '"Version"\s*:\s*"[^"]*"', '"Version": "' + $version + '"')
    [IO.File]::WriteAllText($infoPath, $info, (New-Object Text.UTF8Encoding $false))
    Compress-Archive -Path (Join-Path $pkg "*") -DestinationPath (Join-Path $content "ModPackage.zip")
    Write-Host "Package: version $version, build $id, $((Get-Item (Join-Path $content 'ModPackage.zip')).Length) bytes"
    if ($DryRun) { Write-Host "Dry run: nothing uploaded ($content)"; return }

    # Uploader: built once; needs the game's steam_api64.dll and CSteamworks.dll next to it.
    $tool = Join-Path $root "tools\WorkshopUpload\bin\Release\net472"
    $exe = Join-Path $tool "WorkshopUpload.exe"
    if (-not (Test-Path $exe)) { dotnet build (Join-Path $root "tools\WorkshopUpload") -c Release | Out-Host; if ($LASTEXITCODE) { throw "Building WorkshopUpload failed" } }
    $gameDir = if ($env:TAB_GAMEDIR) { $env:TAB_GAMEDIR } else { throw "Set TAB_GAMEDIR to the game folder." }
    foreach ($dll in "steam_api64.dll", "CSteamworks.dll") { Copy-Item (Join-Path $gameDir $dll) $tool -Force } # Steamworks.NET 10 calls CSteamworks

    $itemFile = Join-Path $root "tools\workshop-item.txt"
    $item = if (Test-Path $itemFile) { (Get-Content $itemFile -Raw).Trim() } else { "" }
    $upArgs = @("--content", $content, "--changenote", $ChangeNote,
              "--title", "TAB Multiplayer: co-op and versus for 2-4 players",
              "--description-file", (Join-Path $root "docs\workshop\description.txt"))
    $preview = Join-Path $root "docs\workshop\preview.jpg"
    if (Test-Path $preview) { $upArgs += @("--preview", $preview) }
    if ($item) { $upArgs += @("--item", $item) }
    if ($Visibility) { $upArgs += @("--visibility", $Visibility) }
    elseif (-not $item) { $upArgs += @("--visibility", "private") } # a new item starts hidden

    # Steam writes notes ("breakpad minidump") to stderr: with "Stop" PowerShell 5.1 would abort on them mid-upload.
    $ErrorActionPreference = "Continue"
    $out = & $exe @upArgs 2>&1 | ForEach-Object { "$_" } | ForEach-Object { Write-Host $_; $_ }
    $code = $LASTEXITCODE
    $ErrorActionPreference = "Stop"
    # Save a new item's id first, even if a later step failed, so a retry updates it instead of creating another.
    $created = $out | Select-String '^ITEM (\d+)' | Select-Object -First 1
    if ($created) {
        Set-Content $itemFile $created.Matches[0].Groups[1].Value -Encoding ascii
        Write-Host "New Workshop item; its id is in tools\workshop-item.txt (commit it)."
    }
    if ($code) { throw "WorkshopUpload failed (exit $code)" }
}
finally { Pop-Location }
