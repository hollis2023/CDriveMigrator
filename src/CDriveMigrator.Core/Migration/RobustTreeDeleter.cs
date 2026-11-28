using CDriveMigrator.Core.Logging;

namespace CDriveMigrator.Core.Migration;

/// <summary>删除失败的原因分类。</summary>
public enum DeleteFailureKind { AccessDenied, SharingViolation, Other }

/// <summary>删除目录树所需的底层操作。Windows 实现见 <c>Platform.WindowsDeleteFileSystem</c>，单测用内存实现。</summary>
public interface IDeleteFileSystem
{
    bool DirectoryExists(string path);
    IEnumerable<FsEntry> Enumerate(string directory);
    /// <summary>去掉只读/系统/隐藏中会阻止删除的只读属性（不改 ACL）。</summary>
    void ClearReadOnly(string path, bool isDirectory);
    void DeleteFile(string path);
    /// <summary>删除空目录或目录联接本身（非递归，不跟随联接）。</summary>
    void DeleteDirectory(string path);
    /// <summary>
    /// 登记重启后删除：MoveFileEx(path, NULL, MOVEFILE_DELAY_UNTIL_REBOOT)。需要管理员权限。
    /// 失败时返回 false 并给出 Win32 错误说明。
    /// </summary>
    bool ScheduleDeleteOnReboot(string path, out string? error);
    /// <summary>把异常归类为 拒绝访问 / 共享冲突 / 其他。</summary>
    DeleteFailureKind Classify(Exception ex);
}

public sealed record LockedEntry(string Path, DeleteFailureKind Kind, string Error, long Length);

public sealed record TreeDeleteResult
{
    public required string Root { get; init; }
    /// <summary>根目录已不存在（全部删除完成）。</summary>
    public bool Deleted { get; init; }
    public long FreedBytes { get; init; }
    public long FilesDeleted { get; init; }
    /// <summary>重试后仍因拒绝访问/共享冲突删不掉的文件。</summary>
    public IReadOnlyList<LockedEntry> LockedFiles { get; init; } = Array.Empty<LockedEntry>();
    /// <summary>因其他原因删不掉的条目（不会登记重启删除）。</summary>
    public IReadOnlyList<LockedEntry> OtherFailures { get; init; } = Array.Empty<LockedEntry>();
    /// <summary>已成功登记"重启后删除"的路径（文件在前，目录按由深到浅，最后是根）。</summary>
    public IReadOnlyList<string> PendingReboot { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ScheduleFailures { get; init; } = Array.Empty<string>();
    /// <summary>因含有删不掉的内容而保留的目录（后序：由深到浅，最后是根）。</summary>
    public IReadOnlyList<string> BlockedDirectories { get; init; } = Array.Empty<string>();
    public long PendingRebootBytes { get; init; }

    public bool PendingRebootComplete =>
        !Deleted && LockedFiles.Count > 0 && OtherFailures.Count == 0 && ScheduleFailures.Count == 0 && PendingReboot.Count > 0;
}

/// <summary>
/// 删除备份目录树：尽量删掉所有能删的内容（去只读、短暂重试）；
/// 对于仍因拒绝访问/共享冲突删不掉的文件（如被 explorer.exe 作为右键菜单扩展加载的 DLL），
/// 可选地用 Windows 标准的 MOVEFILE_DELAY_UNTIL_REBOOT 登记重启后删除，再登记其变空的父目录（由深到浅，最后是根）。
/// 不关闭其他进程的句柄、不结束任何进程、不使用驱动。
/// </summary>
public sealed class RobustTreeDeleter(IDeleteFileSystem fs, ILog? log = null, int retries = 3, int retryDelayMs = 300, Action<int>? sleep = null)
{
    private readonly ILog _log = log ?? NullLog.Instance;
    private readonly Action<int> _sleep = sleep ?? (ms => { if (ms > 0) Thread.Sleep(ms); });

