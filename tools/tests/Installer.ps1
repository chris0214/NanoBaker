#requires -Version 7
param([Parameter(Mandatory)][string]$Setup, [string]$Previous)
$ErrorActionPreference = 'Stop'
$project = [IO.Directory]::CreateDirectory("$PSScriptRoot/../../temp/install-$([guid]::NewGuid().ToString('N'))").FullName
foreach ($dir in 'Packages','ProjectSettings','Assets','Temp') {
    [void][IO.Directory]::CreateDirectory("$project/$dir")
}
'{"dependencies":{}}' | Set-Content "$project/Packages/manifest.json"
'm_EditorVersion: 2022.3.22f1' | Set-Content "$project/ProjectSettings/ProjectVersion.txt"
$root = "$project/Packages/io.github.z3y.glim"
$sentinel = "$project/Assets/keep.txt"
'preserve' | Set-Content $sentinel
function Invoke-Installer([string]$File, [string]$Operation, [int]$Expected = 0) {
    $file = (Resolve-Path -LiteralPath $file).Path
    if ((Get-FileHash -LiteralPath $file).Hash -ne (Get-Content -LiteralPath "$file.sha256").Split(' ')[0]) { throw 'Hash mismatch' }
    $p = Start-Process -FilePath $file -WindowStyle Hidden -ArgumentList @($Operation,('"'+$project+'"')) -Wait -PassThru
    if ($p.ExitCode -ne $Expected) { throw "$Operation exited with $($p.ExitCode)" }
}
if (!$Previous) { $Previous = $Setup }
Invoke-Installer $Previous install
$old = (Get-Content "$root/package.json" -Raw | ConvertFrom-Json).version
'previous' | Set-Content "$root/old.txt"
$lock = [IO.FileStream]::new("$project/Temp/UnityLockfile",'CreateNew','Write','None',16,[IO.FileOptions]::DeleteOnClose)
try { Invoke-Installer $Setup install 1 } finally { $lock.Dispose() }
if (!(Test-Path "$root/old.txt")) { throw 'Locked project was modified' }
Invoke-Installer $Setup install
$new = (Get-Content "$root/package.json" -Raw | ConvertFrom-Json).version
foreach ($name in 'old.txt','Editor/DLSS~','Editor/GlimRR.dll','Editor/GlimScreenOIDN.dll') {
    if (Test-Path -LiteralPath "$root/$name") { throw "Unexpected $name after replacement" }
}
Invoke-Installer $Setup restore
if ((Get-Content "$root/old.txt") -ne 'previous' -or (Get-Content "$root/package.json" -Raw | ConvertFrom-Json).version -ne $old) { throw 'Restore failed' }
Invoke-Installer $Setup uninstall
Invoke-Installer $Setup uninstall
if ((Test-Path -LiteralPath $root) -or (Get-Content $sentinel) -ne 'preserve') { throw 'Uninstall failed' }
"PASS $old -> $new, lock, upgrade, restore, uninstall twice, user asset preserved"
