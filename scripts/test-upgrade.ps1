[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$TestRoot)
$ErrorActionPreference = 'Stop'
$env:STARCODEDEV_LAUNCHER_EXE = Join-Path $env:RUNNER_TEMP 'launcher/StarCodeDevUpdater.exe'
$env:STARCODEDEV_NO_UI = '1'
$env:STARCODEDEV_UPDATE_SECONDS = '2'
$python = if ($env:PYTHON) { $env:PYTHON } else { 'python' }

function Assert-LastExit([string]$what) {
    if ($LASTEXITCODE -ne 0) { throw "$what failed: $LASTEXITCODE" }
}

function Get-SafeContent([string]$p) {
    if (Test-Path -LiteralPath $p) { return (Get-Content -LiteralPath $p -Raw -ErrorAction SilentlyContinue) }
    return "<MISSING: $p>"
}

function Dump-Diagnostics([string]$installDir) {
    Write-Host "=== Installed dir listing: $installDir ==="
    Get-ChildItem $installDir -Force -ErrorAction SilentlyContinue | Select-Object Name, Length | Format-Table | Out-String | Write-Host
    Write-Host "=== updater.log ==="
    $log = "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log"
    if (Test-Path $log) { Get-Content $log -ErrorAction SilentlyContinue | Write-Host } else { Write-Host "(no updater.log)" }
    Write-Host "=== Running processes ==="
    Get-Process StarCodeDevUpdater,FixtureApp,python -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path | Format-Table | Out-String | Write-Host
}

function Stop-FixtureProcesses([string]$root) {
    Get-Process StarCodeDevUpdater,FixtureApp -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            $p = $_.Path
            if ($p -and $p.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
        } catch {}
    }
}

function Start-MockFeed([string]$serverRoot, [int]$port) {
    $server = Start-Process $python -ArgumentList '-m','http.server',"$port",'--bind','127.0.0.1','--directory',$serverRoot -PassThru -WindowStyle Hidden
    $ok = $false
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $null = Invoke-WebRequest -Uri "http://127.0.0.1:$port/" -UseBasicParsing -TimeoutSec 2
            $ok = $true; break
        } catch { Start-Sleep -Milliseconds 300 }
    }
    if (-not $ok) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue; throw "Mock HTTP server on port $port did not start" }
    return $server
}

function Start-SlowFeed([string]$serverRoot, [int]$port) {
    # 安装包响应故意延迟 32 秒：HttpClient 全局 30 秒超时会在此处截断大文件下载，用于回归验证。
    $script = Join-Path (Split-Path $serverRoot -Parent) 'slow_feed.py'
    @'
import http.server, sys, time
root, port = sys.argv[1], int(sys.argv[2])
class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *a, **k):
        super().__init__(*a, directory=root, **k)
    def do_GET(self):
        if self.path.endswith('-setup.exe'):
            time.sleep(32)
        super().do_GET()
    def log_message(self, *a):
        pass
http.server.ThreadingHTTPServer(('127.0.0.1', port), Handler).serve_forever()
'@ | Set-Content -LiteralPath $script -Encoding ascii
    $server = Start-Process $python -ArgumentList $script,$serverRoot,"$port" -PassThru -WindowStyle Hidden
    $ok = $false
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $null = Invoke-WebRequest -Uri "http://127.0.0.1:$port/" -UseBasicParsing -TimeoutSec 2
            $ok = $true; break
        } catch { Start-Sleep -Milliseconds 300 }
    }
    if (-not $ok) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue; throw "Slow HTTP server on port $port did not start" }
    return $server
}

# ---- 1. 构造两个版本的安装包（同一密钥对、同一 tool_id 基础参数） ----
$keys = & $python (Join-Path $PSScriptRoot 'sign_manifest.py') --generate-key | ConvertFrom-Json
Assert-LastExit 'generate-key'
$wrongKeys = & $python (Join-Path $PSScriptRoot 'sign_manifest.py') --generate-key | ConvertFrom-Json
Assert-LastExit 'generate-key (wrong)'
$env:FIXTURE_PUBLIC_KEY = $keys.public
$env:FIXTURE_PRIVATE_KEY = $keys.private