    public TreeDeleteResult Delete(string root, bool scheduleOnReboot, CancellationToken ct = default)
    {
        if (!fs.DirectoryExists(root)) return new TreeDeleteResult { Root = root, Deleted = true };

        var locked = new List<LockedEntry>();
        var other = new List<LockedEntry>();
        var blockedDirs = new List<string>(); // 后序：由深到浅，最后是根
        long freed = 0, files = 0;

        // 返回该目录是否已被删除
        bool DeleteDir(string dir)
        {
            ct.ThrowIfCancellationRequested();
            List<FsEntry> children;
            try { children = fs.Enumerate(dir).ToList(); }
            catch (Exception ex)
            {
                other.Add(new LockedEntry(dir, fs.Classify(ex), ex.Message, 0));
                return false;
            }

            var allGone = true;
            foreach (var e in children)
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsReparsePoint)
                {
                    // 内部联接/符号链接：只删链接本身，不跟随
                    if (!TryWithRetry(() => { if (e.IsDirectory) fs.DeleteDirectory(e.FullPath); else fs.DeleteFile(e.FullPath); }, e, out var f))
                    {
                        allGone = false;
                        (f!.Kind == DeleteFailureKind.Other ? other : locked).Add(f);
                    }
                    continue;
                }
                if (e.IsDirectory)
                {
                    if (!DeleteDir(e.FullPath)) allGone = false;
                    continue;
                }
                if (TryWithRetry(() => fs.DeleteFile(e.FullPath), e, out var fail))
                {
                    freed += e.Length;
                    files++;
                }
                else
                {
                    allGone = false;
                    (fail!.Kind == DeleteFailureKind.Other ? other : locked).Add(fail);
                }
            }

            if (!allGone)
            {
                blockedDirs.Add(dir);
                return false;
            }
            var de = new FsEntry(Path.GetFileName(dir), dir, true, false, 0);
            if (TryWithRetry(() => fs.DeleteDirectory(dir), de, out var df)) return true;
            // 目录本身删不掉（例如目录句柄被占用）：同样按锁定处理，重启后删除
            if (df!.Kind == DeleteFailureKind.Other) other.Add(df);
            else locked.Add(df);
            blockedDirs.Add(dir);
            return false;
        }

        var deleted = DeleteDir(root);
        if (deleted)
        {
            _log.Info($"已删除 {root}（{files} 个文件）");
            return new TreeDeleteResult { Root = root, Deleted = true, FreedBytes = freed, FilesDeleted = files };
        }

        var partial = new TreeDeleteResult
        {
            Root = root,
            Deleted = false,
            FreedBytes = freed,
            FilesDeleted = files,
            LockedFiles = locked,
            OtherFailures = other,
            BlockedDirectories = blockedDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
        return scheduleOnReboot ? ScheduleOnReboot(partial) : partial;
    }

    /// <summary>
    /// 对 <see cref="Delete"/> 剩下的被占用文件登记"重启后删除"：先文件，再其父目录（由深到浅），最后是根。
    /// 只有全部剩余项都是 拒绝访问/共享冲突 时才登记；有其他原因的失败则不登记（重启后也删不干净）。
    /// </summary>
    public TreeDeleteResult ScheduleOnReboot(TreeDeleteResult r)
    {
        if (r.Deleted || r.LockedFiles.Count == 0) return r;
        if (r.OtherFailures.Count > 0)
        {
            _log.Warn($"有 {r.OtherFailures.Count} 项因非占用原因删除失败，未登记重启删除：{r.OtherFailures[0].Path}：{r.OtherFailures[0].Error}");
            return r;
        }
        var pending = new List<string>();
        var schedFail = new List<string>();
        long pendingBytes = 0;
        var dirs = new HashSet<string>(r.BlockedDirectories, StringComparer.OrdinalIgnoreCase);
        foreach (var l in r.LockedFiles.Where(l => !dirs.Contains(l.Path)))
        {
            if (fs.ScheduleDeleteOnReboot(l.Path, out var err)) { pending.Add(l.Path); pendingBytes += l.Length; }
            else schedFail.Add($"{l.Path}：{err}");
        }
        foreach (var d in r.BlockedDirectories)
        {
            if (fs.ScheduleDeleteOnReboot(d, out var err)) pending.Add(d);
            else schedFail.Add($"{d}：{err}");
        }
        _log.Info($"已登记重启后删除 {pending.Count} 项（{r.LockedFiles.Count} 个被占用的项及其父目录）" + (schedFail.Count > 0 ? $"，登记失败 {schedFail.Count} 项" : ""));
        return r with { PendingReboot = pending, ScheduleFailures = schedFail, PendingRebootBytes = pendingBytes };
    }

    private bool TryWithRetry(Action action, FsEntry e, out LockedEntry? failure)
    {
        failure = null;
        Exception? last = null;
        for (int attempt = 0; attempt <= Math.Max(0, retries); attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                if (fs.Classify(ex) == DeleteFailureKind.Other && attempt > 0) break;
                // 第一次失败：去掉只读属性后重试
                try { fs.ClearReadOnly(e.FullPath, e.IsDirectory); } catch { /* 忽略，按原错误重试 */ }
                if (attempt < retries) _sleep(retryDelayMs * (attempt + 1));
            }
        }
        failure = new LockedEntry(e.FullPath, fs.Classify(last!), last!.Message, e.IsDirectory ? 0 : e.Length);
        return false;
    }
}
