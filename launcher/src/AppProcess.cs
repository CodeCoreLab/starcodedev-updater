using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace StarCodeDev;

public sealed class AppProcess : IDisposable
{
    private IntPtr job;
    private Process? child;
    private readonly ToolConfig cfg;
    private readonly string installDir;

    public AppProcess(ToolConfig cfg, string installDir)
    {
        this.cfg = cfg;
        this.installDir = Path.GetFullPath(installDir);
        job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            Log.Write($"创建 Job Object 失败（Win32 {Marshal.GetLastWin32Error()}），降级为按安装目录进程名单收尾。");
            return;
        }
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = 0x2000 }
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, 9, ptr, (uint)size))
                Log.Write($"配置 Job Object 失败（Win32 {Marshal.GetLastWin32Error()}），降级为按安装目录进程名单收尾。");
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void Start()
    {
        if (child is { HasExited: false }) return;
        var exe = Path.Combine(installDir, cfg.Executable);
        if (!File.Exists(exe)) throw new FileNotFoundException($"找不到程序：{exe}");
        child = Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(' ', cfg.Arguments.Select(Quote)),
            WorkingDirectory = installDir,
            UseShellExecute = false,
            CreateNoWindow = true // 控制台型工具（prompt-forge 等）后台启动时不弹黑窗；GUI 程序此项忽略
        }) ?? throw new InvalidOperationException("程序未能启动。");
        if (job != IntPtr.Zero && !AssignProcessToJobObject(job, child.Handle))
            Log.Write($"进程组登记失败（Win32 {Marshal.GetLastWin32Error()}），退出时将按安装目录内路径收尾。");
    }

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.All(c => !char.IsWhiteSpace(c) && c != '"')) return arg;
        // 按 Windows 命令行解析规则转义：仅引号前的反斜杠需要加倍，末尾反斜杠需加倍以配合闭合引号。
        var sb = new StringBuilder();
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(c);
            }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private bool IsUnderInstallDir(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return false;
            return Path.GetFullPath(path).StartsWith(installDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public void Close()
    {
        var names = cfg.Processes.Append(cfg.Executable)
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!names.Contains(process.ProcessName)) { process.Dispose(); continue; }
                // 只关闭安装目录内的进程，绝不误伤用户从其他目录运行的同名程序。
                var isChild = child != null && child.Id == process.Id;
                if (!isChild && !IsUnderInstallDir(process)) { process.Dispose(); continue; }
                targets.Add(process);
            }
            catch
            {
                process.Dispose();
            }
        }
        // 1) 先并发发 WM_CLOSE（允许应用正常清理数据）
        foreach (var p in targets)
        {
            try { p.CloseMainWindow(); } catch { }
        }
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline && targets.Any(p => { try { return !p.HasExited; } catch { return false; } }))
        {
            Thread.Sleep(150);
        }
        // 2) 对「关闭最小化到托盘」（prevent_close）的残留进程做强杀兜底（含整棵子进程树）
        foreach (var p in targets)
        {
            try
            {
                if (!p.HasExited)
                {
                    Log.Write($"进程 {p.ProcessName} (PID {p.Id}) 未响应关闭请求（可能常驻托盘），强制结束。");
                    p.Kill(true);
                    p.WaitForExit(5000);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Log.Write($"进程收尾异常：{e.Message}");
            }
            finally { p.Dispose(); }
        }
        try { if (job != IntPtr.Zero) TerminateJobObject(job, 0); } catch { }
        try { child?.WaitForExit(5000); } catch { }
    }

    public void Dispose()
    {
        try { child?.Dispose(); } catch { }
        if (job != IntPtr.Zero) CloseHandle(job);
        job = IntPtr.Zero;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int type, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
}
