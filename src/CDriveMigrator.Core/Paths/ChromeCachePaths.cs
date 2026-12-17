namespace CDriveMigrator.Core.Paths;

internal enum ChromeCacheKind { Http, Website }

internal static class ChromeCachePaths
{
    internal static string UserData(KnownRoots roots) =>
        WinPath.Combine(roots.LocalAppData, "Google", "Chrome", "User Data");

    internal static bool IsProfile(string name) =>
        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase) &&
         name.Length > 8 && name.Skip(8).All(c => c is >= '0' and <= '9'));

    internal static ChromeCacheKind? Identify(string path, KnownRoots roots)
    {
        var parts = WinPath.RelativeSegments(path, UserData(roots));
        if (parts.Count < 2 || !IsProfile(parts[0])) return null;
        if (parts.Count == 2 && Equal(parts[1], "Cache")) return ChromeCacheKind.Http;
        return parts.Count == 3 && Equal(parts[1], "Service Worker") && Equal(parts[2], "CacheStorage")
            ? ChromeCacheKind.Website : null;
    }

    internal static bool HasLinkedParent(string path, Func<string, bool> isLink) =>
        FindLinkedParent(path, isLink) is not null;

    internal static string? FindLinkedParent(string path, Func<string, bool> isLink)
    {
        var parent = WinPath.Normalize(path).TrimEnd('\\');
        for (int i = parent.LastIndexOf('\\'); i > 2; i = parent.LastIndexOf('\\'))
        {
            parent = parent[..i];
            if (isLink(parent)) return parent;
        }
        return null;
    }

    private static bool Equal(string left, string right) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
