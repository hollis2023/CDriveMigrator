using System.Text.Json.Serialization;
using CDriveMigrator.Core.Migration;

namespace CDriveMigrator.Core.Jobs;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RecordState { Migrated, BackupDeleted, Restored, BackupPendingReboot }

/// <summary>已迁移项目的本地记录（%LOCALAPPDATA%\CDriveMigrator\records.json），用于还原与删除备份。</summary>
public sealed record MigrationRecord
{
    public Guid Id { get; init; }
    public required string DisplayName { get; init; }
    public required string SourcePath { get; init; }
    public required string TargetPath { get; init; }
    public string? BackupPath { get; init; }
    public long Bytes { get; init; }
    public DateTime MigratedUtc { get; init; } = DateTime.UtcNow;
    public RecordState State { get; init; }
    /// <summary>BackupPendingReboot：已登记重启后删除的路径。</summary>
    public IReadOnlyList<string>? PendingRebootPaths { get; init; }
    /// <summary>删除备份时已释放的字节数。</summary>
    public long BackupFreedBytes { get; init; }
    public DateTime? BackupPendingSinceUtc { get; init; }

    /// <summary>C 盘上仍有（或可能仍有）备份：已迁移且保留备份，或已登记重启后删除。</summary>
    public bool HasBackupOnDisk => State is RecordState.Migrated or RecordState.BackupPendingReboot;

    public MigrationRecordRef ToRef() => new(Id, DisplayName, SourcePath, TargetPath, HasBackupOnDisk ? BackupPath : null);
}

public sealed class MigrationRecordStore(string path)
{
    public string FilePath => path;

    public List<MigrationRecord> Load()
    {
        if (!File.Exists(path)) return new();
        try { return JobFiles.Deserialize<List<MigrationRecord>>(File.ReadAllText(path)) ?? new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    public void Save(IEnumerable<MigrationRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JobFiles.Serialize(records.ToList()));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>把 Helper 的执行结果合并进记录。</summary>
    public static List<MigrationRecord> Apply(List<MigrationRecord> records, JobKind kind, IEnumerable<ItemResult> results)
    {
        var list = records.ToList();
        foreach (var r in Flatten(results).Where(r => r.Outcome == ItemOutcome.Succeeded || (kind == JobKind.DeleteBackup && r.BackupPendingReboot)))
        {
            var idx = list.FindIndex(x => x.Id == r.ItemId);
            switch (kind)
            {
                case JobKind.Migrate:
                    var rec = new MigrationRecord
                    {
                        Id = r.ItemId, DisplayName = r.DisplayName, SourcePath = r.SourcePath, TargetPath = r.TargetPath,
                        BackupPath = r.BackupPath, Bytes = r.BytesMoved,
                        State = r.BackupDeleted ? RecordState.BackupDeleted : RecordState.Migrated,
                    };
                    if (idx >= 0) list[idx] = rec; else list.Add(rec);
                    break;
                case JobKind.DeleteBackup:
                    if (idx < 0 && !string.IsNullOrEmpty(r.BackupPath))
                        idx = list.FindIndex(x => !string.IsNullOrEmpty(x.BackupPath) && Paths.WinPath.EqualsPath(x.BackupPath!, r.BackupPath));
                    if (idx < 0 && !string.IsNullOrEmpty(r.SourcePath))
                        idx = list.FindIndex(x => Paths.WinPath.EqualsPath(x.SourcePath, r.SourcePath) && x.HasBackupOnDisk);
                    if (r.BackupPendingReboot)
                    {
                        if (idx >= 0)
                        {
                            list[idx] = list[idx] with
                            {
                                State = RecordState.BackupPendingReboot,
                                BackupPath = string.IsNullOrEmpty(r.BackupPath) ? list[idx].BackupPath : r.BackupPath,
                                PendingRebootPaths = r.PendingRebootPaths.ToList(),
                                BackupFreedBytes = list[idx].BackupFreedBytes + r.BytesFreed,
                                BackupPendingSinceUtc = DateTime.UtcNow,
                            };
                        }
                        else if (!string.IsNullOrEmpty(r.BackupPath))
                        {
                            // 没有迁移记录的残留备份：补一条记录，便于下次启动时确认重启后已删除
                            list.Add(new MigrationRecord
                            {
                                Id = r.ItemId == Guid.Empty ? Guid.NewGuid() : r.ItemId,
                                DisplayName = r.DisplayName, SourcePath = r.SourcePath, TargetPath = r.TargetPath,
                                BackupPath = r.BackupPath, State = RecordState.BackupPendingReboot,
                                PendingRebootPaths = r.PendingRebootPaths.ToList(), BackupFreedBytes = r.BytesFreed,
                                BackupPendingSinceUtc = DateTime.UtcNow,
                            });
                        }
                    }
                    else if (idx >= 0)
                        list[idx] = list[idx] with
                        {
                            State = RecordState.BackupDeleted, BackupPath = list[idx].BackupPath, PendingRebootPaths = null,
                            BackupFreedBytes = list[idx].BackupFreedBytes + r.BytesFreed,
                        };
                    break;
                case JobKind.Restore when idx >= 0:
                    list[idx] = list[idx] with { State = RecordState.Restored };
                    break;
            }
        }
        return list;
    }

    /// <summary>
    /// 启动时调用：已登记重启后删除的备份如果已不存在（重启后 Windows 已删除），标记为 BackupDeleted。
    /// 返回更新后的列表与变更条数。
    /// </summary>
    public static (List<MigrationRecord> Records, int Changed) ReconcilePendingReboot(IEnumerable<MigrationRecord> records, Func<string, bool> directoryExists)
    {
        var list = records.ToList();
        var changed = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (r.State != RecordState.BackupPendingReboot) continue;
            bool exists;
            try { exists = !string.IsNullOrEmpty(r.BackupPath) && directoryExists(r.BackupPath!); }
            catch { continue; }
            if (exists) continue;
            list[i] = r with { State = RecordState.BackupDeleted, PendingRebootPaths = null };
            changed++;
        }
        return (list, changed);
    }

    /// <summary>
    /// 展开子目录回退结果：父项本身不是联接，不记入 records；只记录实际迁走的子目录（递归）。
    /// </summary>
    public static IEnumerable<ItemResult> Flatten(IEnumerable<ItemResult> results)
    {
        foreach (var r in results)
        {
            if (r.ChildResults is { Count: > 0 })
            {
                foreach (var c in Flatten(r.ChildResults))
                    yield return c;
            }
            else
            {
                yield return r;
            }
        }
    }
}
