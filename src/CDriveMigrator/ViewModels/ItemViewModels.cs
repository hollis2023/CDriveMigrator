using CDriveMigrator.Core.Cleanup;
using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Scanning;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.ViewModels;

public sealed class ScanItemViewModel(ScanItem item) : ObservableObject, IPathCopyItem
{
    private bool _isSelected;
    public ScanItem Item { get; } = item;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value && CanMigrate); }
    public string Name => Item.Name;
    public string Path => Item.Path;
    public string? CopySourcePath => Item.Path;
    public string? CopyTargetPath => null;
    public long Bytes => Item.Stats.TotalBytes;
    public string SizeText => Item.IsReparsePoint ? "(联接)" : SizeFormatter.Format(Item.Stats.TotalBytes);
    public RiskLevel Risk => Item.Risk.Level;
    public string RiskText => Item.Risk.Level.ToDisplay();
    public string Reasons
    {
        get
        {
            var baseText = Item.Risk.ReasonText;
            if (string.IsNullOrEmpty(Item.PriorMigrationNote)) return baseText;
            return string.IsNullOrEmpty(baseText) ? Item.PriorMigrationNote : baseText + "；" + Item.PriorMigrationNote;
        }
    }
    public bool CanMigrate => Item.Risk.CanMigrate;
    public string KindText => Item.Kind switch
    {
        ScanItemKind.ProgramFilesFolder => "Program Files",
        ScanItemKind.AppDataLocalFolder => "AppData\\Local",
        ScanItemKind.AppDataRoamingFolder => "AppData\\Roaming",
        ScanItemKind.UserProfileFolder => "用户目录",
        ScanItemKind.ProgramDataFolder => "ProgramData",
        ScanItemKind.InstalledProgram => "已安装程序",
        _ => "其他",
    };
    public OfficialMoveHint? Hint => Item.Risk.OfficialHint;
    public bool HasHint => Hint != null;
}

public sealed class PlanItemViewModel : ObservableObject, IPathCopyItem
{
    private bool _isSelected = true;
    private bool _confirmed;
    private string _status = "待校验";
    private bool _isValid;

    public PlanItemViewModel(MigrationItem item) { Item = item; _confirmed = item.UserConfirmed; }

    public MigrationItem Item { get; private set; }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public bool Confirmed
    {
        get => _confirmed;
        set { if (Set(ref _confirmed, value)) Item = Item with { UserConfirmed = value }; }
    }
    public string Name => Item.DisplayName;
    public string Source => Item.SourcePath;
    public string Target => Item.TargetPath;
    public string? CopySourcePath => Item.SourcePath;
    public string? CopyTargetPath => Item.TargetPath;
    public string SizeText => SizeFormatter.Format(Item.EstimatedBytes);
    public RiskLevel Risk => Item.Risk;
    public string RiskText => Item.Risk.ToDisplay();
    public string Reasons => string.Join("；", Item.RiskReasons);
    public bool IsValid { get => _isValid; set => Set(ref _isValid, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
}

public sealed class CleanupItemViewModel(CleanupCategory category) : ObservableObject
{
    private bool _isSelected = category.DefaultSelected;
    private string _preview = "未预览";
    public CleanupCategory Category { get; } = category;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public string Name => Category.Name;
    public string Description => Category.Description;
    public string AdminText => Category.RequiresAdmin ? "需管理员" : "";
    public string Preview { get => _preview; set => Set(ref _preview, value); }
}

public sealed class RecordViewModel(MigrationRecord record) : ObservableObject, IPathCopyItem
{
    private bool _isSelected;
    public MigrationRecord Record { get; } = record;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public string Name => Record.DisplayName;
    public string Source => Record.SourcePath;
    public string Target => Record.TargetPath;
    public string? CopySourcePath => Record.SourcePath;
    public string? CopyTargetPath => Record.TargetPath;
    public string Backup => Record.HasBackupOnDisk ? Record.BackupPath ?? "" : "";
    public string SizeText => SizeFormatter.Format(Record.Bytes);
    public string When => Record.MigratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string StateText => Record.State switch
    {
        RecordState.Migrated => "已迁移（C 盘备份保留）",
        RecordState.BackupDeleted => "已迁移（备份已删除）",
        RecordState.Restored => "已还原",
        RecordState.BackupPendingReboot => $"重启后删除（备份剩余 {Record.PendingRebootPaths?.Count ?? 0} 项已登记）",
        _ => Record.State.ToString(),
    };
}

public sealed class BackupItemViewModel : ObservableObject, IPathCopyItem
{
    private readonly LeftoverBackup item;
    private bool _isSelected;
    public BackupItemViewModel(LeftoverBackup item) { this.item = item; }
    public LeftoverBackup Item => item;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public string Name => System.IO.Path.GetFileName(item.OriginalPath.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : item.OriginalPath;
    public string Backup => item.BackupPath;
    public string Source => item.OriginalPath;
    public string Target => item.TargetPath ?? item.RecordTargetPath ?? "";
    public string? CopySourcePath => item.OriginalPath;
    public string? CopyTargetPath => string.IsNullOrWhiteSpace(Target) ? null : Target;
    public string Stamp => item.Stamp;
    public long Bytes => item.BackupBytes;
    public string SizeText => SizeFormatter.Format(item.BackupBytes);
    public string StatusText => item.StatusText;
    public bool IsSafeToDelete => item.IsSafeToDelete;

    public MigrationRecordRef ToRef(MigrationRecord? record = null) => new(
        record?.Id ?? Guid.Empty,
        record?.DisplayName ?? Name,
        record?.SourcePath ?? item.OriginalPath,
        string.IsNullOrEmpty(record?.TargetPath) ? Target : record!.TargetPath,
        item.BackupPath);
}
