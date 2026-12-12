# They Hunger installer: installs TABModLoader 1.1.9 and the latest They Hunger mod into They Are Billions.
#
# One line in PowerShell (no admin needed in most cases):
#   irm https://raw.githubusercontent.com/podbvz11-ui/They-Hunger/main/install.ps1 | iex
#
# Or with options, after downloading this file:
#   powershell -ExecutionPolicy Bypass -File install.ps1 [-GameDir "D:\Games\They Are Billions"] [-Uninstall] [-Force]
#
# What it does:
#   1. finds the game through Steam (all Steam library folders), or uses -GameDir;
#   2. installs the mod loader: downloads TABModLoader 1.1.9 from Codeberg, checks its SHA256, keeps the original game
#      program as TheyAreBillions.original.exe and puts the loader in its place (skipped when already installed);
#   3. installs the mod: the latest TheyHunger.zip from GitHub into Mods\TheyHunger (your settings, logs and
#      recordings stay). After that the mod updates itself at every game start.
# -Uninstall puts the original game program back and removes Mods\TheyHunger.
param(
    [string]$GameDir = "",
    [switch]$Uninstall,
    [switch]$Force,
    [switch]$FindOnly
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue" # much faster downloads in Windows PowerShell
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$LoaderUrl = "https://codeberg.org/JKstring/TABModLoader/releases/download/v1.1.9/ModLoaderUpdate.zip"
$LoaderZipSha256 = "3B4A08605163AE4E5FEBB4726F98761A09CD05EB3148CF5ABFD56F7F2405C12B"
$GameVersion = "1.0.14.29"
$ReleaseApi = "https://api.github.com/repos/podbvz11-ui/They-Hunger/releases/latest"

function Say([string]$text, [string]$color = "Gray") { Write-Host $text -ForegroundColor $color }
function Fail([string]$text) { Say ""; Say "STOPPED: $text" "Red"; Say ""; throw "They Hunger installer: $text" }

function Find-GameDir {
    $roots = @()
    foreach ($key in "HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam") {
        $p = Get-ItemProperty $key -ErrorAction SilentlyContinue
        foreach ($v in $p.SteamPath, $p.InstallPath) { if ($v) { $roots += ($v -replace "/", "\") } }
    }
    $libraries = @()
    foreach ($root in ($roots | Select-Object -Unique)) {
        $libraries += $root
        $vdf = Join-Path $root "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += ($m.Groups[1].Value -replace "\\\\", "\") }
        }
    }
    foreach ($lib in ($libraries | Select-Object -Unique)) {
        $dir = Join-Path $lib "steamapps\common\They Are Billions"
        if (Test-Path (Join-Path $dir "TheyAreBillions.exe")) { return $dir }
    }
    return $null
}

function Get-Sha256([string]$path) { (Get-FileHash $path -Algorithm SHA256).Hash }

function Download([string]$url, [string]$to) {
    try { Invoke-WebRequest -Uri $url -OutFile $to -UseBasicParsing -UserAgent "TheyHunger-installer" }
    catch { Fail "Could not download $url ($($_.Exception.Message)). Check your internet connection and try again." }
}

# The original TAB Multiplayer (patatties), which They Hunger is a fork of: both patch the same game code, so only one
# may be on. Switched in the mod loader's own settings (the same list as its MODS menu), the files stay.
$UpstreamId = "nl.tabmultiplayer"

function Find-Upstream([string]$modsDir) {
    if (-not (Test-Path $modsDir)) { return $null }
    foreach ($info in Get-ChildItem $modsDir -Directory | ForEach-Object { Join-Path $_.FullName "ModInfos.json" } | Where-Object { Test-Path $_ }) {
        if ((Get-Content $info -Raw) -match ('"Id"\s*:\s*"' + [regex]::Escape($UpstreamId) + '"')) { return (Split-Path $info -Parent) }
    }
    return $null
}

# Adds (or with -Enable removes) the original in Mods\ModLoaderConfig.json's GloballyDisabledMods. Returns $true when changed.
function Set-UpstreamOff([string]$modsDir, [switch]$Enable) {
    $file = Join-Path $modsDir "ModLoaderConfig.json"
    if (Test-Path $file) { $cfg = Get-Content $file -Raw | ConvertFrom-Json }
    elseif ($Enable) { return $false }
    else { $cfg = New-Object PSObject }
    $list = @()
    if ($cfg.PSObject.Properties["GloballyDisabledMods"]) { $list = @($cfg.GloballyDisabledMods | Where-Object { $_ }) }
    $has = $list -contains $UpstreamId
    if ($Enable.IsPresent -eq $has) {
        # A one-item or empty list must stay a JSON array (Windows PowerShell writes a lone string or null otherwise).
        $new = New-Object 'System.Collections.Generic.List[string]'
        foreach ($id in $list) { if ($id -ne $UpstreamId) { $new.Add($id) } }
        if (-not $Enable) { $new.Add($UpstreamId) }
        $array = $new.ToArray()
        if ($cfg.PSObject.Properties["GloballyDisabledMods"]) { $cfg.GloballyDisabledMods = $array }
        else { $cfg | Add-Member -NotePropertyName GloballyDisabledMods -NotePropertyValue $array }
        [IO.File]::WriteAllText($file, ($cfg | ConvertTo-Json -Depth 5))
        return $true
    }
    return $false
}

Say ""
Say "=== They Hunger installer ===" "Cyan"

# ---- 1. the game ----
if (-not $GameDir) { $GameDir = Find-GameDir }
if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir "TheyAreBillions.exe"))) {
    Fail "They Are Billions was not found in your Steam libraries. Install it with Steam first, or run the script with -GameDir `"<folder that contains TheyAreBillions.exe>`"."
}
Say "Game folder: $GameDir"
if ($FindOnly) { return }
if (Get-Process TheyAreBillions -ErrorAction SilentlyContinue) { Fail "They Are Billions is running. Close the game and run the installer again." }

$exe = Join-Path $GameDir "TheyAreBillions.exe"
$original = Join-Path $GameDir "TheyAreBillions.original.exe"
$mods = Join-Path $GameDir "Mods"
$modDir = Join-Path $mods "TheyHunger"

try {
    # ---- uninstall ----
    if ($Uninstall) {
        if (Test-Path $original) {
            Copy-Item $original $exe -Force
            Remove-Item $original
            Say "The original game program is back." "Green"
        }
        else {
            Say "No TheyAreBillions.original.exe found. To restore the game: Steam > right-click They Are Billions > Properties > Installed Files > Verify integrity of game files." "Yellow"
        }
        if (Test-Path $modDir) { Remove-Item $modDir -Recurse -Force; Say "Removed Mods\TheyHunger." "Green" }
        if ((Find-Upstream $mods) -and (Set-UpstreamOff $mods -Enable)) { Say "The original TAB Multiplayer mod is switched on again." "Green" }
        Say "Done. They Are Billions starts normally again." "Green"
        return
    }

    $temp = Join-Path ([IO.Path]::GetTempPath()) ("TheyHunger-install-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force $temp | Out-Null
    try {
        # ---- 2. the mod loader ----
        Say ""
        Say "Step 1/2: mod loader (TABModLoader 1.1.9)" "Cyan"
        $loaderZip = Join-Path $temp "ModLoaderUpdate.zip"
        Download $LoaderUrl $loaderZip
        if ((Get-Sha256 $loaderZip) -ne $LoaderZipSha256) { Fail "The downloaded mod loader is not the expected file (checksum differs). Nothing was changed." }
        Expand-Archive $loaderZip -DestinationPath (Join-Path $temp "loader") -Force
        $loaderExe = Get-ChildItem (Join-Path $temp "loader") -Recurse -Filter "TheyAreBillions_ModLoaderUpdate.exe" | Select-Object -First 1
        if (-not $loaderExe) { Fail "The mod loader download does not contain TheyAreBillions_ModLoaderUpdate.exe." }

        if ((Get-Sha256 $exe) -eq (Get-Sha256 $loaderExe.FullName)) {
            Say "The mod loader is already installed." "Green"
        }
        else {
            $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion
            if ($version -ne $GameVersion -and -not $Force) {
                Say "Your game is version $version; the mod loader is made for $GameVersion." "Yellow"
                $answer = Read-Host "Install anyway? (y/n)"
                if ($answer -notmatch "^[yYjJ]") { Fail "Cancelled. Nothing was changed." }
            }
            if (-not (Test-Path $original)) {
                Copy-Item $exe $original
                Say "Kept the original game program as TheyAreBillions.original.exe."
            }
            Copy-Item $loaderExe.FullName $exe -Force
            Say "Mod loader installed." "Green"
        }
        New-Item -ItemType Directory -Force $mods | Out-Null

        # ---- 3. the mod ----
        Say ""
        Say "Step 2/2: They Hunger (latest release)" "Cyan"
        try { $release = Invoke-RestMethod -Uri $ReleaseApi -UseBasicParsing -Headers @{ "User-Agent" = "TheyHunger-installer" } }
        catch { Fail "Could not read the latest release from GitHub ($($_.Exception.Message))." }
        $asset = $release.assets | Where-Object { $_.name -eq "TheyHunger.zip" } | Select-Object -First 1
        if (-not $asset) { Fail "The latest release has no TheyHunger.zip." }
        $build = if ($release.body -match "build ([0-9A-F]{12})") { $Matches[1] } else { "?" }
        $modZip = Join-Path $temp "TheyHunger.zip"
        Download $asset.browser_download_url $modZip
        Expand-Archive $modZip -DestinationPath (Join-Path $temp "mod") -Force
        $files = Get-ChildItem (Join-Path $temp "mod") -Recurse -File | Where-Object { $_.Name -in "TheyHunger.dll", "ModInfos.json" }
        if (-not ($files | Where-Object Name -eq "TheyHunger.dll")) { Fail "TheyHunger.zip does not contain TheyHunger.dll." }
        New-Item -ItemType Directory -Force $modDir | Out-Null
        foreach ($f in $files) { Copy-Item $f.FullName (Join-Path $modDir $f.Name) -Force }
        Say "They Hunger installed (build $build, $($release.tag_name))." "Green"

        # ---- 4. the original TAB Multiplayer: off while They Hunger is installed ----
        $upstream = Find-Upstream $mods
        if ($upstream) {
            Say ""
            if (Set-UpstreamOff $mods) { Say "The original TAB Multiplayer mod ($upstream) is switched off: it cannot run together with They Hunger." "Yellow" }
            else { Say "The original TAB Multiplayer mod ($upstream) is already switched off." }
            Say "  To play it again: MODS in the main menu, switch They Hunger off and TAB Multiplayer on, restart the game."
        }
    }
    finally {
        Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}
catch [UnauthorizedAccessException] {
    Fail "Windows does not allow changes in $GameDir. Open PowerShell as administrator (right-click > Run as administrator) and run the installer again."
}

Say ""
Say "All done!" "Green"
Say "  1. Start They Are Billions from Steam as usual."
Say "  2. In the main menu choose THEY HUNGER: play alone, host a game, or find one (LAN, Steam friends, or an IP address)."
Say "  3. If Windows asks whether to allow the game through the firewall, allow it (needed for LAN/IP games)."
Say "The mod keeps itself up to date at every game start. To remove everything:"
Say "  & ([scriptblock]::Create((irm https://raw.githubusercontent.com/podbvz11-ui/They-Hunger/main/install.ps1))) -Uninstall"
Say ""
