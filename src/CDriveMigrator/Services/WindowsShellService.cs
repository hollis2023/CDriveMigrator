using System.Diagnostics;
using System.IO;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Services;

public sealed class WindowsShellService : IShellService
{
    public bool PathExists(string path)
    {
        try { return Directory.Exists(path) || File.Exists(path); }
        catch { return false; }
    }

    public bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    public void OpenFolder(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            ArgumentList = { path },
            UseShellExecute = true,
        });
    }

    public void SelectInExplorer(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            Arguments = "/select,\"" + path + "\"",
            UseShellExecute = true,
        });
    }
}
