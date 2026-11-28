namespace CDriveMigrator.Core.Models;

/// <summary>
/// 官方迁移能力的扩展点。MVP 内置的是"引导型"实现：给出系统设置入口（如商店应用的"移动"按钮、库文件夹的"位置"选项卡），
/// 由用户在系统界面中完成。将来如需集成可编程的官方接口（例如 PackageManager 移动 MSIX 包），实现此接口即可。
/// </summary>
public interface IOfficialMoveProvider
{
    /// <summary>该扫描项是否有官方迁移方式。</summary>
    bool CanHandle(ScanItem item);
    OfficialMoveHint? GetHint(ScanItem item);
}

/// <summary>默认实现：直接使用风险规则给出的提示。</summary>
public sealed class GuidanceOfficialMoveProvider : IOfficialMoveProvider
{
    public bool CanHandle(ScanItem item) => item.Risk.OfficialHint is { Kind: not OfficialMoveKind.None };
    public OfficialMoveHint? GetHint(ScanItem item) => item.Risk.OfficialHint;
}
