# Follows run-tests.progress.log (shared read, no lock) and prints the lines that matter, for a monitor.
param(
    [string]$Path = "F:\SteamLibrary\steamapps\common\They Are Billions\Mods\TheyHunger\run-tests.progress.log",
    [string]$Pattern = "STALL|RECOVERED|TIMEOUT|ERROR|DESYNC|DIALOG|took|== Batch|=== run-tests|finished runs"
)
$pos = if (Test-Path $Path) { (Get-Item $Path).Length } else { 0 }
while ($true) {
    Start-Sleep -Milliseconds 500
    if (-not (Test-Path $Path)) { continue }
    try {
        $fs = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        if ($fs.Length -lt $pos) { $pos = 0 }
        $fs.Seek($pos, [IO.SeekOrigin]::Begin) | Out-Null
        $reader = New-Object IO.StreamReader($fs)
        $text = $reader.ReadToEnd()
        $pos = $fs.Position
        $reader.Close()
        foreach ($line in ($text -split "`r?`n")) {
            if ($line -match $Pattern) { [Console]::Out.WriteLine($line); [Console]::Out.Flush() }
        }
    } catch { }
}
