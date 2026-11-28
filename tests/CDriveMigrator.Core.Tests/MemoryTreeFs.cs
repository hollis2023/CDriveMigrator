using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Tests;

/// <summary>内存目录树（Windows 风格路径），同时实现只读对比与删除两个抽象。可与 FakeMigrationOperations 共享 Dirs/Files。</summary>
internal sealed class MemoryTreeFs : IDiffFileSystem, IDeleteFileSystem
{
    private static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;
    public HashSet<string> Dirs { get; }
    public Dictionary<string, long> Files { get; }
    public HashSet<string> Reparse { get; } = new(Cmp);
    /// <summary>永久锁定（删除时抛出）的路径及原因。</summary>
    public Dictionary<string, DeleteFailureKind> Locked { get; } = new(Cmp);
    /// <summary>只读：删除失败一次，ClearReadOnly 后可删。</summary>
    public HashSet<string> ReadOnly { get; } = new(Cmp);
    /// <summary>前 N 次删除该文件时共享冲突，之后成功（模拟短暂占用）。</summary>
    public Dictionary<string, int> TransientLocks { get; } = new(Cmp);
    public HashSet<string> Unreadable { get; } = new(Cmp);
    public List<string> Scheduled { get; } = new();
    public bool ScheduleFails { get; set; }
    public int DeleteAttempts { get; private set; }
    /// <summary>每次 Enumerate 时调用（用于模拟时钟推进/取消）。</summary>
    public Action? OnEnumerate { get; set; }

    public MemoryTreeFs() : this(new HashSet<string>(Cmp), new Dictionary<string, long>(Cmp)) { }
    public MemoryTreeFs(HashSet<string> dirs, Dictionary<string, long> files) { Dirs = dirs; Files = files; }

    private static string N(string p) => WinPath.Normalize(p);

    public MemoryTreeFs Add(string root, params (string Rel, long Len)[] files)
    {
        Dirs.Add(N(root));
        foreach (var (rel, len) in files)
        {
            var full = N(WinPath.Combine(root, rel));
            Files[full] = len;
            var parent = full;
            while (true)
            {
                var i = parent.LastIndexOf('\\');
                if (i <= 2) break;
                parent = parent[..i];
                if (!WinPath.IsSameOrUnder(parent, root)) break;
                Dirs.Add(parent);
            }
        }
        return this;
    }

    public MemoryTreeFs AddDir(string path) { Dirs.Add(N(path)); return this; }

    public bool DirectoryExists(string path) => Dirs.Contains(N(path));

    private static bool IsChild(string parent, string candidate)
    {
        if (!candidate.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        return candidate.IndexOf('\\', parent.Length + 1) < 0;
    }

    public IEnumerable<FsEntry> Enumerate(string directory)
    {
        OnEnumerate?.Invoke();
        var d = N(directory);
        if (Unreadable.Contains(d)) throw new UnauthorizedAccessException("拒绝访问 " + d);
        if (!Dirs.Contains(d)) throw new DirectoryNotFoundException(d);
        var list = new List<FsEntry>();
        foreach (var sub in Dirs.Where(x => IsChild(d, x)).OrderBy(x => x, Cmp))
            list.Add(new FsEntry(sub[(sub.LastIndexOf('\\') + 1)..], sub, true, Reparse.Contains(sub), 0));
        foreach (var (f, len) in Files.Where(x => IsChild(d, x.Key)).OrderBy(x => x.Key, Cmp))
            list.Add(new FsEntry(f[(f.LastIndexOf('\\') + 1)..], f, false, Reparse.Contains(f), len));
        return list;
    }

    public void ClearReadOnly(string path, bool isDirectory) => ReadOnly.Remove(N(path));

    private void Check(string p)
    {
        DeleteAttempts++;
        if (Locked.TryGetValue(p, out var kind))
            throw kind == DeleteFailureKind.AccessDenied
                ? new UnauthorizedAccessException($"Access to the path '{p}' is denied.")
                : kind == DeleteFailureKind.SharingViolation ? new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020))
                : new IOException("其他错误", unchecked((int)0x8007006F));
        if (ReadOnly.Contains(p)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
        if (TransientLocks.TryGetValue(p, out var n) && n > 0)
        {
            TransientLocks[p] = n - 1;
            throw new IOException("being used by another process", unchecked((int)0x80070020));
        }
    }

    public void DeleteFile(string path)
    {
        var p = N(path);
        Check(p);
        Files.Remove(p);
        Reparse.Remove(p);
    }

    public void DeleteDirectory(string path)
    {
        var p = N(path);
        Check(p);
        if (!Reparse.Contains(p) && (Dirs.Any(x => IsChild(p, x)) || Files.Keys.Any(x => IsChild(p, x))))
            throw new IOException("The directory is not empty.", unchecked((int)0x80070091));
        Dirs.Remove(p);
        Reparse.Remove(p);
    }

    public bool ScheduleDeleteOnReboot(string path, out string? error)
    {
        if (ScheduleFails || !CdmBackup.IsInsideBackup(path)) { error = "拒绝访问（错误 5）"; return false; }
        Scheduled.Add(N(path));
        error = null;
        return true;
    }

    public DeleteFailureKind Classify(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return DeleteFailureKind.AccessDenied;
        return (ex.HResult & 0xFFFF) switch
        {
            5 => DeleteFailureKind.AccessDenied,
            32 or 33 or 145 => DeleteFailureKind.SharingViolation,
            _ => DeleteFailureKind.Other,
        };
    }
}
