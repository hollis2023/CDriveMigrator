using System.Text.Json.Serialization;
using CDriveMigrator.Core.Models;

namespace CDriveMigrator.Core.Planning;

/// <summary>迁移计划中的一项：把 SourcePath 移到 TargetPath，原位置建立目录联接。</summary>
public sealed record MigrationItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string DisplayName { get; init; }
    public required string SourcePath { get; init; }
    public required string TargetPath { get; init; }
    public RiskLevel Risk { get; init; }
    public IReadOnlyList<string> RiskReasons { get; init; } = Array.Empty<string>();
    public long EstimatedBytes { get; init; }
    /// <summary>用户是否已对该项单独确认（中/高风险必需）。</summary>
    public bool UserConfirmed { get; init; }
}

public sealed record MigrationOptions
{
    /// <summary>允许向占用目录的进程发送关闭请求（CloseMainWindow）。</summary>
    public bool AllowCloseProcesses { get; init; } = true;
    /// <summary>关闭超时后允许强制结束进程（默认否）。</summary>
    public bool AllowForceKill { get; init; }
    public int ProcessCloseTimeoutSeconds { get; init; } = 15;
    /// <summary>成功并冒烟通过后立即删除 C 盘上的备份（默认否：建议用户先确认程序正常）。</summary>
    public bool DeleteBackupOnSuccess { get; init; }
    /// <summary>目标盘空间安全系数。</summary>
    public double SpaceSafetyFactor { get; init; } = 1.10;
    /// <summary>目标盘额外保留空间。</summary>
    public long SpaceReserveBytes { get; init; } = 1L * 1024 * 1024 * 1024;
    /// <summary>校验失败后的定点补拷次数（每次只补拷缺失/大小不一致的文件，再完整校验）。</summary>
    public int VerifyRetryCount { get; init; } = 3;
    /// <summary>每次补拷前等待的毫秒数（给刚退出的进程刷盘/释放文件的时间）。</summary>
    public int RetryDelayMilliseconds { get; init; } = 2000;
    /// <summary>迁移前临时停止与目录相关的 Windows 服务（如 WPS 云服务）；成功或回滚后尝试恢复。不改开机启动类型。</summary>
    public bool AllowStopRelatedServices { get; init; } = true;
    /// <summary>清理占用的轮数：关进程 → 停服务 → 等待 → 再扫描；仍有占用且允许强制则再杀。有限次后失败。</summary>
    public int ProcessStopRounds { get; init; } = 3;
    /// <summary>每轮清理后等待的毫秒数（给服务/进程真正退出、避免立刻被拉起的窗口）。</summary>
    public int ProcessStopWaitMilliseconds { get; init; } = 3000;
    /// <summary>源目录改名（Move）遇拒绝访问时的重试次数。</summary>
    public int RenameRetryCount { get; init; } = 6;
    /// <summary>改名重试间隔毫秒（覆盖杀软/索引短暂锁定）。</summary>
    public int RenameRetryDelayMilliseconds { get; init; } = 1500;
    /// <summary>
    /// 改名遇拒绝访问且 Restart Manager 未找到占用（或仍失败）时，
    /// 在管理员 Helper 中深度查找系统句柄表的时限（秒）。
    /// </summary>
    public int DeepHandleLookupTimeoutSeconds { get; init; } = 15;
    /// <summary>清理占用循环的总时限（秒）。超时后带着当前占用信息失败，避免无限等待。</summary>
    public int OccupancyClearBudgetSeconds { get; init; } = 120;
    /// <summary>robocopy 线程数。</summary>
    public int CopyThreads { get; init; } = 8;
    /// <summary>顶层目录改名被锁且找不到可结束的占用进程时，自动改为逐个迁移符合条件的大子目录（默认开启）。</summary>
    public bool AllowSubfolderFallback { get; init; } = true;
    /// <summary>子目录回退的最小体积（默认 50 MB）。</summary>
    public long SubfolderFallbackMinBytes { get; init; } = 50L * 1024 * 1024;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExecutionMode
{
    /// <summary>一键：只允许低风险且已勾选的项。</summary>
    OneClickLowRisk,
    /// <summary>逐项：中/高风险必须带 UserConfirmed。</summary>
    Individual,
}

public sealed record MigrationPlan
{
    public Guid PlanId { get; init; } = Guid.NewGuid();
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public required string TargetRoot { get; init; }
    public IReadOnlyList<MigrationItem> Items { get; init; } = Array.Empty<MigrationItem>();
    public MigrationOptions Options { get; init; } = new();
    public ExecutionMode Mode { get; init; } = ExecutionMode.Individual;
}
