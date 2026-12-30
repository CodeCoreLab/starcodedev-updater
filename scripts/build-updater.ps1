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
    [int]$UpdateSeconds = 1800,
    [switch]$RequireAdmin,
    [switch]$NoShortcuts,
    [string]$ReleaseTag = '',
    [bool]$LaunchOnStart = $true,
    [string]$AliasExecutable = '',
    [string[]]$Mirrors = @('https://ghproxy.net','https://gh-proxy.com')
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version: $Version" }
# NSIS 的 -DCONFIG_NSH 相对路径按 .nsi 所在目录解析；此处统一转绝对路径，避免相对 OutputDir 找不到 nsh。
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
$PayloadDir = [IO.Path]::GetFullPath($PayloadDir)
if ($ToolId -notmatch '^[A-Za-z0-9_.-]+$' -or $AssetPrefix -notmatch '^[A-Za-z0-9_.-]+$') { throw "Invalid tool id or asset prefix" }
if ($Executable -match '[/\\]' -or [IO.Path]::IsPathRooted($Executable)) { throw "Executable must be a file name at payload root: $Executable" }

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $repoRoot 'launcher/StarCodeDevUpdater.csproj'
$publish = Join-Path $OutputDir 'launcher-publish'
$payload = Join-Path $OutputDir 'payload'
if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publish,$payload | Out-Null

$manifestPath = if ($RequireAdmin) { Join-Path $repoRoot 'launcher/app.admin.manifest' } else { Join-Path $repoRoot 'launcher/app.manifest' }
$launcherExe = $env:STARCODEDEV_LAUNCHER_EXE
# 缓存键按是否管理员区分，避免把 asInvoker 启动器误用于 requireAdministrator 工具。
$cacheKey = if ($RequireAdmin) { 'STARCODEDEV_LAUNCHER_ADMIN_EXE' } else { 'STARCODEDEV_LAUNCHER_EXE' }
if ($env:STARCODEDEV_LAUNCHER_EXE -and -not $RequireAdmin) {
    # 显式指定环境变量时仅用于非提权场景
} elseif (-not (Get-Item "Env:$cacheKey" -ErrorAction SilentlyContinue)) {
    $pubDir = Join-Path $publish ($(if ($RequireAdmin) { 'admin' } else { 'user' }))
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:EnableCompressionInSingleFile=true -p:ApplicationManifest="$manifestPath" -o $pubDir
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    Set-Item "Env:$cacheKey" (Join-Path $pubDir 'StarCodeDevUpdater.exe')
}
$launcherExe = (Get-Item "Env:$cacheKey" -ErrorAction SilentlyContinue)?.Value
if (-not $launcherExe) { $launcherExe = $env:STARCODEDEV_LAUNCHER_EXE }
if (-not (Test-Path -LiteralPath $launcherExe)) { throw "Launcher missing: $launcherExe" }

Copy-Item -Recurse -Force (Join-Path $PayloadDir '*') $payload
Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $payload 'StarCodeDevUpdater.exe') -Force
if ($AliasExecutable -and $AliasExecutable -ne 'StarCodeDevUpdater.exe') {
    Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $payload $AliasExecutable) -Force
}

# 本地安装目录内的更新器配置与远端 Release 清单（update.json）分离命名，杜绝混淆。
$config = [ordered]@{
    tool_id=$ToolId; tool_name=$ToolName; version=$Version; repository=$Repository
    asset_prefix=$AssetPrefix; executable=$Executable; arguments=$Arguments
    processes=$Processes; public_key=$PublicKey; update_seconds=$UpdateSeconds
    release_tag=($(if ($ReleaseTag) { $ReleaseTag } else { $null }))
    launch_on_start=$LaunchOnStart
    mirrors=@($Mirrors)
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
# 中文 ToolName / Executable 写入 UTF-8 BOM 的 nsh 配置，由 makensis !include 读取，
# 避免英文系统 runner 上命令行 -D 参数经 ANSI 代码页丢失中文变成问号。
$nshLines = @(
    ('!define APP_ID "' + ($ToolId -replace '"', '') + '"')
    ('!define APP_NAME "' + ($ToolName -replace '"', '') + '"')
    ('!define APP_VERSION "' + $Version + '"')
    ('!define PAYLOAD_DIR "' + ($payload -replace '\\', '/') + '"')
    ('!define SETUP_NAME "' + $AssetPrefix + '-' + $Version + '-setup"')
    ('!define OUT_FILE "' + ($setup -replace '\\', '/') + '"')
    ('!define APP_ICON "' + ($Executable -replace '"', '') + '"')
)
if ($RequireAdmin) { $nshLines += '!define REQUEST_EXEC_LEVEL admin' }
if ($NoShortcuts) { $nshLines += '!define NO_SHORTCUTS 1' }
$nshFile = Join-Path $OutputDir 'package-config.nsh'
[IO.File]::WriteAllText($nshFile, ($nshLines -join "`r`n") + "`r`n", (New-Object Text.UTF8Encoding $true))

$nsisArgs = @("-V4", "-INPUTCHARSET", "UTF8", "-DCONFIG_NSH=$nshFile")
Push-Location $OutputDir
try {
    & $makensis @nsisArgs $installerNsi
    if ($LASTEXITCODE -ne 0) { throw "makensis failed: $LASTEXITCODE" }
} finally { Pop-Location }
if (-not (Test-Path -LiteralPath $setup)) { throw "Installer missing: $setup" }
Write-Host ("Built {0} ({1} bytes, sha256={2})" -f $setup, (Get-Item $setup).Length, (Get-FileHash -Algorithm SHA256 $setup).Hash)
