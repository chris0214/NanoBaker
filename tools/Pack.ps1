# Copyright 2026 克里斯提亚娜/椰果柠檬冰茶
#requires -Version 7
[CmdletBinding()]
param([string]$Destination = "$PSScriptRoot/../output")
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$src = Join-Path $root 'unity'
$info = Get-Content -LiteralPath "$src/package.json" -Raw | ConvertFrom-Json
if ($info.name -ne 'io.github.z3y.glim' -or $info.version -notmatch '^[0-9a-z.-]+$') {
    throw 'Unexpected package identity'
}
$required = @(
    'license/README.md','Editor/GlimSettingsGUI.cs','Editor/BakeHistory.cs',
    'Runtime/GlimLightmapper.cs','Editor/com.z3y.glim.editor.asmdef',
    'Editor/glim.dll','Editor/Screen/CpuPreview.cs','license/NanoBaker.txt',
    'license/ThirdParty.txt','license/Rust.html','license/Apache2-license.txt','license/BSD-3-Clause-license.txt',
    'Editor/OIDN~/bin/OpenImageDenoise.dll','Editor/OIDN~/bin/OpenImageDenoise_core.dll',
    'Editor/OIDN~/doc/LICENSE.txt','Editor/Screen/CourtStandard.shader',
    'Editor/Screen/RayStudio.cs','Editor/Scene/Temp.unity','license/MIT.txt','README.md'
)
# The open build accepts the pinned OIDN archive only. Never collect optional
# development libraries from a local Unity installation.
$vendor = @{}
foreach ($entry in Import-Csv "$PSScriptRoot/OIDN.csv") {
    $vendor[$entry.Path] = $entry.SHA256
    $required += $entry.Path
}
if ($vendor.Count -ne 18) { throw 'OIDN manifest incomplete' }
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath "$src/$name" -PathType Leaf)) { throw "Missing $name" }
}
$files = Get-ChildItem -LiteralPath $src -Recurse -File -Force |
    Where-Object { !$_.Name.StartsWith('.') } | Sort-Object FullName
$prefix = $info.name + '/'
$entries = [ordered]@{}
foreach ($file in $files) {
    $rel = [IO.Path]::GetRelativePath($src,$file.FullName).Replace('\','/')
    if ($rel.StartsWith('Editor/OIDN~/')) {
        if (!$vendor.ContainsKey($rel) -or (Get-FileHash -LiteralPath $file.FullName).Hash -ne $vendor[$rel]) {
            throw "Unverified OIDN file: $rel"
        }
    } elseif ($rel -match 'DLSS~|GlimRR|GlimScreenOIDN|nvngx|nvsdk_ngx|\.dll(\.meta)?$' -and
              $rel -notin 'Editor/glim.dll','Editor/glim.dll.meta') {
        throw "Unexpected native component in standard package: $rel"
    } elseif ($rel -notmatch '\.(asmdef|cginc|compute|cs|giparams|json|lighting|mat|md|meta|shader|txt|unity|wav|html|dll)$') {
        throw "Unexpected file type: $rel"
    }
    if ($rel.EndsWith('.meta') -and !(Test-Path -LiteralPath $file.FullName.Substring(0,$file.FullName.Length-5))) { continue }
    if ($rel -match '(^|/)(Assets|Library|Tests|Desk|Temp)/|Sponza|SaltRoom|RRStudy|\.log$|\.pdb$|\.csproj$' -or
        ($rel.EndsWith('.unity') -and $rel -ne 'Editor/Scene/Temp.unity')) { throw "Unexpected file $rel" }
    if ($rel -notmatch '~/|\.meta$' -and !(Test-Path -LiteralPath ($file.FullName+'.meta'))) { throw "Missing meta for $rel" }
    if ($rel -match '\.(cs|cginc|shader)$' -and
        (Select-String -LiteralPath $file.FullName -Pattern 'GlimLab/|\.screen-test|RRStudy|SponzaDesk|NaPBRDesk|[A-Za-z]:[\\/]VrchatShader' -Quiet)) { throw "Test dependency $rel" }
    $entries.Add($prefix + $rel, $file.FullName)
}
$dir = [IO.Directory]::CreateDirectory($Destination).FullName
$zip = Join-Path $dir ("NanoBaker-" + $info.version + ".zip")
if (Test-Path -LiteralPath $zip) { throw "Already built $zip" }
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($key in $entries.Keys) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$entries[$key],$key)
    }
} finally { $archive.Dispose() }

$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne $entries.Count) { throw 'Bad entry count' }
    foreach ($entry in $archive.Entries) {
        $stream = $entry.Open()
        try { $actual = (Get-FileHash -InputStream $stream).Hash }
        finally { $stream.Dispose() }
        $expected = (Get-FileHash -LiteralPath $entries[$entry.FullName]).Hash
        if ($actual -ne $expected) { throw "Mismatch $($entry.FullName)" }
    }
} finally { $archive.Dispose() }
$sha = (Get-FileHash -LiteralPath $zip).Hash
"$sha  $([IO.Path]::GetFileName($zip))" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
"$($entries.Count) files, $((Get-Item -LiteralPath $zip).Length) bytes, $sha"
