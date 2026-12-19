#requires -Version 7
# Build local integration code only. Do not copy or package NVIDIA SDK files.
param([Parameter(Mandatory)][string]$Sdk,
      [Parameter(Mandatory)][string]$Cuda,
      [Parameter(Mandatory)][string]$Oidn,
      [Parameter(Mandatory)][guid]$ProjectId)
$ErrorActionPreference = 'Stop'
if (!(Get-Command cl.exe -ErrorAction SilentlyContinue)) { throw 'Run in an x64 VS developer shell' }
$Sdk = (Resolve-Path -LiteralPath $Sdk).Path
$Cuda = (Resolve-Path -LiteralPath $Cuda).Path
$Oidn = (Resolve-Path -LiteralPath $Oidn).Path
$ngx = "$Sdk/lib/Windows_x86_64/x64/nvsdk_ngx_d.lib"
foreach ($file in $ngx, "$Cuda/lib/x64/cuda.lib", "$Sdk/include/nvsdk_ngx.h", "$Oidn/include/OpenImageDenoise/oidn.h") {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing $file" }
}
$out = [IO.Directory]::CreateDirectory("$PSScriptRoot/../../target/rtx-local").FullName
Push-Location $out
try {
    '#define NANOBAKER_NGX_PROJECT_ID "' + $ProjectId.ToString('D') + '"' | Set-Content project.h -Encoding ascii
    $flags = @('/nologo','/utf-8','/EHsc','/std:c++17','/O2','/MD','/LD',"/I$Cuda/include")
    $libs = @("$Cuda/lib/x64/cuda.lib",'d3d11.lib','dxgi.lib','advapi32.lib','shell32.lib','ole32.lib','user32.lib')
    cl.exe @flags "/FI$out/project.h" "/I$Sdk/include" "$PSScriptRoot/GlimRR.cpp" /link $ngx @libs /OUT:GlimRR.dll
    if ($LASTEXITCODE) { throw 'NGX bridge build failed' }
    cl.exe @flags "/I$Oidn/include" "$PSScriptRoot/GlimScreenOIDN.cpp" /link @libs /OUT:GlimScreenOIDN.dll
    if ($LASTEXITCODE) { throw 'CUDA OIDN bridge build failed' }
    Copy-Item -LiteralPath "$PSScriptRoot/GlimRR.dll.meta","$PSScriptRoot/GlimScreenOIDN.dll.meta" -Destination $out
    Write-Output "Local bridge files in $out"
} finally { Pop-Location }
