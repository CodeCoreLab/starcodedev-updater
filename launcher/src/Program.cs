using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StarCodeDev;

internal static class Program
{
    private const string ConfigFileName = "update-config.json";
    private static NotifyIcon? tray;
    private static string installDir = "";
    private static ToolConfig cfg = new();
    private static readonly SemaphoreSlim checkLock = new(1, 1);
    private static bool updating;
    private static AppProcess? app;

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 4 && args[0] == "--apply" && int.TryParse(args[3], out var parentPid))
            return ApplyUpdate(args[1], args[2], parentPid);
        try
        {
            installDir = Path.GetFullPath(AppContext.BaseDirectory);
            cfg = JsonSerializer.Deserialize<ToolConfig>(File.ReadAllText(Path.Combine(installDir, ConfigFileName)))
                ?? throw new InvalidDataException("更新配置为空。");
            ValidateConfig(cfg);
            Log.Init(cfg.ToolId);
            // CLI 型工具（如 memkit）：带参数调用时原样透传给业务 exe，保持 stdio 与退出码语义。
            if (!cfg.LaunchOnStart && args.Length > 0)
                return ForwardCli(args);
            using var single = new Mutex(true, "Local\\StarCodeDev." + cfg.ToolId, out var created);
            if (!created) return 0;
            Log.Write($"启动 {cfg.ToolName} v{cfg.Version}（目录 {installDir}）");
            if (cfg.LaunchOnStart)
            {
                app = new AppProcess(cfg, installDir);
                app.Start();
            }
            tray = new NotifyIcon
            {
                Icon = Icon.ExtractAssociatedIcon(Path.Combine(installDir, cfg.Executable)) ?? SystemIcons.Application,
                Text = Truncate($"{cfg.ToolName} · v{cfg.Version}", 63),
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };
            if (cfg.LaunchOnStart)
                tray.ContextMenuStrip.Items.Add("打开工具", null, (_, _) => { try { app.Start(); } catch (Exception e) { ShowError(e); } });
            tray.ContextMenuStrip.Items.Add("检查更新", null, async (_, _) => await CheckAndUpdate());
            tray.ContextMenuStrip.Items.Add("更新日志", null, (_, _) => OpenLog());
            tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            tray.ContextMenuStrip.Items.Add("退出工具", null, (_, _) => { app?.Close(); tray.Visible = false; Application.Exit(); });
            if (cfg.LaunchOnStart)
                tray.DoubleClick += (_, _) => { try { app!.Start(); } catch (Exception e) { ShowError(e); } };
            var intervalSeconds = cfg.UpdateSeconds;
            var overrideSeconds = Environment.GetEnvironmentVariable("STARCODEDEV_UPDATE_SECONDS");
            if (int.TryParse(overrideSeconds, out var customSeconds) && customSeconds >= 2)
                intervalSeconds = customSeconds;
            else
                intervalSeconds = Math.Max(60, intervalSeconds);
            var timer = new System.Windows.Forms.Timer { Interval = intervalSeconds * 1000 };
            timer.Tick += async (_, _) => await CheckAndUpdate();
            timer.Start();
            // 启动即检查更新（在消息循环启动前发起异步调用，续体回到 WinForms UI 上下文）。
            _ = CheckAndUpdate();
            Application.Run();
            return 0;
        }
        catch (Exception e)
        {
            try { Log.Write("启动失败：" + e); } catch { }
            if (Environment.GetEnvironmentVariable("STARCODEDEV_NO_UI") != "1")
                MessageBox.Show(e.Message, "工具启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally { tray?.Dispose(); app?.Dispose(); }
    }

    private static void ValidateConfig(ToolConfig c)
    {
        if (string.IsNullOrWhiteSpace(c.ToolId) || !Regex.IsMatch(c.ToolId, @"^[A-Za-z0-9_.-]+$") ||
            string.IsNullOrWhiteSpace(c.ToolName) ||
            string.IsNullOrWhiteSpace(c.Executable) || Path.IsPathRooted(c.Executable) ||
            c.Executable.Contains("..") || c.Executable.Contains('/') || c.Executable.Contains('\\') ||
            string.IsNullOrWhiteSpace(c.Repository) || c.Repository.Split('/').Length != 2 ||
            string.IsNullOrWhiteSpace(c.Version) || !Regex.IsMatch(c.Version, @"^\d+\.\d+\.\d+$") ||
            string.IsNullOrWhiteSpace(c.AssetPrefix) || !Regex.IsMatch(c.AssetPrefix, @"^[A-Za-z0-9_.-]+$") ||
            (!string.IsNullOrWhiteSpace(c.ReleaseTag) && !Regex.IsMatch(c.ReleaseTag, @"^[A-Za-z0-9_.-]+$")))
            throw new InvalidDataException("更新配置不完整或程序路径不合法。");
        if (Convert.FromBase64String(c.PublicKey).Length != 32)
            throw new InvalidDataException("更新公钥不合法。");
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    // CLI/MCP 透传：显式三向管道转发（WinExe 父进程不会把匿名管道句柄自动交给子进程），
    // 不向 stdout 写任何日志，保证 MCP JSON-RPC 字节流完整，退出码原样返回。
    private static int ForwardCli(string[] args)
    {
        var exe = Path.Combine(installDir, cfg.Executable);
        if (!File.Exists(exe))
        {
            Console.Error.WriteLine("找不到程序：" + exe);
            return 1;
        }
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = installDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("程序未能启动。");
        var tIn = Task.Run(async () =>
        {
            try
            {
                using var stdin = p.StandardInput;
                stdin.AutoFlush = true;
                using var src = Console.OpenStandardInput();
                await src.CopyToAsync(stdin.BaseStream);
            }
            catch { }
        });
        var tOut = Task.Run(async () =>
        {
            try
            {
                using var stdout = Console.OpenStandardOutput();
                await p.StandardOutput.BaseStream.CopyToAsync(stdout);
                await stdout.FlushAsync();
            }
            catch { }
        });
        var tErr = Task.Run(async () =>
        {
            try
            {
                using var stderr = Console.OpenStandardError();
                await p.StandardError.BaseStream.CopyToAsync(stderr);
                await stderr.FlushAsync();
            }
            catch { }
        });
        p.WaitForExit();
        try { Task.WaitAll(new[] { tOut, tErr }, TimeSpan.FromSeconds(5)); } catch { }
        return p.ExitCode;
    }

    private static async Task CheckAndUpdate()
    {
        if (updating || !await checkLock.WaitAsync(0)) return;
        try
        {
            updating = true;
            var client = new UpdateChecker();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var manifest = await client.LatestAsync(cfg, cts.Token);
            if (manifest == null)
            {
                Log.Write("当前无可用新版本。");
                return;
            }
            Log.Write($"发现新版本 v{manifest.Version}，开始静默下载。");
            var dir = Path.Combine(Path.GetTempPath(), "StarCodeDev", cfg.ToolId, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, manifest.Asset);
            await client.DownloadAsync(cfg, manifest, dest, cts.Token);
            Log.Write($"已下载并通过签名与哈希验证 v{manifest.Version}，提示后自动安装。");
            Notify.Toast(cfg.ToolName, $"{cfg.ToolName} 将更新到 v{manifest.Version}", "更新包已下载并验证。即将关闭工具、安装并自动重新启动，无需确认。");
            try { tray?.ShowBalloonTip(5000, "更新已就绪", $"v{manifest.Version} 即将自动安装并重启。", ToolTipIcon.Info); } catch { }
            await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            ApplyVerified(dest);
        }
        catch (OperationCanceledException)
        {
            Log.Write("检查或下载更新超时，已取消本次更新。");
        }
        catch (Exception e)
        {
            Log.Write("检查或下载更新失败：" + e.Message);
        }
        finally { updating = false; checkLock.Release(); }
    }

    private static void ApplyVerified(string installer)
    {
        try
        {
            var parentPid = Environment.ProcessId;
            if (app != null) app.Close();
            else
            {
                // launch_on_start=false（如 MCP stdio 工具）：更新器不拉起业务进程，但升级覆盖前必须关掉安装目录内正在运行的业务 exe。
                using var cleaner = new AppProcess(cfg, installDir);
                cleaner.Close();
            }
            var helper = Path.Combine(Path.GetDirectoryName(installer)!, "StarCodeDevUpdater.exe");
            File.Copy(Environment.ProcessPath ?? Application.ExecutablePath, helper, true);
            var psi = new ProcessStartInfo
            {
                FileName = helper,
                WorkingDirectory = Path.GetDirectoryName(helper),
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--apply");
            psi.ArgumentList.Add(installer);
            psi.ArgumentList.Add(installDir);
            psi.ArgumentList.Add(parentPid.ToString());
            Process.Start(psi);
            if (tray != null) tray.Visible = false;
            Application.Exit();
        }
        catch (Exception e)
        {
            Log.Write("启动安装阶段失败：" + e);
            try { app?.Start(); } catch { }
            ShowError(e);
        }
    }

    private static int ApplyUpdate(string installer, string target, int parentPid)
    {
        target = Path.GetFullPath(target);
        // 安装前先从本地配置恢复日志归属（即使 target 被自定义路径安装，也写回同一 tool_id 日志）。
        string toolId = Path.GetFileName(target);
        try
        {
            var oldCfg = JsonSerializer.Deserialize<ToolConfig>(File.ReadAllText(Path.Combine(target, ConfigFileName)));
            if (oldCfg != null && !string.IsNullOrWhiteSpace(oldCfg.ToolId)) toolId = oldCfg.ToolId;
        }
        catch { }
        Log.Init(toolId);
        try
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                if (!parent.HasExited && !parent.WaitForExit(60000))
                    throw new TimeoutException("等待旧更新器进程退出超时。");
            }
            catch (ArgumentException) { /* 父进程已退出 */ }
            WaitForFileUnlocked(Path.Combine(target, "StarCodeDevUpdater.exe"));
            if (target.Contains('"') || target.Contains('\r') || target.Contains('\n'))
                throw new InvalidOperationException("安装目录路径包含非法字符。");
            Log.Write($"开始静默安装：{installer}");
            var psi = new ProcessStartInfo
            {
                FileName = installer,
                // NSIS 要求 /D= 为最后一项且不能带引号；ArgumentList 会给含空格路径自动加引号，故用原始命令行。
                Arguments = "/S /D=" + target,
                WorkingDirectory = target,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("安装程序未启动。");
            if (!p.WaitForExit(30 * 60 * 1000))
            {
                try { p.Kill(true); } catch { }
                throw new TimeoutException("安装程序超过 30 分钟未结束。");
            }
            if (p.ExitCode != 0) throw new InvalidOperationException($"安装失败，退出码 {p.ExitCode}。");
            Log.Write("安装完成，启动新版本。");
            StartLauncher(target);
            return 0;
        }
        catch (Exception e)
        {
            Log.Write("安装失败，尝试恢复原版本：" + e);
            try { StartLauncher(target); } catch (Exception restartErr) { Log.Write("恢复原版本失败：" + restartErr.Message); }
            Notify.Toast(toolId, "更新失败", e.Message + "（已尝试重启原版本，详情见更新日志）");
            return 1;
        }
    }

    private static void StartLauncher(string target)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(target, "StarCodeDevUpdater.exe"),
            WorkingDirectory = target,
            UseShellExecute = false
        });
    }

    private static void WaitForFileUnlocked(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(150);
            }
        }
        throw new IOException("旧更新器文件仍被占用，无法安全覆盖。");
    }

    private static void OpenLog()
    {
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarCodeDev", cfg.ToolId, "updater.log");
        Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + log + "\"") { UseShellExecute = true });
    }

    private static void ShowError(Exception e)
    {
        Log.Write("错误：" + e.Message);
        if (Environment.GetEnvironmentVariable("STARCODEDEV_NO_UI") != "1")
            MessageBox.Show(e.Message, cfg.ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
