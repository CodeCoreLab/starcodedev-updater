using System.Diagnostics;
using System.Runtime.InteropServices;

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
        this.installDir = installDir;
        job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new SystemException("无法创建进程组。");
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = 0x2000 }
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, 9, ptr, (uint)size)) throw new SystemException("无法配置进程组。");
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
            UseShellExecute = true
        }) ?? throw new InvalidOperationException("程序未能启动。");
        if (!AssignProcessToJobObject(job, child.Handle))
            Log.Write($"进程组登记失败（Win32 {Marshal.GetLastWin32Error()}），退出时将按进程名收尾。");
    }

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.All(c => !char.IsWhiteSpace(c) && c != '"')) return arg;
        return '"' + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + '"';
    }

    public void Close()
    {
        var names = cfg.Processes.Append(cfg.Executable).Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!names.Contains(process.ProcessName)) continue;
                if (!process.CloseMainWindow() && child?.Id == process.Id) process.Kill(true);
                if (!process.WaitForExit(5000) && (child?.Id == process.Id || cfg.Processes.Contains(process.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase)))
                    process.Kill(true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Log.Write($"进程 {process.ProcessName} 退出失败：{e.Message}");
            }
            finally { process.Dispose(); }
        }
        try { TerminateJobObject(job, 0); } catch { }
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
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags, MinimumWorkingSetSize, MaximumWorkingSetSize, ActiveProcessLimit;
        public IntPtr Affinity, PriorityClass, SchedulingClass;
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
