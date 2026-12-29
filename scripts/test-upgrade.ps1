[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$TestRoot)
$ErrorActionPreference = 'Stop'
$env:STARCODEDEV_LAUNCHER_EXE = Join-Path $env:RUNNER_TEMP 'launcher/StarCodeDevUpdater.exe'
& (Join-Path $PSScriptRoot 'build-updater.ps1') -ToolId 'fixture' -ToolName 'Update Fixture' -Version '0.0.1' -Repository 'fixture/repo' -Executable 'FixtureApp.exe' -PayloadDir (Join-Path $TestRoot 'v1') -PublicKey $env:FIXTURE_PUBLIC_KEY -OutputDir (Join-Path $TestRoot 'out1')
if ($LASTEXITCODE -ne 0) { throw 'v1 package failed' }
& (Join-Path $PSScriptRoot 'build-updater.ps1') -ToolId 'fixture' -ToolName 'Update Fixture' -Version '0.0.2' -Repository 'fixture/repo' -Executable 'FixtureApp.exe' -PayloadDir (Join-Path $TestRoot 'v2') -PublicKey $env:FIXTURE_PUBLIC_KEY -OutputDir (Join-Path $TestRoot 'out2')
if ($LASTEXITCODE -ne 0) { throw 'v2 package failed' }
python (Join-Path $PSScriptRoot 'release_manifest.py') --tool-id fixture --repository fixture/repo --version 0.0.2 --asset-prefix fixture --directory (Join-Path $TestRoot 'out2')
if ($LASTEXITCODE -ne 0) { throw 'manifest failed' }
python (Join-Path $PSScriptRoot 'sign_manifest.py') --private-key $env:FIXTURE_PRIVATE_KEY --public-key $env:FIXTURE_PUBLIC_KEY --manifest (Join-Path $TestRoot 'out2/update.json') --output (Join-Path $TestRoot 'out2/update.json.sig')
if ($LASTEXITCODE -ne 0) { throw 'signing failed' }
$install = Join-Path $TestRoot 'installed'
$setup = Start-Process (Join-Path $TestRoot 'out1/fixture-0.0.1-setup.exe') -ArgumentList "/S","/D=$install" -Wait -PassThru -WindowStyle Hidden
if ($setup.ExitCode -ne 0) { throw "initial install failed: $($setup.ExitCode)" }
if (-not (Test-Path "$install/StarCodeDevUpdater.exe")) { throw 'launcher not installed' }
Set-Content -LiteralPath "$install/data/keep.txt" -Value 'preserve-this-data'
$serverRoot = Join-Path $TestRoot 'http'
New-Item -ItemType Directory -Force -Path "$serverRoot/repos/fixture/repo/releases/latest/download","$serverRoot/fixture/repo/releases/download/v0.0.2" | Out-Null
Copy-Item "$TestRoot/out2/update.json*" "$serverRoot/repos/fixture/repo/releases/latest/download/"
Copy-Item "$TestRoot/out2/fixture-0.0.2-setup.exe" "$serverRoot/fixture/repo/releases/download/v0.0.2/"
$server = Start-Process python -ArgumentList '-m','http.server','18765','--bind','127.0.0.1','--directory',$serverRoot -PassThru -WindowStyle Hidden
$env:STARCODEDEV_UPDATE_BASE_URL = 'http://127.0.0.1:18765/repos'
$env:STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL = 'http://127.0.0.1:18765'
try {
    $launcher = Start-Process "$install/StarCodeDevUpdater.exe" -WorkingDirectory $install -PassThru
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        if ((Test-Path "$install/running-version.txt") -and (Get-Content "$install/running-version.txt" -Raw).Trim() -eq '0.0.2') { break }
    }
    $actual = (Get-Content "$install/running-version.txt" -Raw).Trim()
    if ($actual -ne '0.0.2') {
        Get-Content "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log" -ErrorAction SilentlyContinue
        throw "Upgrade did not reach 0.0.2; actual=$actual"
    }
    if ((Get-Content "$install/data/keep.txt" -Raw).Trim() -ne 'preserve-this-data') { throw 'Data not preserved' }
    Write-Host 'UPGRADE PASS: 0.0.1 -> 0.0.2, restarted, data preserved'
} finally {
    Get-Process StarCodeDevUpdater,FixtureApp -ErrorAction SilentlyContinue | Stop-Process -Force
    if ($server) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
}
Write-Host 'Package and upgrade checks completed.'
