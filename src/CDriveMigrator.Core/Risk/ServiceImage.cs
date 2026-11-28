namespace CDriveMigrator.Core.Risk;

/// <summary>已注册的 Windows 服务/驱动及其映像路径（来自 HKLM\SYSTEM\CurrentControlSet\Services）。</summary>
public sealed record ServiceImage(string Name, string ImagePath, bool IsDriver);

public interface IServiceCatalog
{
    IReadOnlyList<ServiceImage> GetServices();
}

public sealed class EmptyServiceCatalog : IServiceCatalog
{
    public static readonly EmptyServiceCatalog Instance = new();
    public IReadOnlyList<ServiceImage> GetServices() => Array.Empty<ServiceImage>();
}

public sealed class StaticServiceCatalog(IEnumerable<ServiceImage> services) : IServiceCatalog
{
    private readonly IReadOnlyList<ServiceImage> _services = services.ToList();
    public IReadOnlyList<ServiceImage> GetServices() => _services;
}

public static class ServiceImagePathParser
{
    /// <summary>
    /// 从 ImagePath 中提取可执行文件路径：处理引号、参数、\??\ 前缀、\SystemRoot\ 与 %SystemRoot%、system32\drivers\xx.sys 相对路径。
    /// </summary>
    public static string? ExtractExecutable(string? imagePath, string windowsDir)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var s = imagePath.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            s = end > 1 ? s[1..end] : s.Trim('"');
        }
        else
        {
            // 无引号：取到第一个 .exe/.sys 结尾为止（路径可能包含空格）
            var idx = IndexOfExtensionEnd(s);
            if (idx > 0) s = s[..idx];
        }
        if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s[4..];
        if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) s = windowsDir.TrimEnd('\\') + s[11..];
        s = s.Replace("%SystemRoot%", windowsDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
             .Replace("%windir%", windowsDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (s.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase) || s.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
            s = windowsDir.TrimEnd('\\') + "\\" + s;
        return Paths.WinPath.Normalize(s);
    }

    private static int IndexOfExtensionEnd(string s)
    {
        foreach (var ext in new[] { ".exe", ".sys", ".dll" })
        {
            var i = s.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (i > 0) return i + ext.Length;
        }
        return -1;
    }
}
