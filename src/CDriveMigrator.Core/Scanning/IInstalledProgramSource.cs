using CDriveMigrator.Core.Models;

namespace CDriveMigrator.Core.Scanning;

public interface IInstalledProgramSource
{
    IReadOnlyList<InstalledProgramInfo> GetInstalledPrograms();
}

public sealed class EmptyInstalledProgramSource : IInstalledProgramSource
{
    public static readonly EmptyInstalledProgramSource Instance = new();
    public IReadOnlyList<InstalledProgramInfo> GetInstalledPrograms() => Array.Empty<InstalledProgramInfo>();
}
