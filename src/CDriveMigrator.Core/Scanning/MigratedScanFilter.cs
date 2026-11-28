using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Core.Scanning;

/// <summary>
/// 扫描结果按本工具迁移记录过滤：
/// - 已成功迁移（Migrated / BackupDeleted）且 C 盘源路径仍是联接 → 从列表隐藏；
/// - 有上述记录但源路径已不再是联接（可能被程序删联接后重建）→ 保留并标注，可再迁；
/// - 无本工具记录，或记录为 Restored → 不因 records 过滤（手工联接仍走原有「不迁/(联接)」逻辑）。
/// </summary>
public static class MigratedScanFilter
{
    public const string RebuiltNote = "曾迁移过，但 C 盘路径已不再是联接（可能被程序重建）";

    /// <summary>仍视为「已由本工具迁走」的记录状态（备份是否已删不影响）。</summary>
    public static bool IsActiveMigration(RecordState state) =>
        state is RecordState.Migrated or RecordState.BackupDeleted or RecordState.BackupPendingReboot;

    /// <summary>
    /// 过滤并标注。路径比较经 <see cref="WinPath.Normalize"/>（大小写不敏感、去尾部分隔符）。
    /// </summary>
    public static IReadOnlyList<ScanItem> Apply(IEnumerable<ScanItem> items, IEnumerable<MigrationRecord> records)
    {
        var active = BuildActiveIndex(records);
        var result = new List<ScanItem>();
        foreach (var item in items)
        {
            var key = WinPath.Normalize(item.Path);
            if (key.Length == 0 || !active.Contains(key))
            {
                result.Add(item);
                continue;
            }

            if (item.IsReparsePoint)
                continue; // 联接完好：已迁成功，不再出现在扫描列表

            // 记录在、但已不是联接 → 显示并标注
            var note = string.IsNullOrEmpty(item.PriorMigrationNote) ? RebuiltNote : item.PriorMigrationNote;
            result.Add(item with { PriorMigrationNote = note });
        }
        return result;
    }

    /// <summary>规范化后的源路径集合（仅 Migrated / BackupDeleted）。</summary>
    public static HashSet<string> BuildActiveIndex(IEnumerable<MigrationRecord> records)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            if (!IsActiveMigration(r.State)) continue;
            var key = WinPath.Normalize(r.SourcePath);
            if (key.Length > 0) set.Add(key);
        }
        return set;
    }
}
