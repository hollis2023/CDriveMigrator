using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Platform;

/// <summary>
/// 删除备份目录树的 Windows 实现。重启后删除使用文档化的 MoveFileEx(path, NULL, MOVEFILE_DELAY_UNTIL_REBOOT)
/// （与安装程序替换被占用文件的机制相同，写入 PendingFileRenameOperations，需要管理员权限）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsDeleteFileSystem : IDeleteFileSystem
{
    private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;
    private const int ERROR_ACCESS_DENIED = 5, ERROR_SHARING_VIOLATION = 32, ERROR_LOCK_VIOLATION = 33, ERROR_DIR_NOT_EMPTY = 145;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "MoveFileExW")]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, uint dwFlags);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public IEnumerable<FsEntry> Enumerate(string directory) => RealDiffFileSystem.Instance.Enumerate(directory);

    public void ClearReadOnly(string path, bool isDirectory)
    {
        var attr = File.GetAttributes(path);
        var cleared = attr & ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden);
        if (cleared != attr) File.SetAttributes(path, cleared == 0 ? FileAttributes.Normal : cleared);
    }

    public void DeleteFile(string path) => File.Delete(path);

    public void DeleteDirectory(string path) => Directory.Delete(path, recursive: false);

    public bool ScheduleDeleteOnReboot(string path, out string? error)
    {
        var full = WinPath.Normalize(path);
        // 安全：只允许登记本工具备份目录内（含根）的路径
        if (!CdmBackup.IsInsideBackup(full))
        {
            error = "拒绝登记：不在 .cdm-backup- 备份目录内";
            return false;
        }
        if (MoveFileEx(full, null, MOVEFILE_DELAY_UNTIL_REBOOT)) { error = null; return true; }
        var code = Marshal.GetLastWin32Error();
        error = $"{new Win32Exception(code).Message}（错误 {code}）";
        return false;
    }

    public DeleteFailureKind Classify(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return DeleteFailureKind.AccessDenied;
        var code = ex.HResult & 0xFFFF;
        return code switch
        {
            ERROR_ACCESS_DENIED => DeleteFailureKind.AccessDenied,
            ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION => DeleteFailureKind.SharingViolation,
            // 目录非空且其中项刚被删（删除挂起），按占用处理
            ERROR_DIR_NOT_EMPTY => DeleteFailureKind.SharingViolation,
            _ => DeleteFailureKind.Other,
        };
    }
}

/// <summary>
/// 只读地查找占用文件的进程：Restart Manager（可发现以模块方式加载 DLL 的进程，如资源管理器的右键菜单扩展）
/// + 句柄表深度查找（<see cref="HandleScanner"/>）。不结束进程、不关闭句柄。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsLockedFileHolderFinder(IHandleOccupancyScanner? handles, ILog? log = null) : ILockedFileHolderFinder
{
    private readonly ILog _log = log ?? NullLog.Instance;

    public IReadOnlyList<LockHolder> FindHolders(string root, IReadOnlyList<string> lockedFiles, TimeSpan budget, CancellationToken ct = default)
    {
        var list = new List<LockHolder>();
        var sw = Stopwatch.StartNew();
        var files = lockedFiles.Where(File.Exists).Take(100).ToList();
        if (files.Count > 0)
        {
            try
            {
                var rm = NativeMethods.GetLockingProcesses(files, TimeSpan.FromSeconds(Math.Min(10, budget.TotalSeconds / 2)), out var timedOut, ct);
                if (timedOut) _log.Warn("Restart Manager 查询超时");
                foreach (var (pid, appName, _) in rm)
                {
                    string name;
                    try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
                    catch { name = appName; }
                    var held = files.Count == 1 ? files[0] : files.FirstOrDefault(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) ?? files[0];
                    var dll = files.Any(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                    list.Add(new LockHolder(pid, name, NativeMethods.GetProcessImagePath(pid), held, dll ? "已加载模块" : "句柄"));
                }
            }
            catch (Exception ex) { _log.Warn("Restart Manager 查询失败：" + ex.Message); }
        }

        var left = budget - sw.Elapsed;
        if (handles != null && left > TimeSpan.FromSeconds(2))
        {
            try
            {
                var hr = handles.FindOccupants(root, left, ct);
                foreach (var o in hr.Occupants.Where(o => list.All(l => l.Pid != o.Pid)))
                    list.Add(new LockHolder(o.Pid, o.ProcessName, o.ImagePath, o.SampleHandlePath, "句柄"));
            }
            catch (Exception ex) { _log.Warn("句柄深度查找失败：" + ex.Message); }
        }
        return list;
    }
}
