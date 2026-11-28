using System.Runtime.Versioning;

namespace CDriveMigrator.Core.Planning;

public enum DriveKind { Fixed, Removable, Network, CDRom, Ram, NoRootDirectory, Unknown }

public sealed record DriveFacts(string Root, bool IsReady, DriveKind Kind, string FileSystem, long FreeBytes);

/// <summary>计划校验所需的文件系统事实。生产用 <see cref="RealPlanEnvironment"/>，测试用假实现。</summary>
public interface IPlanEnvironment
{
    bool DirectoryExists(string path);
    bool FileExists(string path);
    bool IsReparsePoint(string path);
    bool IsDirectoryEmpty(string path);
    DriveFacts? GetDrive(string driveRoot);
}

[SupportedOSPlatform("windows")]
public sealed class RealPlanEnvironment : IPlanEnvironment
{
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool FileExists(string path) => File.Exists(path);
    public bool IsReparsePoint(string path) => Scanning.DirectorySizer.IsReparsePoint(path);

    public bool IsDirectoryEmpty(string path)
    {
        try { return !Directory.EnumerateFileSystemEntries(path).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public DriveFacts? GetDrive(string driveRoot)
    {
        try
        {
            var d = new DriveInfo(driveRoot);
            var kind = d.DriveType switch
            {
                DriveType.Fixed => DriveKind.Fixed,
                DriveType.Removable => DriveKind.Removable,
                DriveType.Network => DriveKind.Network,
                DriveType.CDRom => DriveKind.CDRom,
                DriveType.Ram => DriveKind.Ram,
                DriveType.NoRootDirectory => DriveKind.NoRootDirectory,
                _ => DriveKind.Unknown,
            };
            if (!d.IsReady) return new DriveFacts(driveRoot, false, kind, "", 0);
            return new DriveFacts(driveRoot, true, kind, d.DriveFormat, d.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