foreach ($v in @('0.0.1', '0.0.2')) {
    $srcDir = Join-Path $TestRoot ("payload-" + $v)
    New-Item -ItemType Directory -Force -Path $srcDir | Out-Null
    # workflow 已把对应版本的 FixtureApp 发布到 $RUNNER_TEMP/v1 与 v2
    $tag = if ($v -eq '0.0.1') { 'v1' } else { 'v2' }
    Copy-Item (Join-Path $env:RUNNER_TEMP "$tag/FixtureApp.exe") (Join-Path $srcDir 'FixtureApp.exe') -Force
    if ($v -eq '0.0.1') {
        # 仅存在于旧版的文件，用于验证升级后旧文件清理逻辑生效。
        Set-Content -LiteralPath (Join-Path $srcDir 'legacy-only.txt') -Value 'should-be-removed'
    }
    $outDir = Join-Path $TestRoot ("out-" + $v)
    & (Join-Path $PSScriptRoot 'release-package.ps1') -ToolId 'fixture' -ToolName 'Update Fixture' -Version $v -Repository 'fixture/repo' -Executable 'FixtureApp.exe' -PayloadDir $srcDir -PublicKey $env:FIXTURE_PUBLIC_KEY -PrivateKey $env:FIXTURE_PRIVATE_KEY -OutputDir $outDir -AssetPrefix 'fixture'
    Assert-LastExit "package $v"
    $cfgCheck = Get-Content (Join-Path $outDir 'payload/update-config.json') -Raw | ConvertFrom-Json
    if (@($cfgCheck.mirrors).Count -lt 2) { throw "update-config.json missing preset mirrors for $v" }
}

# ---- 2. 负向场景 A：签名错误（用另一把私钥签同样内容）必须拒绝安装且不误关业务进程 ----
$badSigRoot = Join-Path $TestRoot 'neg-sig'
$badSigInstall = Join-Path $badSigRoot 'installed'
$s = Start-Process (Join-Path $TestRoot 'out-0.0.1/fixture-0.0.1-setup.exe') -ArgumentList "/S","/D=$badSigInstall" -Wait -PassThru -WindowStyle Hidden
if ($s.ExitCode -ne 0) { throw "bad-sig initial install failed: $($s.ExitCode)" }
$feedA = Join-Path $badSigRoot 'feed'
New-Item -ItemType Directory -Force -Path "$feedA/fixture/repo/releases/latest/download","$feedA/fixture/repo/releases/download/v0.0.2" | Out-Null
Copy-Item "$TestRoot/out-0.0.2/update.json" "$feedA/fixture/repo/releases/latest/download/update.json"
& $python (Join-Path $PSScriptRoot 'sign_manifest.py') --private-key $wrongKeys.private --public-key $wrongKeys.public --manifest "$TestRoot/out-0.0.2/update.json" --output "$feedA/fixture/repo/releases/latest/download/update.json.sig"
Assert-LastExit 'wrong-key sign'
# 关键：如果恶意方同时替换了 update.json 里的哈希/大小来匹配篡改包，签名也必须拦住。
$tamperedJsonPath = "$feedA/fixture/repo/releases/latest/download/update.json"
$tj = Get-Content $tamperedJsonPath -Raw | ConvertFrom-Json
$tj.sha256 = ('0' * 64)
$tj | ConvertTo-Json | Set-Content -LiteralPath $tamperedJsonPath -Encoding utf8
& $python (Join-Path $PSScriptRoot 'sign_manifest.py') --private-key $wrongKeys.private --public-key $wrongKeys.public --manifest $tamperedJsonPath --output "$feedA/fixture/repo/releases/latest/download/update.json.sig"
Assert-LastExit 'wrong-key re-sign tampered manifest'
Copy-Item "$TestRoot/out-0.0.2/fixture-0.0.2-setup.exe" "$feedA/fixture/repo/releases/download/v0.0.2/"
$serverA = Start-MockFeed $feedA 18761
$env:STARCODEDEV_UPDATE_BASE_URL = 'http://127.0.0.1:18761'
$env:STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL = 'http://127.0.0.1:18761'
try {
    $null = Start-Process "$badSigInstall/StarCodeDevUpdater.exe" -WorkingDirectory $badSigInstall -PassThru
    Start-Sleep -Seconds 18
    $cfgText = Get-SafeContent "$badSigInstall/update-config.json"
    $cfgVer = try { ($cfgText | ConvertFrom-Json).version } catch { '<INVALID-JSON>' }
    $verAfter = (Get-SafeContent "$badSigInstall/running-version.txt").Trim()
    $logA = Get-SafeContent "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log"
    if ($cfgVer -ne '0.0.1' -or $verAfter -ne '0.0.1' -or $logA -notmatch '更新清单签名无效，已阻止安装') {
        Dump-Diagnostics $badSigInstall
        throw "Negative A failed: cfg=$cfgVer running=$verAfter logHasSigReject=$($logA -match '更新清单签名无效，已阻止安装')"
    }
    $bizRunning = Get-Process FixtureApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$badSigInstall*" }
    if (-not $bizRunning) { Dump-Diagnostics $badSigInstall; throw 'FixtureApp was closed even though update was rejected before apply' }
    Write-Host 'NEGATIVE PASS A: forged signature rejected with exact reason, business app kept running.'
} finally {
    Stop-FixtureProcesses $badSigInstall
    Stop-Process -Id $serverA.Id -Force -ErrorAction SilentlyContinue
}

