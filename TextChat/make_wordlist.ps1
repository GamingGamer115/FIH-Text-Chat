# Downloads dwyl english-words words_alpha.txt and filters to a-z only, length 2-20.
$ErrorActionPreference = "Stop"
$src = "$env:TEMP\words_alpha.txt"
$destDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest = Join-Path $destDir "Resources\wordlist.txt"

if (-not (Test-Path $src)) {
  Write-Host "Downloading words_alpha.txt ..."
  Invoke-WebRequest -Uri "https://raw.githubusercontent.com/dwyl/english-words/master/words_alpha.txt" -OutFile $src
}

$in = [System.IO.File]::ReadAllLines($src)
$out = New-Object System.Collections.Generic.List[string]
$re = [regex]'^[a-z]{2,20}$'
foreach ($w in $in) {
  if ($w -and $re.IsMatch($w)) { $out.Add($w) }
}

# de-dupe (case-insensitive set semantics)
$seen = New-Object System.Collections.Generic.HashSet[string]
$deduped = New-Object System.Collections.Generic.List[string]
foreach ($w in $out) { if ($seen.Add($w)) { $deduped.Add($w) } }

New-Item -ItemType Directory -Force -Path $destDir\Resources | Out-Null
[System.IO.File]::WriteAllLines($dest, $deduped, [System.Text.UTF8Encoding]::new($false))
Write-Host ("source words: {0} -> kept: {1}" -f $in.Count, $deduped.Count)
Write-Host ("wrote: {0} ({1:N0} bytes)" -f $dest, (Get-Item $dest).Length)
