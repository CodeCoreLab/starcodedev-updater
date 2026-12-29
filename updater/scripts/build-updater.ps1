[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ToolId,
    [Parameter(Mandatory=$true)][string]$ToolName,
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$Repository,
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$PayloadDir,
    [Parameter(Mandatory=$true)][string]$PublicKey,
    [Parameter(Mandatory=$true)][string]$OutputDir,
    [string]$AssetPrefix = $ToolId,
    [string[]]$Arguments = @(),
    [string[]]$Processes = @()
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version: $Version" }
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $repoRoot 'launcher/StarCodeDevUpdater.csproj'
$publish = Join-Path $OutputDir 'publish'
$payload = Join-Path $OutputDir 'payload'
New-Item -ItemType Directory -Force -Path $publish,$payload | Out-Null
if (-not $env:STARCODEDEV_LAUNCHER_EXE) {
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    $env:STARCODEDEV_LAUNCHER_EXE = Join-Path $publish 'StarCodeDevUpdater.exe'
}
Copy-Item $env:STARCODEDEV_LAUNCHER_EXE (Join-Path $payload 'StarCodeDevUpdater.exe') -Force
Copy-Item -Recurse -Force (Join-Path $PayloadDir '*') $payload
$config = [ordered]@{
    tool_id=$ToolId; tool_name=$ToolName; version=$Version; repository=$Repository
    asset_prefix=$AssetPrefix; executable=$Executable; arguments=$Arguments
    processes=$Processes; public_key=$PublicKey; update_seconds=8
}
$config | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $payload 'update.json') -Encoding utf8
foreach ($f in @('StarCodeDevUpdater.exe','update.json',$Executable)) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $f))) { throw "Missing package file: $f" }
}
$installerNsi = Join-Path $repoRoot 'updater/installer.nsi'
Push-Location $OutputDir
try {
    & makensis.exe "-V4" "-DAPP_ID=$ToolId" "-DAPP_NAME=$ToolName" "-DAPP_VERSION=$Version" "-DPAYLOAD_DIR=$payload" "-DSETUP_NAME=$AssetPrefix-$Version-setup" $installerNsi
    if ($LASTEXITCODE -ne 0) { throw "makensis failed: $LASTEXITCODE" }
} finally { Pop-Location }
$setup = Join-Path $OutputDir "$AssetPrefix-$Version-setup.exe"
if (-not (Test-Path -LiteralPath $setup)) { throw "Installer missing: $setup" }
Get-FileHash -Algorithm SHA256 $setup | Format-List