# ---- 3. 负向场景 B：签名有效，但下载到的安装包被篡改（SHA-256 不匹配）必须拒绝安装 ----
$badHashRoot = Join-Path $TestRoot 'neg-hash'
$badHashInstall = Join-Path $badHashRoot 'installed'
$s = Start-Process (Join-Path $TestRoot 'out-0.0.1/fixture-0.0.1-setup.exe') -ArgumentList "/S","/D=$badHashInstall" -Wait -PassThru -WindowStyle Hidden
if ($s.ExitCode -ne 0) { throw "bad-hash initial install failed: $($s.ExitCode)" }
$feedB = Join-Path $badHashRoot 'feed'
New-Item -ItemType Directory -Force -Path "$feedB/fixture/repo/releases/latest/download","$feedB/fixture/repo/releases/download/v0.0.2" | Out-Null
Copy-Item "$TestRoot/out-0.0.2/update.json" "$feedB/fixture/repo/releases/latest/download/update.json"
Copy-Item "$TestRoot/out-0.0.2/update.json.sig" "$feedB/fixture/repo/releases/latest/download/update.json.sig"
# 篡改安装包字节：翻转前部 16 字节并追加 32 字节，同时大小也与清单不一致。
$bytes = [IO.File]::ReadAllBytes("$TestRoot/out-0.0.2/fixture-0.0.2-setup.exe")
for ($i = 0; $i -lt 16; $i++) { $bytes[$i] = $bytes[$i] -bxor 0xFF }
[IO.File]::WriteAllBytes("$feedB/fixture/repo/releases/download/v0.0.2/fixture-0.0.2-setup.exe", $bytes + (New-Object byte[] 32))
$serverB = Start-MockFeed $feedB 18762
$env:STARCODEDEV_UPDATE_BASE_URL = 'http://127.0.0.1:18762'
$env:STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL = 'http://127.0.0.1:18762'
try {
    # 清理 A 阶段日志，保证 B 的原因断言只匹配本轮记录。
    Remove-Item "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log" -Force -ErrorAction SilentlyContinue
    $null = Start-Process "$badHashInstall/StarCodeDevUpdater.exe" -WorkingDirectory $badHashInstall -PassThru
    Start-Sleep -Seconds 18
    $cfgText = Get-SafeContent "$badHashInstall/update-config.json"
    $cfgVer = try { ($cfgText | ConvertFrom-Json).version } catch { '<INVALID-JSON>' }
    $verAfter = (Get-SafeContent "$badHashInstall/running-version.txt").Trim()
    $logB = Get-SafeContent "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log"
    if ($cfgVer -ne '0.0.1' -or $verAfter -ne '0.0.1' -or $logB -notmatch '大小超过清单|大小或 SHA-256 不匹配') {
        Dump-Diagnostics $badHashInstall
        throw "Negative B failed: cfg=$cfgVer running=$verAfter"
    }
    $bizRunning = Get-Process FixtureApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$badHashInstall*" }
    if (-not $bizRunning) { Dump-Diagnostics $badHashInstall; throw 'FixtureApp was closed even though hash check failed' }
    Write-Host 'NEGATIVE PASS B: tampered installer rejected with exact reason, business app kept running.'
} finally {
    Stop-FixtureProcesses $badHashInstall
    Stop-Process -Id $serverB.Id -Force -ErrorAction SilentlyContinue
}

