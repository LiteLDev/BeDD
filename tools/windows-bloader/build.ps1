# Stage the exact BLoader artifact built for CopperCore, alongside the clone-image tool.
param(
    [Parameter(Mandatory=$true)][string]$Destination,
    [Parameter(Mandatory=$true)][string]$CopperBLoader
)
$ErrorActionPreference = "Stop"
$loader = Get-Item -LiteralPath $CopperBLoader
$dest = [IO.Directory]::CreateDirectory($Destination).FullName
if ($loader.PSIsContainer -or $loader.Name -ne "BLoader.dll") { throw "Expected the CGL build artifact BLoader.dll" }
$layout = @()
if (!(Test-Path "$PSScriptRoot/../../../CGL/src-tauri/src/pe/mod.rs") -and
    (Test-Path "$PSScriptRoot/../../../../CGL/CGL/src-tauri/src/pe/mod.rs")) {
    $layout = @("--cfg", "cgl_nested_snapshot")
}
rustc --edition 2021 -O @layout "$PSScriptRoot/prepare.rs" -o "$dest/BeDDPrepare.exe"
if ($LASTEXITCODE) { throw "BeDDPrepare build failed" }
Copy-Item -LiteralPath $loader.FullName -Destination "$dest/BLoader.dll" -Force
if ((Get-FileHash -LiteralPath $loader.FullName).Hash -ne (Get-FileHash -LiteralPath "$dest/BLoader.dll").Hash) {
    throw "Staged BLoader.dll does not match the CGL build artifact"
}
