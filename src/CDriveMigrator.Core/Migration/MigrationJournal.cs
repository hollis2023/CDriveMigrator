using System.Text.Json;
using System.Text.Json.Serialization;

namespace CDriveMigrator.Core.Migration;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MigrationStep
{
    Precheck,
    DetectProcesses,
    StopProcesses,
    SpaceCheck,
    BuildManifest,
    Copy,
    Verify,
    RenameSource,
    CreateJunction,
    SmokeTest,
    DeleteBackup,
    Rollback,
    Restore,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepStatus { Started, Succeeded, Failed, Skipped }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ItemOutcome
{
    Pending,
    Succeeded,
    /// <summary>顶层未迁走，但已成功迁移部分子目录（另有失败项）。</summary>
    PartialSuccess,
    /// <summary>失败且已完整回滚：系统恢复到迁移前状态。</summary>
    RolledBack,
    /// <summary>失败且回滚未完成：需要按日志手工处理（日志中有备份路径）。</summary>
    RollbackFailed,
    Skipped,
}

public sealed record JournalEntry(MigrationStep Step, StepStatus Status, DateTime TimeUtc, string? Detail);

/// <summary>
/// 回滚模型：每一步执行前后都持久化。即使 Helper 中途崩溃，也能根据 journal 中的标志反向恢复。
/// </summary>
public sealed class MigrationJournal
{
    public Guid ItemId { get; set; }
    public string DisplayName { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string? BackupPath { get; set; }

    public bool TargetPreExisted { get; set; }
    public bool TargetCreated { get; set; }
    public bool CopyStarted { get; set; }
    public bool SourceRenamed { get; set; }
    public bool JunctionCreated { get; set; }
    public bool BackupDeleted { get; set; }

    public ItemOutcome Outcome { get; set; } = ItemOutcome.Pending;
    public List<JournalEntry> Entries { get; set; } = new();
    public List<string> StoppedProcesses { get; set; } = new();
    /// <summary>本项迁移中成功停下、结束后需要尝试恢复的服务。</summary>
    public List<ServiceRef> ServicesToRestart { get; set; } = new();

    public void Add(MigrationStep step, StepStatus status, string? detail = null) =>
        Entries.Add(new JournalEntry(step, status, DateTime.UtcNow, detail));
}

public interface IJournalStore
{
    void Save(MigrationJournal journal);
    void SaveManifest(Guid itemId, FileManifest manifest);
}

public sealed class NullJournalStore : IJournalStore
{
    public static readonly NullJournalStore Instance = new();
    public void Save(MigrationJournal journal) { }
    public void SaveManifest(Guid itemId, FileManifest manifest) { }
}

/// <summary>把 journal 与清单写入任务目录（JSON），便于审计与崩溃后恢复。</summary>
public sealed class FileJournalStore(string directory) : IJournalStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public void Save(MigrationJournal journal)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"journal-{journal.ItemId:N}.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(journal, Options));
        File.Move(tmp, path, overwrite: true);
    }

    public void SaveManifest(Guid itemId, FileManifest manifest)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"manifest-{itemId:N}.json"), JsonSerializer.Serialize(manifest));
    }

    public static MigrationJournal? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<MigrationJournal>(File.ReadAllText(path)) : null;
}