# ---- 4. 正向场景：真实 0.0.1 -> 0.0.2 自动关闭、静默安装、自动重启、保留用户数据、清理旧文件 ----
$install = Join-Path $TestRoot 'installed folder'
$s = Start-Process (Join-Path $TestRoot 'out-0.0.1/fixture-0.0.1-setup.exe') -ArgumentList "/S","/D=$install" -Wait -PassThru -WindowStyle Hidden
if ($s.ExitCode -ne 0) { throw "initial install failed: $($s.ExitCode)" }
if (-not (Test-Path "$install/StarCodeDevUpdater.exe")) { throw 'launcher not installed' }
New-Item -ItemType Directory -Force -Path "$install/data" | Out-Null
Set-Content -LiteralPath "$install/data/keep.txt" -Value 'preserve-this-data'
if (-not (Test-Path "$install/legacy-only.txt")) { throw 'legacy-only.txt missing before upgrade (test setup broken)' }
# 放一个只属于 0.0.1 的旧文件？通过修改 payload 清单不现实，直接断言新文件覆盖与版本号变化。
$serverRoot = Join-Path $TestRoot 'http'
New-Item -ItemType Directory -Force -Path "$serverRoot/fixture/repo/releases/latest/download","$serverRoot/fixture/repo/releases/download/v0.0.2" | Out-Null
Copy-Item "$TestRoot/out-0.0.2/update.json*" "$serverRoot/fixture/repo/releases/latest/download/"
Copy-Item "$TestRoot/out-0.0.2/fixture-0.0.2-setup.exe" "$serverRoot/fixture/repo/releases/download/v0.0.2/"
$server = Start-SlowFeed $serverRoot 18765
$env:STARCODEDEV_UPDATE_BASE_URL = 'http://127.0.0.1:18765'
$env:STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL = 'http://127.0.0.1:18765'
try {
    Remove-Item "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log" -Force -ErrorAction SilentlyContinue
    $launcher = Start-Process "$install/StarCodeDevUpdater.exe" -WorkingDirectory $install -PassThru
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 2
        if ((Test-Path "$install/running-version.txt") -and (Get-Content "$install/running-version.txt" -Raw).Trim() -eq '0.0.2') {
            # 再确认 launcher 也已经重启并稳定驻留（而非瞬时写入后退出）
            Start-Sleep -Seconds 4
            break
        }
    }
    $actual = (Get-Content "$install/running-version.txt" -Raw).Trim()
    if ($actual -ne '0.0.2') {
        Get-Content "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log" -ErrorAction SilentlyContinue | Write-Host
        throw "Upgrade did not reach 0.0.2; actual=$actual"
    }
    $cfgNow = Get-Content "$install/update-config.json" -Raw | ConvertFrom-Json
    if ($cfgNow.version -ne '0.0.2') { Dump-Diagnostics $install; throw "update-config.json version was not updated to 0.0.2 (got $($cfgNow.version))" }
    if ((Get-Content "$install/data/keep.txt" -Raw).Trim() -ne 'preserve-this-data') { Dump-Diagnostics $install; throw 'Data not preserved' }
    if (Test-Path "$install/legacy-only.txt") { Dump-Diagnostics $install; throw 'Stale file legacy-only.txt was NOT cleaned up by payload-manifest' }
    $launchers = $null; $biz = $null
    for ($i = 0; $i -lt 15; $i++) {
        $launchers = @(Get-Process StarCodeDevUpdater -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.Equals("$install\StarCodeDevUpdater.exe", [StringComparison]::OrdinalIgnoreCase) })
        $biz = @(Get-Process FixtureApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.Equals("$install\FixtureApp.exe", [StringComparison]::OrdinalIgnoreCase) })
        if ($launchers.Count -ge 1 -and $biz.Count -ge 1) { break }
        Start-Sleep -Seconds 2
    }
    if ($launchers.Count -lt 1 -or $biz.Count -lt 1) { Dump-Diagnostics $install; throw "Restarted processes not running after upgrade: launchers=$($launchers.Count) biz=$($biz.Count)" }
    $logPos = Get-Content "$env:LOCALAPPDATA/StarCodeDev/fixture/updater.log" -Raw
    if ($logPos -notmatch '安装完成，启动新版本') { throw 'Install completion marker missing in log' }
    Write-Host 'UPGRADE PASS: 0.0.1 -> 0.0.2 auto closed, installed silently, restarted launcher+biz, data preserved.'
} finally {
    Stop-FixtureProcesses $install
    Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
}
# ---- 5. 固定频道（同仓双变体） + CLI 透传（launch_on_start=false）冒烟 ----
$variantOut = Join-Path $TestRoot 'out-variant'
$variantPayload = Join-Path $TestRoot 'payload-variant'
New-Item -ItemType Directory -Force -Path $variantPayload | Out-Null
Copy-Item (Join-Path $env:RUNNER_TEMP 'v2/FixtureApp.exe') (Join-Path $variantPayload 'FixtureApp.exe') -Force
& (Join-Path $PSScriptRoot 'release-package.ps1') -ToolId 'fixture-browser' -ToolName '中文变体 Fixture' -Version '0.0.2' -Repository 'fixture/repo' -Executable 'FixtureApp.exe' -PayloadDir $variantPayload -PublicKey $env:FIXTURE_PUBLIC_KEY -PrivateKey $env:FIXTURE_PRIVATE_KEY -OutputDir $variantOut -AssetPrefix 'fixture-browser' -ReleaseTag 'fixture-browser-channel'
Assert-LastExit 'variant package'
$vm = Get-Content "$variantOut/update.json" -Raw | ConvertFrom-Json
if ($vm.tag -ne 'fixture-browser-channel' -or $vm.tool_id -ne 'fixture-browser') { throw "Variant manifest mismatch: tag=$($vm.tag) tool_id=$($vm.tool_id)" }

