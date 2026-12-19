#requires -Version 7
[CmdletBinding()]
param([string]$OidnArchive = "$PSScriptRoot/target/oidn-2.5.0.zip",
      [string]$Destination = "$PSScriptRoot/output",
      [switch]$Offline, [switch]$Package)
$ErrorActionPreference = 'Stop'
$OidnArchive = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OidnArchive)
$Destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
Push-Location $PSScriptRoot
try {
    if ($Offline -and !(Test-Path -LiteralPath $OidnArchive)) { throw "Missing local OIDN archive: $OidnArchive" }
    if (!(Get-Command slangc -ErrorAction SilentlyContinue)) { throw 'Add slangc to PATH first' }
    $options = @()
    if ($Offline) { $options += '--offline' }
    cargo build --locked --release --lib --target-dir target @options
    if ($LASTEXITCODE) { throw 'Rust or shader compilation failed' }
    & ./Setup-OIDN.ps1 -Archive $OidnArchive
    Copy-Item -LiteralPath 'target/release/glim.dll' -Destination 'unity/Editor/glim.dll'
    if ($Package) {
        & ./tools/Pack.ps1 -Destination $Destination
        & ./tools/installer/Build.ps1 -Destination $Destination
    }
} finally { Pop-Location }
