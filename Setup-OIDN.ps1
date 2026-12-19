# Copyright 2026 克里斯提亚娜
#requires -Version 7
# Local Win64 runtime for the editor. Never install into Unity.exe's folder.
param([string]$EditorDir="$PSScriptRoot/unity/Editor",
      [string]$Archive="$PSScriptRoot/target/oidn-2.5.0.zip")
$ErrorActionPreference='Stop'
$expected='6ae0474ef7606d68647c1e2c2842832d6af01128ee84a523d30368a91013b707'
if(!(Test-Path "$EditorDir/Glim.cs") -or !(Test-Path "$EditorDir/Bindings.cs")){throw 'Expected Glim Editor folder'}
if(!(Test-Path -LiteralPath $Archive)){
    New-Item -ItemType Directory -Force (Split-Path -Parent $Archive)|Out-Null
    Invoke-WebRequest -Uri 'https://github.com/RenderKit/oidn/releases/download/v2.5.0/oidn-2.5.0.x64.windows.zip' -OutFile $Archive
}
if((Get-FileHash -LiteralPath $Archive).Hash -ne $expected){throw 'OIDN archive SHA-256 mismatch'}
$dest=Join-Path $EditorDir 'OIDN~'
$zip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
try{
    $plan=foreach($entry in $zip.Entries){
        if($entry.FullName -notmatch '^oidn-2\.5\.0\.x64\.windows/(bin/[^/]+\.dll|doc/[^/]+\.txt)$'){continue}
        $path=Join-Path $dest $Matches[1]
        $stream=$entry.Open()
        try{$hash=(Get-FileHash -InputStream $stream).Hash}finally{$stream.Dispose()}
        if((Test-Path -LiteralPath $path) -and (Get-FileHash -LiteralPath $path).Hash -ne $hash){throw "Existing runtime differs: $path"}
        [pscustomobject]@{Entry=$entry;Dest=$path;Hash=$hash}
    }
    if($plan.Count -ne 18){throw 'Incomplete archive'}
    New-Item -Path "$dest/bin","$dest/doc" -ItemType Directory -Force|Out-Null
    foreach($item in $plan){
        if(!(Test-Path -LiteralPath $item.Dest)){[IO.Compression.ZipFileExtensions]::ExtractToFile($item.Entry,$item.Dest)}
        if((Get-FileHash -LiteralPath $item.Dest).Hash -ne $item.Hash){throw "Verification failed: $($item.Dest)"}
    }
    Write-Output "OIDN 2.5.0 Win64 verified: $dest"
}finally{$zip.Dispose()}