$cliInstall = Join-Path $TestRoot 'cli-installed'
# 用 launch_on_start=false 装一份 fixture，验证 CLI 参数透传与退出码
$cliSrc = Join-Path $TestRoot 'payload-cli'
New-Item -ItemType Directory -Force -Path $cliSrc | Out-Null
Copy-Item (Join-Path $env:RUNNER_TEMP 'v2/FixtureApp.exe') (Join-Path $cliSrc 'FixtureApp.exe') -Force
$cliOut = Join-Path $TestRoot 'out-cli'
& (Join-Path $PSScriptRoot 'release-package.ps1') -ToolId 'fixture-cli' -ToolName 'CLI Fixture' -Version '0.0.2' -Repository 'fixture/repo' -Executable 'FixtureApp.exe' -PayloadDir $cliSrc -PublicKey $env:FIXTURE_PUBLIC_KEY -PrivateKey $env:FIXTURE_PRIVATE_KEY -OutputDir $cliOut -AssetPrefix 'fixture-cli' -LaunchOnStart $false
Assert-LastExit 'cli package'
$s = Start-Process (Join-Path $cliOut 'fixture-cli-0.0.2-setup.exe') -ArgumentList "/S","/D=$cliInstall" -Wait -PassThru -WindowStyle Hidden
if ($s.ExitCode -ne 0) { throw "cli install failed: $($s.ExitCode)" }
Start-Sleep -Seconds 1
# 直接运行 StarCodeDevUpdater.exe 并传业务参数：若透传生效，FixtureApp 会启动并在安装目录写 running-version.txt，然后 15 秒后被关闭。
$proc = Start-Process "$cliInstall/StarCodeDevUpdater.exe" -ArgumentList '--pass-through-test' -PassThru
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt 12 -and -not (Test-Path "$cliInstall/running-version.txt")) { Start-Sleep -Milliseconds 300 }
if (-not (Test-Path "$cliInstall/running-version.txt")) { throw 'ForwardCli did not launch business exe with arguments' }
Stop-FixtureProcesses $cliInstall
Write-Host 'VARIANT TAG and CLI PASS-THROUGH PASS.'

Write-Host 'ALL PACKAGE AND UPGRADE CHECKS PASSED.'
