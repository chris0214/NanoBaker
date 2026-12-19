param([string]$Version=(Get-Content "$PSScriptRoot/../../unity/package.json" -Raw |ConvertFrom-Json).version,
      [string]$Destination="$PSScriptRoot/../../output")
$ErrorActionPreference='Stop'
if($Version -notmatch '^\d+\.\d+\.\d+(-[.a-z0-9]+)?$'){throw 'Unexpected version'}
$zip=(Resolve-Path "$Destination/NanoBaker-$Version.zip").Path
$sha=(Get-FileHash $zip).Hash
if((Get-Content "$zip.sha256").Split(' ')[0] -ne $sha){throw 'Archive checksum mismatch'}
$exe=Join-Path $Destination "NanoBaker-Setup-$Version.exe"
if(Test-Path $exe){throw 'Already built'}
$tmp=[IO.Directory]::CreateDirectory("$PSScriptRoot/../../target/installer").FullName
$src=Join-Path $tmp "Release.cs"
$exe=[IO.Path]::GetFullPath($exe)
[IO.File]::WriteAllText($src,'static class Release { internal const string Version="'+$Version+'",Hash="'+$sha+'"; }')
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 /platform:x64 /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "/resource:$zip,glim.zip" "/out:$exe" "$PSScriptRoot\PackageManager.cs" "$PSScriptRoot\Setup.cs" $src
if($LASTEXITCODE -ne 0){throw 'Setup compilation failed'}
"$((Get-FileHash $exe).Hash)  $([IO.Path]::GetFileName($exe))"|Set-Content "$exe.sha256" -Encoding ascii
Get-Item $exe | Select-Object FullName,Length
