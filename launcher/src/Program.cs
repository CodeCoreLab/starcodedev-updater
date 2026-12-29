using System.Diagnostics;
using System.Text.Json;

namespace StarCodeDev;

internal static class Program
{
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
        if (args.Length == 3 && args[0] == "--apply")
            return ApplyUpdate(args[1], args[2]);
        try
        {
            installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            cfg = JsonSerializer.Deserialize<ToolConfig>(File.ReadAllText(Path.Combine(installDir, "update.json")))
                ?? throw new InvalidDataException("更新配置为空。");
            ValidateConfig(cfg);
            Log.Init(cfg.ToolId);
            using var single = new Mutex(true, "Local\\StarCodeDev." + cfg.ToolId, out var created);
            if (!created) return 0;
            Log.Write($"启动 {cfg.ToolName} {cfg.Version}");
            app = new AppProcess(cfg, installDir);
            app.Start();
            tray = new NotifyIcon
            {
                Icon = Icon.ExtractAssociatedIcon(Path.Combine(installDir, cfg.Executable)) ?? SystemIcons.Application,
                Text = Truncate($"{cfg.ToolName} · v{cfg.Version}", 63),
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip()
            };
            tray.ContextMenuStrip.Items.Add("打开工具", null, (_, _) => { try { app.Start(); } catch (Exception e) { ShowError(e); } });
            tray.ContextMenuStrip.Items.Add("检查更新", null, async (_, _) => await CheckAndUpdate());
            tray.ContextMenuStrip.Items.Add("更新日志", null, (_, _) => OpenLog());
            tray.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            tray.ContextMenuStrip.Items.Add("退出工具", null, (_, _) => { app.Close(); tray.Visible = false; Application.Exit(); });
            tray.DoubleClick += (_, _) => { try { app.Start(); } catch (Exception e) { ShowError(e); } };
            var timer = new System.Windows.Forms.Timer { Interval = Math.Max(5, cfg.UpdateSeconds) * 1000 };
            timer.Tick += async (_, _) => await CheckAndUpdate();
            timer.Start();
            Application.Run();
            return 0;
        }
        catch (Exception e)
        {
            try { Log.Write("启动失败：" + e); } catch { }
            MessageBox.Show(e.Message, "工具启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally { tray?.Dispose(); app?.Dispose(); }
    }

    private static void ValidateConfig(ToolConfig c)
    {
        if (string.IsNullOrWhiteSpace(c.ToolId) || string.IsNullOrWhiteSpace(c.ToolName) ||
            string.IsNullOrWhiteSpace(c.Executable) || Path.IsPathRooted(c.Executable) ||
            c.Executable.Contains("..") || c.Executable.Contains('/') || c.Executable.Contains('\\') ||
            string.IsNullOrWhiteSpace(c.Repository) || c.Repository.Split('/').Length != 2 ||
            string.IsNullOrWhiteSpace(c.Version) || string.IsNullOrWhiteSpace(c.AssetPrefix))
            throw new InvalidDataException("更新配置不完整或程序路径不合法。");
        if (Convert.FromBase64String(c.PublicKey).Length != 32)
            throw new InvalidDataException("更新公钥不合法。");
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    private static async Task CheckAndUpdate()
    {
        if (updating || !await checkLock.WaitAsync(0)) return;
        try
        {
            updating = true;
            var client = new UpdateChecker();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var manifest = await client.LatestAsync(cfg, cts.Token);
            if (manifest == null)
            {
                Log.Write("已是最新版本。");
                return;
            }
            var dest = Path.Combine(Path.GetTempPath(), "StarCodeDev", cfg.ToolId, Guid.NewGuid().ToString("N"), manifest.Asset);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await client.DownloadAsync(manifest, dest, cts.Token);
            Log.Write($"已下载并验证 {manifest.Version}，提示后自动安装。");
            Notify.Toast(cfg.ToolName, $"{cfg.ToolName} 将更新到 v{manifest.Version}", "更新包已下载并验证。即将关闭工具、安装并自动重新启动，无需确认。");
            if (tray != null) tray.ShowBalloonTip(8000, "更新已就绪", $"v{manifest.Version} 即将自动安装并重启。", ToolTipIcon.Info);
            await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
            ApplyVerified(dest);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Write("检查或下载更新失败：" + e.Message);
        }
        finally { updating = false; checkLock.Release(); }
    }

    private static void ApplyVerified(string installer)
    {
        try
        {
            app?.Close();
            var helper = Path.Combine(Path.GetDirectoryName(installer)!, "StarCodeDevUpdater.exe");
            File.Copy(Process.GetCurrentProcess().MainModule?.FileName ?? Application.ExecutablePath, helper);
            Process.Start(new ProcessStartInfo { FileName = helper, Arguments = $"--apply {AppProcess.Quote(installer)} {AppProcess.Quote(installDir)}", WorkingDirectory = Path.GetDirectoryName(helper), UseShellExecute = false, CreateNoWindow = true });
            tray!.Visible = false;
            Application.Exit();
        }
        catch (Exception e)
        {
            Log.Write("启动安装失败：" + e);
            try { app?.Start(); } catch { }
            ShowError(e);
        }
    }

    private static int ApplyUpdate(string installer, string target)
    {
        try
        {
            Log.Init(Path.GetFileName(target));
            WaitForFile(Path.Combine(target, "StarCodeDevUpdater.exe"));
            var psi = new ProcessStartInfo
            {
                FileName = installer,
                Arguments = "/S /D=" + target,
                UseShellExecute = true,
                Verb = "open",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("安装程序未启动。");
            if (!p.WaitForExit(30 * 60 * 1000))
            {
                p.Kill(true);
                throw new TimeoutException("安装程序超过 30 分钟未结束。");
            }
            if (p.ExitCode != 0) throw new InvalidOperationException($"安装失败，退出码 {p.ExitCode}。");
            Process.Start(new ProcessStartInfo { FileName = Path.Combine(target, "StarCodeDevUpdater.exe"), WorkingDirectory = target, UseShellExecute = true });
            return 0;
        }
        catch (Exception e)
        {
            Log.Write("安装失败：" + e);
            try { Process.Start(new ProcessStartInfo { FileName = Path.Combine(target, "StarCodeDevUpdater.exe"), WorkingDirectory = target, UseShellExecute = true }); } catch { }
            MessageBox.Show(e.Message + "\n已尝试重启原版本。详情见更新日志。", "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void WaitForFile(string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    private static void OpenLog()
    {
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarCodeDev", cfg.ToolId, "updater.log");
        System.Diagnostics.Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + log + "\"") { UseShellExecute = true });
    }

    private static void ShowError(Exception e) => MessageBox.Show(e.Message, cfg.ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
