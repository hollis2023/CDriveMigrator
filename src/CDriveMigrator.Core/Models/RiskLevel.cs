namespace CDriveMigrator.Core.Models;

/// <summary>迁移风险等级。</summary>
public enum RiskLevel
{
    /// <summary>低风险：缓存/包缓存/可重建数据，可进入"一键"批量。</summary>
    Low = 0,
    /// <summary>中风险：普通应用数据或用户级程序，需单独确认。</summary>
    Medium = 1,
    /// <summary>高风险：Program Files 下的程序等，需单独确认并阅读原因。</summary>
    High = 2,
    /// <summary>不迁：系统组件、服务、驱动、安全软件、反作弊、商店应用等，禁止自动迁移。</summary>
    DoNotMigrate = 3,
}

public static class RiskLevelExtensions
{
    public static string ToDisplay(this RiskLevel level) => level switch
    {
        RiskLevel.Low => "低",
        RiskLevel.Medium => "中",
        RiskLevel.High => "高",
        RiskLevel.DoNotMigrate => "不迁",
        _ => level.ToString(),
    };
}
