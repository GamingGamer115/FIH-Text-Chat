$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dir 'Corrections.cs'
$wl  = Join-Path $dir 'Resources\wordlist.txt'

$words = @{}
foreach ($line in [System.IO.File]::ReadAllLines($wl)) {
    $w = $line.Trim().ToLowerInvariant()
    if ($w.Length -gt 0) { $words[$w] = $true }
}

$entries = @{}
$bad = @()
foreach ($m in [regex]::Matches((Get-Content $src -Raw), '"([^"]+)"\s*=\s*"([^"]+)"')) {
    $k = $m.Groups[1].Value.ToLowerInvariant()
    $v = $m.Groups[2].Value.ToLowerInvariant()
    if ($entries.ContainsKey($k)) { $bad += "DUP KEY: $k" }
    else { $entries[$k] = $v }
    if ($k -eq $v) { $bad += "NO-OP: $k -> $v" }
    if ($words.ContainsKey($k)) { $bad += "KEY IS REAL WORD: $k" }
    if (-not $words.ContainsKey($v) -and $v -notmatch "'") { $bad += "VALUE NOT IN WORDLIST: $v" }
}

Write-Host ("entries: " + $entries.Count)
if ($bad.Count -eq 0) { Write-Host 'ALL OK' }
else { $bad | ForEach-Object { Write-Host $_ } }
