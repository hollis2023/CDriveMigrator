namespace CDriveMigrator.Core.Models;

public enum ScanItemKind
{
    ProgramFilesFolder,
    AppDataLocalFolder,
    AppDataRoamingFolder,
    UserProfileFolder,
    ProgramDataFolder,
    InstalledProgram,
    Other,
}

/// <summary>目录内容统计（扫描时得到，用于风险规则的"内容特征"判断）。</summary>
public sealed record DirectoryStats
{
    public long TotalBytes { get; init; }
    public long FileCount { get; init; }
    /// <summary>目录内部的联接/符号链接数量（含有时不自动迁移，robocopy /XJ 会跳过它们）。</summary>
    public int InnerReparsePoints { get; init; }
    /// <summary>.sys 驱动文件数量。</summary>
    public int DriverFiles { get; init; }
    public int ExecutableFiles { get; init; }
    public int InaccessibleEntries { get; init; }
    public bool Truncated { get; init; }
    /// <summary>扫描时在子目录/文件名中发现的特征名（如 EasyAntiCheat、BattlEye），用于风险升级。</summary>
    public IReadOnlyList<string> Markers { get; init; } = Array.Empty<string>();

    public static DirectoryStats Empty { get; } = new();
}

/// <summary>扫描结果中的一项（一个候选目录）。</summary>
public sealed record ScanItem
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public ScanItemKind Kind { get; init; }
    public DirectoryStats Stats { get; init; } = DirectoryStats.Empty;
    public RiskAssessment Risk { get; init; } = RiskAssessment.Unknown;
    /// <summary>若来自注册表卸载项：发布者/显示名称等。</summary>
    public InstalledProgramInfo? Program { get; init; }
    /// <summary>目录本身已经是联接（可能已迁移过）。</summary>
    public bool IsReparsePoint { get; init; }
    /// <summary>本工具曾迁移过、但当前源路径已不是联接时的提示（由 MigratedScanFilter 填写）。</summary>
    public string? PriorMigrationNote { get; init; }
}

public sealed record InstalledProgramInfo
{
    public required string DisplayName { get; init; }
    public string? Publisher { get; init; }
    public string? DisplayVersion { get; init; }
    public string? InstallLocation { get; init; }
    public string? UninstallString { get; init; }
    public long EstimatedSizeBytes { get; init; }
    public bool IsSystemComponent { get; init; }
    public bool IsWindowsInstaller { get; init; }
    public bool PerUser { get; init; }
    public string? RegistryKey { get; init; }
}
