using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Winup.Core;

/// <summary>Tells which apps are open and using a candidate's files. Tests use a fake one.</summary>
public interface IAppProbe
{
    IReadOnlyList<string> OpenApps(Candidate candidate);
}

/// <summary>Running process names from the rule, plus (for apps found by layout) Windows' Restart Manager.</summary>
public sealed class WindowsAppProbe : IAppProbe
{
    public IReadOnlyList<string> OpenApps(Candidate c)
    {
        var open = new List<string>();
        bool needCommandLines = c.Rule.CommandLines.Count > 0;
        foreach (var name in c.Rule.Processes)
        {
            Process[] ps;
            try { ps = Process.GetProcessesByName(name); }
            catch { continue; }
            foreach (var p in ps)
            {
                var running = new RunningProcess(name, needCommandLines ? ProcessCommandLine.Read(p.Id) : null);
                if (!BusyProcesses.Find(c.Rule, [running]).Any()) continue;
                var friendly = FriendlyName(p) ?? name;
                if (!open.Contains(friendly, StringComparer.OrdinalIgnoreCase)) open.Add(friendly);
                break;
            }
            foreach (var p in ps) p.Dispose();
        }
        if (c.Rule.ProbeOpenFiles)
        {
            var sample = c.Targets.SelectMany(t => FileSystem.SampleFiles(t, 16)).Take(64).ToArray();
            foreach (var app in RestartManager.WhoHolds(sample))
                if (!open.Contains(app, StringComparer.OrdinalIgnoreCase)) open.Add(app);
        }
        return open;
    }

    /// <summary>"Steam" rather than "steamwebhelper": the product name from the exe, when Windows lets us read it.</summary>
    private static string? FriendlyName(Process p)
    {
        try
        {
            var name = p.MainModule?.FileVersionInfo.ProductName?.Trim();
            return string.IsNullOrEmpty(name) || name.Length > 40 ? null : name;
        }
        catch { return null; }
    }
}

/// <summary>Restart Manager: the Windows API installers use to find programs holding files open.</summary>
public static class RestartManager
{
    public static IReadOnlyList<string> WhoHolds(string[] files)
    {
        var result = new List<string>();
        if (files.Length == 0) return result;
        var key = new StringBuilder(64);
        if (RmStartSession(out uint h, 0, key) != 0) return result;
        try
        {
            if (RmRegisterResources(h, (uint)files.Length, files, 0, IntPtr.Zero, 0, null) != 0) return result;
            uint needed = 0, count = 0, reasons = 0;
            int r = RmGetList(h, out needed, ref count, null, ref reasons);
            if (r == 234 /* ERROR_MORE_DATA */ && needed > 0)
            {
                var info = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(h, out needed, ref count, info, ref reasons) == 0)
                {
                    int self = Environment.ProcessId;
                    for (int i = 0; i < count; i++)
                    {
                        if (info[i].Process.dwProcessId == self) continue;
                        var name = string.IsNullOrWhiteSpace(info[i].strAppName) ? $"PID {info[i].Process.dwProcessId}" : info[i].strAppName;
                        if (!result.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Add(name);
                    }
                }
            }
        }
        catch { }
        finally { RmEndSession(h); }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS { public int dwProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications, IntPtr rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);
}

/// <summary>The command line a process was started with, read with the least rights Windows offers.</summary>
public static class ProcessCommandLine
{
    /// <summary>Null when it cannot be read (another user's or an elevated process, or it has just ended).</summary>
    public static string? Read(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out int size);
            if (size <= 0 || size > 1 << 20) return null;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, size, out _) != 0) return null;
                // the buffer starts with a UNICODE_STRING that points into the buffer itself
                int length = (ushort)Marshal.ReadInt16(buf); // in bytes (USHORT)
                var text = Marshal.ReadIntPtr(buf, IntPtr.Size);
                return text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, length / 2);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr h, int infoClass, IntPtr info, int length, out int returnLength);
}
