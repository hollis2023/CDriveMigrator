using System.Diagnostics;
using System.Runtime.Versioning;
using CDriveMigrator.Core.Migration;

namespace CDriveMigrator.Core.Platform;

/// <summary>占用检测的 Windows 数据源：进程枚举、独占试开、Restart Manager（带超时、不泄漏会话）。</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProcessOccupancySource : IProcessOccupancySource
{
    public IReadOnlyList<ProcessSnapshot> GetProcesses()
    {
        var list = new List<ProcessSnapshot>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try { list.Add(new ProcessSnapshot(p.Id, p.ProcessName)); }
                catch (InvalidOperationException) { /* 已退出 */ }
            }
        }
        return list;
    }

    public string? GetImagePath(int pid)
    {
        try { return NativeMethods.GetProcessImagePath(pid); }
        catch { return null; }
    }

    public IEnumerable<CandidateFile> EnumerateFiles(string directory)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var root = Path.GetFullPath(directory).TrimEnd('\\');
        if (!Directory.Exists(root)) yield break;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", opts))
        {
            FileAttributes attr;
            try { attr = f.Attributes; }
            catch { continue; }
            if (OccupancyFileFilter.ShouldSkip(attr)) continue;
            DateTime write;
            try { write = f.LastWriteTimeUtc; }
            catch { write = DateTime.MinValue; }
            var rel = f.FullName.Length > root.Length + 1 ? f.FullName[(root.Length + 1)..] : f.Name;
            yield return new CandidateFile(f.FullName, rel, write, attr);
        }
    }

    public bool IsExclusivelyLocked(string path)
    {
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.None,
                bufferSize: 1, OccupancyFileFilter.OpenNoRecall);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
        catch { return false; }
    }

    public RestartManagerResult QueryRestartManager(IReadOnlyList<string> files, TimeSpan timeout, CancellationToken ct)
    {
        var list = NativeMethods.GetLockingProcesses(files, timeout, out var timedOut, ct);
        var procs = list.Select(t => new LockingProcess(t.Pid, t.Name, t.Type == NativeMethods.RM_APP_TYPE.RmService)).ToList();
        return new RestartManagerResult(procs, timedOut);
    }
}
