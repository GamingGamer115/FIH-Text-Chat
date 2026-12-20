# EDIT THIS: path to your fresh build output (your TextChat project's bin\Release\net6.0\TextChat.dll)
$src = "C:\Path\To\your-build\bin\Release\net6.0\TextChat.dll"
$dst = "C:\Program Files (x86)\Steam\steamapps\common\Flipping is Hard\BepInEx\plugins\TextChat\TextChat.dll"
$si = Get-Item $src
$di = Get-Item $dst
"src: {0}  {1} bytes  {2}" -f $si.LastWriteTime, $si.Length, $si.FullName
"dst: {0}  {1} bytes  {2}" -f $di.LastWriteTime, $di.Length, $di.FullName
$h1 = (Get-FileHash $src -Algorithm SHA256).Hash
$h2 = (Get-FileHash $dst -Algorithm SHA256).Hash
"src hash: {0}" -f $h1
"dst hash: {0}" -f $h2
if ($h1 -eq $h2) { "MATCH: deployed copy is identical to fresh build" }
else { "MISMATCH: deployed copy differs from fresh build" }
