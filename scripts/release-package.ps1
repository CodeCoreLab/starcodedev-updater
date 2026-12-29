[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ToolId,
    [Parameter(Mandatory=$true)][string]$ToolName,
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$Repository,
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$PayloadDir,
    [Parameter(Mandatory=$true)][string]$PublicKey,
    [Parameter(Mandatory=$true)][string]$PrivateKey,
    [Parameter(Mandatory=$true)][string]$OutputDir,
    [string]$AssetPrefix = $ToolId,
    [string[]]$Arguments = @(),
    [string[]]$Processes = @()
)
$ErrorActionPreference = 'Stop'
$updaterRoot = Join-Path $PSScriptRoot 'updater'
& (Join-Path $updaterRoot 'scripts/build-updater.ps1') -ToolId $ToolId -ToolName $ToolName -Version $Version -Repository $Repository -Executable $Executable -PayloadDir $PayloadDir -PublicKey $PublicKey -OutputDir $OutputDir -AssetPrefix $AssetPrefix -Arguments $Arguments -Processes $Processes
python (Join-Path $updaterRoot 'scripts/release_manifest.py') --tool-id $ToolId --repository $Repository --version $Version --asset-prefix $AssetPrefix --directory $OutputDir
if ($LASTEXITCODE -ne 0) { throw 'manifest creation failed' }
python (Join-Path $updaterRoot 'scripts/sign_manifest.py') --private-key $PrivateKey --public-key $PublicKey --manifest (Join-Path $OutputDir 'update.json') --output (Join-Path $OutputDir 'update.json.sig')
if ($LASTEXITCODE -ne 0) { throw 'manifest signature failed' }
Get-ChildItem $OutputDir -Filter '*-setup.exe','update.json','update.json.sig' -ErrorAction Stop | Select-Object Name,Length
