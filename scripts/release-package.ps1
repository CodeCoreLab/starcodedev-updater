[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ToolId,
    [Parameter(Mandatory=$true)][string]$ToolName,
    [Parameter(Mandatory=$true)][string]$Version,
    [Parameter(Mandatory=$true)][string]$Repository,
    [Parameter(Mandatory=$true)][string]$Executable,
    [Parameter(Mandatory=$true)][string]$PayloadDir,
    [Parameter(Mandatory=$true)][string]$PublicKey,
    [string]$PrivateKey = $env:STARCODEDEV_SIGNING_PRIVATE_KEY,
    [Parameter(Mandatory=$true)][string]$OutputDir,
    [string]$AssetPrefix = $ToolId,
    [string[]]$Arguments = @(),
    [string[]]$Processes = @(),
    [int]$UpdateSeconds = 1800,
    [switch]$SkipSign,
    [switch]$RequireAdmin,
    [switch]$NoShortcuts,
    [string]$ReleaseTag = '',
    [bool]$LaunchOnStart = $true,
    [string]$AliasExecutable = '',
    [string[]]$Mirrors = @('https://ghproxy.net','https://gh-proxy.com')
)
$ErrorActionPreference = 'Stop'
if (-not $SkipSign -and [string]::IsNullOrWhiteSpace($PrivateKey)) { throw 'PrivateKey (or STARCODEDEV_SIGNING_PRIVATE_KEY) is required unless -SkipSign' }
$python = if ($env:PYTHON) { $env:PYTHON } else { 'python' }

& (Join-Path $PSScriptRoot 'build-updater.ps1') -ToolId $ToolId -ToolName $ToolName -Version $Version -Repository $Repository -Executable $Executable -PayloadDir $PayloadDir -PublicKey $PublicKey -OutputDir $OutputDir -AssetPrefix $AssetPrefix -Arguments $Arguments -Processes $Processes -UpdateSeconds $UpdateSeconds -RequireAdmin:$RequireAdmin -NoShortcuts:$NoShortcuts -ReleaseTag $ReleaseTag -LaunchOnStart $LaunchOnStart -AliasExecutable $AliasExecutable -Mirrors $Mirrors
if ($LASTEXITCODE -ne 0) { throw "build-updater failed: $LASTEXITCODE" }

& $python (Join-Path $PSScriptRoot 'release_manifest.py') --tool-id $ToolId --repository $Repository --version $Version --asset-prefix $AssetPrefix --directory $OutputDir --release-tag $ReleaseTag
if ($LASTEXITCODE -ne 0) { throw "release_manifest failed: $LASTEXITCODE" }

if (-not $SkipSign) {
    & $python (Join-Path $PSScriptRoot 'sign_manifest.py') --private-key $PrivateKey --public-key $PublicKey --manifest (Join-Path $OutputDir 'update.json') --output (Join-Path $OutputDir 'update.json.sig')
    if ($LASTEXITCODE -ne 0) { throw "sign_manifest failed: $LASTEXITCODE" }
}

$names = @("$AssetPrefix-$Version-setup.exe", 'update.json')
if (-not $SkipSign) { $names += 'update.json.sig' }
$items = foreach ($n in $names) { Get-Item -LiteralPath (Join-Path $OutputDir $n) -ErrorAction Stop }
$items | Select-Object Name, Length
