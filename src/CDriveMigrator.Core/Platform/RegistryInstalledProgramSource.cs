using System.Runtime.Versioning;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Scanning;
using Microsoft.Win32;

namespace CDriveMigrator.Core.Platform;

/// <summary>读取注册表卸载项（只读）：HKLM 64/32 位视图 + HKCU。</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryInstalledProgramSource : IInstalledProgramSource
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public IReadOnlyList<InstalledProgramInfo> GetInstalledPrograms()
    {
        var list = new List<InstalledProgramInfo>();
        Read(RegistryHive.LocalMachine, RegistryView.Registry64, perUser: false, list);
        Read(RegistryHive.LocalMachine, RegistryView.Registry32, perUser: false, list);
        Read(RegistryHive.CurrentUser, RegistryView.Default, perUser: true, list);
        return list;
    }

    private static void Read(RegistryHive hive, RegistryView view, bool perUser, List<InstalledProgramInfo> list)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(UninstallKey, writable: false);
            if (uninstall is null) return;
            foreach (var name in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var k = uninstall.OpenSubKey(name, writable: false);
                    if (k is null) continue;
                    var display = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(display)) continue;
                    var size = k.GetValue("EstimatedSize") is int kb ? kb * 1024L : 0L;
                    list.Add(new InstalledProgramInfo
                    {
                        DisplayName = display.Trim(),
                        Publisher = k.GetValue("Publisher") as string,
                        DisplayVersion = k.GetValue("DisplayVersion") as string,
                        InstallLocation = (k.GetValue("InstallLocation") as string)?.Trim().Trim('"'),
                        UninstallString = k.GetValue("UninstallString") as string,
                        EstimatedSizeBytes = size,
                        IsSystemComponent = k.GetValue("SystemComponent") is int sc && sc == 1,
                        IsWindowsInstaller = k.GetValue("WindowsInstaller") is int wi && wi == 1,
                        PerUser = perUser,
                        RegistryKey = $"{hive}\\{UninstallKey}\\{name}",
                    });
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
    }
}
