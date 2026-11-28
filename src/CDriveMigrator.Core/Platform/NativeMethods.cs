using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace CDriveMigrator.Core.Platform;

/// <summary>
/// 仅使用公开、文档化的 Win32 API：
/// - Restart Manager（rstrtmgr.dll）：查询哪些进程锁定了文件 —— 与 Windows Installer 使用的机制相同；
/// - QueryFullProcessImageName：以最低查询权限读取进程映像路径。
/// 不做任何进程注入、内存读写或钩子。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class NativeMethods
{
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder exeName, ref int size);

    public static string? GetProcessImagePath(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    // ---- Restart Manager ----
    public const int RmRebootReasonNone = 0;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;
    public const int ERROR_MORE_DATA = 234;

    [StructLayout(LayoutKind.Sequential)]
    public struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    public enum RM_APP_TYPE
    {
        RmUnknownApp = 0, RmMainWindow = 1, RmOtherWindow = 2, RmService = 3, RmExplorer = 4, RmConsole = 5, RmCritical = 1000,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)] public string strServiceShortName;
        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    public static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    public static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    public static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, [In] RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    public static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    /// <summary>
    /// 返回锁定给定文件的进程（pid, 名称, 类型）。
    /// 在工作线程上执行；超过 <paramref name="timeout"/> 时结束会话并返回（timedOut=true），避免 RmGetList 长时间阻塞。
    /// 会话只会结束一次，不会泄漏。
    /// </summary>
    public static List<(int Pid, string Name, RM_APP_TYPE Type)> GetLockingProcesses(
        IReadOnlyList<string> files, TimeSpan timeout, out bool timedOut, CancellationToken ct = default)
    {
        timedOut = false;
        var result = new List<(int, string, RM_APP_TYPE)>();
        if (files.Count == 0) return result;
        if (timeout <= TimeSpan.Zero) { timedOut = true; return result; }

        uint session = 0;
        // 0=未启动, 1=进行中, 2=已结束
        int sessionState = 0;
        Exception? error = null;
        List<(int, string, RM_APP_TYPE)>? workerResult = null;
        using var done = new ManualResetEventSlim(false);

        void EndSessionOnce()
        {
            if (Interlocked.CompareExchange(ref sessionState, 2, 1) == 1)
            {
                try { RmEndSession(session); } catch { /* 重复结束忽略 */ }
            }
        }

        var thread = new Thread(() =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                var key = new StringBuilder(32 + 1);
                if (RmStartSession(out var s, 0, key) != 0) return;
                session = s;
                if (Interlocked.CompareExchange(ref sessionState, 1, 0) != 0)
                {
                    // 等待方已超时并放弃，立刻结束刚创建的会话
                    try { RmEndSession(s); } catch { }
                    return;
                }
                foreach (var chunk in files.Chunk(500))
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref sessionState) != 1) return;
                    if (RmRegisterResources(session, (uint)chunk.Length, chunk, 0, null, 0, null) != 0)
                        return;
                }
                uint needed = 0, count = 0, reasons = RmRebootReasonNone;
                int rc = RmGetList(session, out needed, ref count, null, ref reasons);
                if (Volatile.Read(ref sessionState) != 1) return;
                if (rc == ERROR_MORE_DATA && needed > 0)
                {
                    var infos = new RM_PROCESS_INFO[needed];
                    count = needed;
                    rc = RmGetList(session, out needed, ref count, infos, ref reasons);
                    if (rc == 0 && Volatile.Read(ref sessionState) == 1)
                    {
                        var list = new List<(int, string, RM_APP_TYPE)>((int)count);
                        for (int i = 0; i < count; i++)
                            list.Add((infos[i].Process.dwProcessId, infos[i].strAppName, infos[i].ApplicationType));
                        workerResult = list;
                    }
                }
                else if (rc == 0)
                    workerResult = new List<(int, string, RM_APP_TYPE)>();
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                EndSessionOnce();
                try { done.Set(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "CDM-RestartManager",
        };

        thread.Start();
        var timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue);
        try
        {
            int wait = WaitHandle.WaitAny(
                ct.CanBeCanceled ? new[] { done.WaitHandle, ct.WaitHandle } : new[] { done.WaitHandle },
                timeoutMs);
            if (wait == WaitHandle.WaitTimeout)
            {
                timedOut = true;
                EndSessionOnce();
                return result;
            }
            if (wait == 1)
            {
                EndSessionOnce();
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException)
        {
            EndSessionOnce();
            throw;
        }

        if (error != null) throw error;
        return workerResult ?? result;
    }


    // ---- 服务 PID（EnumServicesStatusEx / SERVICE_STATUS_PROCESS）----
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const int SC_ENUM_PROCESS_INFO = 0;
    private const uint SERVICE_WIN32_SHARE_PROCESS = 0x00000020;
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_CONTINUE_PENDING = 0x00000005;
    private const uint SERVICE_PAUSE_PENDING = 0x00000006;
    private const uint SERVICE_PAUSED = 0x00000007;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode;
        public uint dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusEx(
        IntPtr hSCManager, int infoLevel, uint serviceType, uint serviceState,
        IntPtr services, uint bufSize, out uint bytesNeeded, out uint servicesReturned,
        ref uint resumeHandle, string? groupName);

    public readonly record struct ServicePidInfo(int Pid, string ServiceName, string DisplayName, string Status, bool IsSharedHost);

    /// <summary>
    /// 枚举 Win32 服务及其当前进程 PID（EnumServicesStatusEx + SC_ENUM_PROCESS_INFO）。
    /// 只读查询，不改服务状态。失败返回空列表。
    /// </summary>
    public static IReadOnlyList<ServicePidInfo> EnumerateWin32ServicesWithPid()
    {
        var list = new List<ServicePidInfo>();
        var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return list;
        IntPtr buf = IntPtr.Zero;
        try
        {
            uint needed = 0, returned = 0, resume = 0;
            EnumServicesStatusEx(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL,
                IntPtr.Zero, 0, out needed, out returned, ref resume, null);
            if (needed == 0) return list;
            buf = Marshal.AllocHGlobal((int)needed);
            resume = 0;
            if (!EnumServicesStatusEx(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL,
                    buf, needed, out needed, out returned, ref resume, null))
                return list;

            int size = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
            for (int i = 0; i < returned; i++)
            {
                var ess = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(buf + i * size);
                var pid = (int)ess.ServiceStatusProcess.dwProcessId;
                if (pid <= 0) continue;
                var name = Marshal.PtrToStringUni(ess.lpServiceName) ?? "";
                var display = Marshal.PtrToStringUni(ess.lpDisplayName) ?? name;
                var shared = (ess.ServiceStatusProcess.dwServiceType & SERVICE_WIN32_SHARE_PROCESS) != 0;
                list.Add(new ServicePidInfo(pid, name, display, StateName(ess.ServiceStatusProcess.dwCurrentState), shared));
            }
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            CloseServiceHandle(scm);
        }
        return list;
    }

    private static string StateName(uint state) => state switch
    {
        SERVICE_STOPPED => "Stopped",
        SERVICE_START_PENDING => "StartPending",
        SERVICE_STOP_PENDING => "StopPending",
        SERVICE_RUNNING => "Running",
        SERVICE_CONTINUE_PENDING => "ContinuePending",
        SERVICE_PAUSE_PENDING => "PausePending",
        SERVICE_PAUSED => "Paused",
        _ => "Unknown",
    };
}
