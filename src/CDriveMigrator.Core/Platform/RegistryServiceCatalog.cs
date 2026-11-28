using System.Runtime.Versioning;
using CDriveMigrator.Core.Risk;
using Microsoft.Win32;

namespace CDriveMigrator.Core.Platform;

/// <summary>只读枚举 HKLM\SYSTEM\CurrentControlSet\Services 下的 ImagePath，用于识别"含服务/驱动"的目录。</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryServiceCatalog : IServiceCatalog
{
    private IReadOnlyList<ServiceImage>? _cache;

    public IReadOnlyList<ServiceImage> GetServices()
    {
        if (_cache != null) return _cache;
        var list = new List<ServiceImage>();
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var services = baseKey.OpenSubKey(@"SYSTEM\CurrentControlSet\Services", writable: false);
            if (services != null)
            {
                foreach (var name in services.GetSubKeyNames())
                {
                    try
                    {
                        using var k = services.OpenSubKey(name, writable: false);
                        if (k?.GetValue("ImagePath") is not string img) continue;
                        var type = k.GetValue("Type") is int t ? t : 0;
                        // Type 1 = 内核驱动, 2 = 文件系统驱动
                        list.Add(new ServiceImage(name, img, IsDriver: (type & 0x3) != 0));
                    }
                    catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        _cache = list;
        return list;
    }
}
