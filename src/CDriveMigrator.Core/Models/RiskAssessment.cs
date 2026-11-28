namespace CDriveMigrator.Core.Models;

/// <summary>风险评估结果：等级 + 人类可读的原因列表 + 命中的规则 ID。</summary>
public sealed record RiskAssessment
{
    public RiskLevel Level { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RuleIds { get; init; } = Array.Empty<string>();
    /// <summary>可选的官方迁移建议（例如商店应用请使用"设置 > 应用"中的移动）。</summary>
    public OfficialMoveHint? OfficialHint { get; init; }

    public bool CanMigrate => Level != RiskLevel.DoNotMigrate;

    public static RiskAssessment Unknown { get; } = new() { Level = RiskLevel.High, Reasons = new[] { "尚未评估" } };

    public string ReasonText => string.Join("；", Reasons);
}

public enum OfficialMoveKind
{
    None,
    /// <summary>Microsoft Store / MSIX 应用：设置 > 应用 > 已安装的应用 > 移动。</summary>
    StoreAppMove,
    /// <summary>用户库文件夹（文档/下载/桌面等）：文件夹属性 > 位置 > 移动。</summary>
    KnownFolderLocation,
    /// <summary>应用自带"更改存储位置"（如微信/QQ/Steam 库）。</summary>
    AppBuiltInSetting,
}

public sealed record OfficialMoveHint(OfficialMoveKind Kind, string Message, string? LaunchUri = null);
