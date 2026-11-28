using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Core.Migration;

/// <summary>
/// 本工具迁移时留下的 C 盘备份目录。命名规则与 <see cref="MigrationEngine.MakeBackupPath"/> 一致：
/// 原路径 + ".cdm-backup-" + yyyyMMddHHmmss，例如 C:\Users\me\AppData\Local\Kingsoft.cdm-backup-20261112100000。
/// 这类目录不得作为迁移候选项；应在「迁移备份」中单独列出，校验通过后再删除。
/// </summary>
public static class CdmBackup
{
    public const string Marker = ".cdm-backup-";
    /// <summary>目标体积/文件数低于备份的该比例时视为不安全（允许目标因迁移后写入而略大或略有差异）。</summary>
    public const double SizeSafetyRatio = 0.9;

    public static bool IsBackupDirectory(string? path) => TryParse(path, out _, out _);

    /// <summary>路径是否等于或位于某个本工具备份目录（*.cdm-backup-时间戳）之内。用于限制"重启后删除"的登记范围。</summary>
    public static bool IsInsideBackup(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var n = WinPath.Normalize(path);
        var i = n.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (i <= 0) return false;
        var end = n.IndexOf('\\', i);
        var root = end < 0 ? n : n[..end];
        if (!TryParse(root, out var original, out _)) return false;
        var orig = original.TrimEnd('\\');
        if (orig.Length <= 2 || WinPath.IsDriveRoot(orig + "\\") || orig.EndsWith(':')) return false;
        return WinPath.IsSameOrUnder(n, root);
    }

    public static bool TryParse(string? path, out string originalPath, out string stamp)
    {
        originalPath = "";
        stamp = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        var n = WinPath.Normalize(path);
        var i = n.LastIndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (i <= 0) return false;
        var suffix = n[(i + Marker.Length)..];
        if (suffix.Length == 0 || suffix.Contains('\\') || suffix.Contains('/')) return false;
        originalPath = n[..i];
        stamp = suffix;
        return originalPath.Length > 0;
    }

    public static MigrationRecord? FindRecord(IEnumerable<MigrationRecord>? records, string backupPath, string originalPath)
    {
        if (records is null) return null;
        MigrationRecord? byBackup = null, bySource = null;
        foreach (var r in records)
        {
            if (!string.IsNullOrEmpty(r.BackupPath) && WinPath.EqualsPath(r.BackupPath, backupPath))
            {
                byBackup = r;
                break;
            }
            if (bySource is null && WinPath.EqualsPath(r.SourcePath, originalPath) && r.HasBackupOnDisk)
                bySource = r;
        }
        return byBackup ?? bySource;
    }

    public static LeftoverBackup Evaluate(
        string backupPath,
        DirectoryStats backupStats,
        string? junctionTarget,
        bool targetExists,
        DirectoryStats? targetStats,
        MigrationRecord? record)
    {
        if (!TryParse(backupPath, out var original, out var stamp))
        {
            return new LeftoverBackup
            {
                BackupPath = backupPath,
                OriginalPath = "",
                Stamp = "",
                BackupBytes = backupStats.TotalBytes,
                BackupFiles = backupStats.FileCount,
                Warnings = new[] { "不是本工具创建的备份目录（名称不符合 .cdm-backup- 规则），拒绝按备份删除" },
            };
        }

        var warnings = new List<string>();
        var recordTarget = record?.TargetPath;
        var target = !string.IsNullOrEmpty(junctionTarget) ? junctionTarget : recordTarget;
        var isJunction = !string.IsNullOrEmpty(junctionTarget);
        if (!isJunction)
            warnings.Add("原路径不是目录联接（或联接已丢失）");

        var exists = targetExists && !string.IsNullOrEmpty(target);
        if (!exists)
            warnings.Add("联接目标不存在，备份可能是唯一副本");

        var targetMatches = true;
        if (record is not null && !string.IsNullOrEmpty(record.TargetPath) && !string.IsNullOrEmpty(junctionTarget)
            && !WinPath.EqualsPath(junctionTarget, record.TargetPath))
        {
            targetMatches = false;
            warnings.Add($"联接目标与迁移记录不符（记录：{record.TargetPath}，联接指向：{junctionTarget}）");
        }

        long tBytes = targetStats?.TotalBytes ?? 0;
        long tFiles = targetStats?.FileCount ?? 0;
        var sizeSafe = true;
        if (exists)
        {
            if (targetStats is null)
            {
                sizeSafe = false;
                warnings.Add("无法统计目标目录大小，不能确认备份是否可删");
            }
            else if (backupStats.TotalBytes > 0 || backupStats.FileCount > 0)
            {
                var bytesOk = tBytes + 1 >= backupStats.TotalBytes * SizeSafetyRatio;
                var filesOk = tFiles + 1 >= backupStats.FileCount * SizeSafetyRatio;
                if (!bytesOk || !filesOk)
                {
                    sizeSafe = false;
                    warnings.Add(
                        $"目标体积或文件数明显小于备份（目标 {SizeFormatter.Format(tBytes)} / {tFiles} 个文件，备份 {SizeFormatter.Format(backupStats.TotalBytes)} / {backupStats.FileCount} 个文件），删除可能不安全");
                }
            }
        }
        else
            sizeSafe = false;

        return new LeftoverBackup
        {
            BackupPath = WinPath.Normalize(backupPath),
            OriginalPath = original,
            Stamp = stamp,
            TargetPath = target,
            RecordTargetPath = recordTarget,
            HasRecord = record is not null,
            OriginalIsJunction = isJunction,
            TargetExists = exists,
            TargetMatchesRecord = targetMatches,
            BackupBytes = backupStats.TotalBytes,
            BackupFiles = backupStats.FileCount,
            TargetBytes = tBytes,
            TargetFiles = tFiles,
            SizeLooksSafe = sizeSafe,
            Warnings = warnings,
            PendingReboot = record?.State == RecordState.BackupPendingReboot,
            PendingRebootCount = record?.PendingRebootPaths?.Count ?? 0,
        };
    }
}

/// <summary>扫描到的、本工具留下的 C 盘备份目录及其安全检查结果。</summary>
public sealed record LeftoverBackup
{
    public required string BackupPath { get; init; }
    public required string OriginalPath { get; init; }
    public string Stamp { get; init; } = "";
    public string? TargetPath { get; init; }
    public string? RecordTargetPath { get; init; }
    public bool HasRecord { get; init; }
    public bool OriginalIsJunction { get; init; }
    public bool TargetExists { get; init; }
    public bool TargetMatchesRecord { get; init; } = true;
    public long BackupBytes { get; init; }
    public long BackupFiles { get; init; }
    public long TargetBytes { get; init; }
    public long TargetFiles { get; init; }
    public bool SizeLooksSafe { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>上次删除时部分文件被占用，已登记重启后删除。</summary>
    public bool PendingReboot { get; init; }
    public int PendingRebootCount { get; init; }

    public bool IsSafeToDelete => Warnings.Count == 0;
    public string StatusText => PendingReboot
        ? $"重启后删除（已登记 {PendingRebootCount} 项，重启电脑后由 Windows 自动删除；也可重启资源管理器后再点删除）"
        : IsSafeToDelete
            ? "可安全删除（联接与目标已校验）"
            : "需确认：" + string.Join("；", Warnings);
}
