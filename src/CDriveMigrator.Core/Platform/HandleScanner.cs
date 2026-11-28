using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Platform;

/// <summary>
/// 深度查找占用：与「资源监视器」和 Sysinternals Handle 相同的公开做法——
/// 用 NtQuerySystemInformation(SystemExtendedHandleInformation) 枚举句柄，
/// DuplicateHandle 到本进程后查询类型与名称，再把 \Device\HarddiskVolumeN 经 QueryDosDevice 转成盘符路径。
/// 只读查询：不关闭其他进程中的句柄、不做注入、不加载驱动。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HandleScanner : IHandleOccupancyScanner
{
    private readonly ILog _log;

    public HandleScanner(ILog? log = null) => _log = log ?? NullLog.Instance;

    private const int SystemExtendedHandleInformation = 0x40;
    private const int ObjectNameInformation = 1;
    private const int ObjectTypeInformation = 2;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint ProcessDupHandle = 0x0040;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint FileTypeDisk = 0x0001;
    private const uint VolumeNameNt = 0x2;
    private const uint VolumeNameDos = 0x0;
    private const int PerHandleNameTimeoutMs = 200;
    private const int MaxTableBytes = 512 * 1024 * 1024;

    public HandleScanResult FindOccupants(string directory, TimeSpan budget, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("深度查找占用仅在 Windows 上可用。");
        if (string.IsNullOrWhiteSpace(directory)) return HandleScanResult.Empty;

        var deadline = DateTime.UtcNow + (budget <= TimeSpan.Zero ? TimeSpan.FromSeconds(15) : budget);
        var self = Environment.ProcessId;
        var map = QueryDosDeviceMap();
        var acc = new Dictionary<int, Acc>();
        var processHandles = new Dictionary<int, IntPtr>();
        var openFailed = new HashSet<int>();
        var openFailedNames = new List<string>();
        var typeIndexIsFile = new Dictionary<int, bool>();
        int fileHandlesConsidered = 0;
        int systemHandlesEnumerated = 0;
        bool tableUnavailable = false;

        byte[]? table = null;
        try
        {
            table = QueryHandleTable(deadline, ct);
            if (table is null) return new HandleScanResult { TableUnavailable = true };

            int ptr = IntPtr.Size;
            long numberOfHandles = ReadNativeUIntPtr(table, 0);
            systemHandlesEnumerated = numberOfHandles > int.MaxValue ? int.MaxValue : (int)Math.Max(0, numberOfHandles);
            if (numberOfHandles <= 0) return new HandleScanResult { SystemHandlesEnumerated = systemHandlesEnumerated };
            int entrySize = ptr * 3 + 4 + 2 + 2 + 4 + 4;
            int offset = ptr * 2;
            int max = (int)Math.Min(numberOfHandles, (table.Length - offset) / entrySize);

            for (int i = 0; i < max; i++, offset += entrySize)
            {
                if (ct.IsCancellationRequested) break;
                if (DateTime.UtcNow >= deadline) break;

                long pid64 = ReadNativeUIntPtr(table, offset + ptr);
                if (pid64 <= 0 || pid64 > int.MaxValue) continue;
                int pid = (int)pid64;
                if (pid == self) continue;
                if (openFailed.Contains(pid)) continue;

                // 不再按 GrantedAccess（如 0x0012019F）直接跳过：这些掩码常见于普通磁盘文件
                //（例如 SYSTEM 服务打开的 SQLite *.db/-wal/-shm）。过早跳过会漏掉映像不在源目录下的
                // 占用者（如 AndrowsSvr）。先 DuplicateHandle，确认类型为 File 且 GetFileType 为磁盘后再
                // 做带超时的名称查询；管道等对象不会走到 NtQueryObject。
                int typeIndex = BitConverter.ToUInt16(table, offset + ptr * 3 + 6);
                if (typeIndexIsFile.TryGetValue(typeIndex, out var knownFile) && !knownFile)
                    continue;

                long handleValue = ReadNativeUIntPtr(table, offset + ptr * 2);
                var hSrc = OpenProcessCached(pid, processHandles, openFailed, openFailedNames);
                if (hSrc == IntPtr.Zero) continue;

                if (!DuplicateHandle(hSrc, new IntPtr(unchecked((long)(ulong)handleValue)), GetCurrentProcess(),
                        out var dup, 0, false, DuplicateSameAccess) || dup == IntPtr.Zero)
                    continue;

                var closeOnThisThread = true;
                try
                {
                    if (typeIndexIsFile.TryGetValue(typeIndex, out var isFileCached))
                    {
                        if (!isFileCached) continue;
                    }
                    else
                    {
                        var typeName = QueryObjectTypeName(dup);
                        isFileCached = string.Equals(typeName, "File", StringComparison.Ordinal);
                        typeIndexIsFile[typeIndex] = isFileCached;
                        if (!isFileCached) continue;
                    }

                    if (GetFileType(dup) != FileTypeDisk) continue;
                    fileHandlesConsidered++;

                    var named = QueryNameWithTimeout(dup, PerHandleNameTimeoutMs, out var timedOut);
                    if (timedOut) closeOnThisThread = false;
                    if (string.IsNullOrEmpty(named)) continue;

                    if (!HandlePathMapper.MatchesDirectory(named, directory, map)) continue;
                    var dos = HandlePathMapper.ToDosPath(named, map) ?? named;

                    if (!acc.TryGetValue(pid, out var a))
                    {
                        a = new Acc { Pid = pid, Name = ProcessNameOf(pid), Image = SafeImagePath(pid), Sample = dos, Count = 0 };
                        acc[pid] = a;
                    }
                    a.Count++;
                    if (string.IsNullOrEmpty(a.Sample)) a.Sample = dos;
                }
                finally
                {
                    if (closeOnThisThread && dup != IntPtr.Zero)
                        CloseHandle(dup);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("深度查找占用过程出错：" + ex.Message);
        }
        finally
        {
            foreach (var h in processHandles.Values)
            {
                if (h != IntPtr.Zero) CloseHandle(h);
            }
        }

        var occupants = acc.Values
            .Select(a => new HandleOccupant(a.Pid, a.Name, a.Image, a.Sample, a.Count))
            .OrderBy(o => o.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Pid)
            .ToList();
        return new HandleScanResult
        {
            Occupants = occupants,
            SystemHandlesEnumerated = systemHandlesEnumerated,
            FileHandlesConsidered = fileHandlesConsidered,
            OpenProcessFailedCount = openFailed.Count,
            OpenProcessFailedNames = openFailedNames.Take(10).ToList(),
            TableUnavailable = tableUnavailable,
        };
    }

    private sealed class Acc
    {
        public int Pid;
        public string Name = "";
        public string? Image;
        public string Sample = "";
        public int Count;
    }


    private static IntPtr OpenProcessCached(int pid, Dictionary<int, IntPtr> cache, HashSet<int> failed, List<string> failedNames)
    {
        if (cache.TryGetValue(pid, out var h)) return h;
        h = OpenProcess(ProcessDupHandle | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            if (failed.Add(pid) && failedNames.Count < 10)
            {
                var name = ProcessNameOf(pid);
                failedNames.Add(string.IsNullOrEmpty(name) || name.StartsWith("pid-", StringComparison.Ordinal) ? $"PID {pid}" : name);
            }
            return IntPtr.Zero;
        }
        cache[pid] = h;
        return h;
    }

    private static string ProcessNameOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            var img = SafeImagePath(pid);
            return img is null ? $"pid-{pid}" : WinPath.GetName(img);
        }
    }

    private static string? SafeImagePath(int pid)
    {
        try { return NativeMethods.GetProcessImagePath(pid); }
        catch { return null; }
    }

    private byte[]? QueryHandleTable(DateTime deadline, CancellationToken ct)
    {
        int size = 1 << 20;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                _log.Warn("深度查找占用：在时限内未能读取系统句柄表。");
                return null;
            }
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                int status = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, size, out int ret);
                if (status >= 0)
                {
                    int used = ret > 0 && ret <= size ? ret : size;
                    var managed = new byte[used];
                    Marshal.Copy(buf, managed, 0, used);
                    return managed;
                }
                if (unchecked((uint)status) != StatusInfoLengthMismatch)
                {
                    _log.Warn($"深度查找占用：NtQuerySystemInformation 失败，状态 0x{unchecked((uint)status):X8}。");
                    return null;
                }
                int next = ret > size ? ret + 4096 : size * 2;
                if (next <= size) next = size + (size / 2) + 4096;
                if (next > MaxTableBytes)
                {
                    _log.Warn("深度查找占用：系统句柄表过大，已放弃。");
                    return null;
                }
                size = next;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    private static long ReadNativeUIntPtr(byte[] buf, int offset) =>
        IntPtr.Size == 8 ? BitConverter.ToInt64(buf, offset) : BitConverter.ToUInt32(buf, offset);

    private static string? QueryObjectTypeName(IntPtr handle)
    {
        const int cap = 1024;
        var buf = Marshal.AllocHGlobal(cap);
        try
        {
            int status = NtQueryObject(handle, ObjectTypeInformation, buf, cap, out _);
            if (status < 0) return null;
            return ReadUnicodeString(buf);
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>读取位于结构起始处的 UNICODE_STRING。</summary>
    private static string? ReadUnicodeString(IntPtr structPtr)
    {
        ushort length = unchecked((ushort)Marshal.ReadInt16(structPtr, 0));
        var buffer = Marshal.ReadIntPtr(structPtr, IntPtr.Size);
        if (buffer == IntPtr.Zero || length == 0) return null;
        return Marshal.PtrToStringUni(buffer, length / 2);
    }

    /// <summary>
    /// 在工作线程上查询磁盘文件名（先 GetFinalPathNameByHandle，失败再 NtQueryObject），超时则放弃该句柄，避免管道等对象上的阻塞。
    /// timedOut 为 true 时由工作线程负责 CloseHandle。
    /// </summary>
    private static string? QueryNameWithTimeout(IntPtr handle, int timeoutMs, out bool timedOut)
    {
        string? result = null;
        var flag = new TimedOutFlag();
        var thread = new Thread(() =>
        {
            try { result = QueryDiskFileName(handle); }
            catch { /* 单句柄失败忽略 */ }
            finally
            {
                if (flag.Value && handle != IntPtr.Zero)
                    CloseHandle(handle);
            }
        })
        {
            IsBackground = true,
            Name = "CDM-HandleNameQuery",
        };
        thread.Start();
        if (!thread.Join(timeoutMs))
        {
            flag.Value = true;
            timedOut = true;
            return null;
        }
        timedOut = false;
        return result;
    }

    private sealed class TimedOutFlag
    {
        public volatile bool Value;
    }

    private static string? QueryDiskFileName(IntPtr handle)
    {
        var nt = GetFinalPath(handle, VolumeNameNt);
        if (!string.IsNullOrEmpty(nt)) return nt;
        var dos = GetFinalPath(handle, VolumeNameDos);
        if (!string.IsNullOrEmpty(dos)) return dos;
        return QueryObjectName(handle);
    }

    private static string? GetFinalPath(IntPtr handle, uint flags)
    {
        var sb = new StringBuilder(1024);
        int n = GetFinalPathNameByHandle(handle, sb, sb.Capacity, flags);
        if (n <= 0) return null;
        if (n >= sb.Capacity)
        {
            sb = new StringBuilder(n + 2);
            n = GetFinalPathNameByHandle(handle, sb, sb.Capacity, flags);
            if (n <= 0 || n >= sb.Capacity) return null;
        }
        return sb.ToString();
    }

    private static string? QueryObjectName(IntPtr handle)
    {
        int cap = 2048;
        var buf = Marshal.AllocHGlobal(cap);
        try
        {
            int status = NtQueryObject(handle, ObjectNameInformation, buf, cap, out int ret);
            if (unchecked((uint)status) == StatusInfoLengthMismatch && ret > cap && ret < 64 * 1024)
            {
                Marshal.FreeHGlobal(buf);
                cap = ret + 8;
                buf = Marshal.AllocHGlobal(cap);
                status = NtQueryObject(handle, ObjectNameInformation, buf, cap, out _);
            }
            if (status < 0) return null;
            return ReadUnicodeString(buf);
        }
        catch { return null; }
        finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
    }

    /// <summary>枚举 A:–Z: 的 QueryDosDevice 结果，构建设备前缀表。</summary>
    internal static IReadOnlyList<(string Device, string DriveRoot)> QueryDosDeviceMap()
    {
        var entries = new List<(string Drive, string Device)>();
        var sb = new StringBuilder(1024);
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            var drive = letter + ":";
            sb.Clear();
            uint n = QueryDosDevice(drive, sb, sb.Capacity);
            if (n == 0) continue;
            var raw = sb.ToString();
            // 可能以双空字符分隔多个目标，取第一段
            var device = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrEmpty(device))
                entries.Add((drive, device));
        }
        return HandlePathMapper.BuildDevicePrefixMap(entries);
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryObject(IntPtr handle, int objectInformationClass, IntPtr objectInformation, int objectInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetFinalPathNameByHandle(IntPtr hFile, StringBuilder lpszFilePath, int cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);
}
