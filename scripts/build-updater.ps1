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
    [string[]]$Processes = @(),
    [int]$UpdateSeconds = 1800
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version: $Version" }
if ($ToolId -notmatch '^[A-Za-z0-9_.-]+$' -or $AssetPrefix -notmatch '^[A-Za-z0-9_.-]+$') { throw "Invalid tool id or asset prefix" }
if ($Executable -match '[/\\]' -or [IO.Path]::IsPathRooted($Executable)) { throw "Executable must be a file name at payload root: $Executable" }

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $repoRoot 'launcher/StarCodeDevUpdater.csproj'
$publish = Join-Path $OutputDir 'launcher-publish'
$payload = Join-Path $OutputDir 'payload'
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publish,$payload | Out-Null

$launcherExe = $env:STARCODEDEV_LAUNCHER_EXE
if (-not $launcherExe) {
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:EnableCompressionInSingleFile=true -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    $launcherExe = Join-Path $publish 'StarCodeDevUpdater.exe'
}
if (-not (Test-Path -LiteralPath $launcherExe)) { throw "Launcher missing: $launcherExe" }

Copy-Item -Recurse -Force (Join-Path $PayloadDir '*') $payload
Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $payload 'StarCodeDevUpdater.exe') -Force

# 本地安装目录内的更新器配置与远端 Release 清单（update.json）分离命名，杜绝混淆。
$config = [ordered]@{
    tool_id=$ToolId; tool_name=$ToolName; version=$Version; repository=$Repository
    asset_prefix=$AssetPrefix; executable=$Executable; arguments=$Arguments
    processes=$Processes; public_key=$PublicKey; update_seconds=$UpdateSeconds
}
$config | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $payload 'update-config.json') -Encoding utf8

foreach ($f in @('StarCodeDevUpdater.exe','update-config.json',$Executable)) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $f))) { throw "Missing package file: $f" }
}

# 生成已安装文件清单（相对路径、反斜杠、LF 换行），供升级清理旧文件与卸载使用。
$files = Get-ChildItem -LiteralPath $payload -Recurse -File | ForEach-Object {
    $_.FullName.Substring($payload.Length).TrimStart('\').Replace('/', '\')
} | Where-Object { $_ -ne 'payload-manifest.txt' } | Sort-Object
[IO.File]::WriteAllText((Join-Path $payload 'payload-manifest.txt'), (($files -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))

$installerNsi = Join-Path $repoRoot 'installer/installer.nsi'
if (-not (Test-Path -LiteralPath $installerNsi)) { throw "Installer template missing: $installerNsi" }

$makensis = (Get-Command makensis.exe -ErrorAction SilentlyContinue)?.Source
if (-not $makensis) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\NSIS\makensis.exe",
        "$env:ProgramFiles\NSIS\makensis.exe",
        "$env:LOCALAPPDATA\Programs\NSIS\makensis.exe"
    )
    $makensis = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $makensis) {
    choco install nsis -y --no-progress --limit-output
    if ($LASTEXITCODE -ne 0) { throw 'Failed to install NSIS via choco' }
    $makensis = "${env:ProgramFiles(x86)}\NSIS\makensis.exe"
}
if (-not (Test-Path -LiteralPath $makensis)) { throw "makensis.exe not found (checked PATH and NSIS install dirs)" }
Write-Host "Using NSIS: $makensis"

$setup = [IO.Path]::GetFullPath((Join-Path $OutputDir "$AssetPrefix-$Version-setup.exe"))
Push-Location $OutputDir
try {
    & $makensis "-V4" "-DAPP_ID=$ToolId" "-DAPP_NAME=$ToolName" "-DAPP_VERSION=$Version" "-DPAYLOAD_DIR=$payload" "-DSETUP_NAME=$AssetPrefix-$Version-setup" "-DOUT_FILE=$setup" $installerNsi
    if ($LASTEXITCODE -ne 0) { throw "makensis failed: $LASTEXITCODE" }
} finally { Pop-Location }
if (-not (Test-Path -LiteralPath $setup)) { throw "Installer missing: $setup" }
Write-Host ("Built {0} ({1} bytes, sha256={2})" -f $setup, (Get-Item $setup).Length, (Get-FileHash -Algorithm SHA256 $setup).Hash)
