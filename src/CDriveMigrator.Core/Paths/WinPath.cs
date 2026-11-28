namespace CDriveMigrator.Core.Paths;

/// <summary>
/// 以 Windows 语义处理路径字符串（大小写不敏感、\ 与 / 等价），不访问文件系统，
/// 因此可以在 Linux 上做单元测试。
/// </summary>
public static class WinPath
{
    /// <summary>规范化：统一为反斜杠、合并重复分隔符、去掉末尾分隔符（盘符根保留 "C:\"）、解析 . 与 ..。</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var p = path.Trim().Replace('/', '\\');

        // 去掉 \\?\ 前缀（长路径前缀）
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) && p.Length > 4 && !p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            p = p[4..];

        // 联接重解析数据中的 NT 前缀 \??\
        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p[4..];

        bool unc = p.StartsWith(@"\\", StringComparison.Ordinal);
        var parts = p.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                // 不允许越过盘符根
                if (stack.Count > 1) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        if (stack.Count == 0) return unc ? @"\\" : string.Empty;

        // 盘符大写
        if (!unc && stack[0].Length == 2 && stack[0][1] == ':')
            stack[0] = char.ToUpperInvariant(stack[0][0]) + ":";

        var joined = string.Join('\\', stack);
        if (unc) return @"\\" + joined;
        if (stack.Count == 1 && joined.EndsWith(':')) return joined + "\\";
        return joined;
    }

    public static bool EqualsPath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>child 是否等于 parent 或位于 parent 之下。</summary>
    public static bool IsSameOrUnder(string child, string parent)
    {
        var c = Normalize(child);
        var p = Normalize(parent);
        if (p.Length == 0 || c.Length == 0) return false;
        if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = p.EndsWith('\\') ? p : p + "\\";
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>child 严格位于 parent 之下（不含相等）。</summary>
    public static bool IsStrictlyUnder(string child, string parent) =>
        IsSameOrUnder(child, parent) && !EqualsPath(child, parent);

    /// <summary>返回盘符根，例如 "C:\"；UNC 或无盘符返回 null。</summary>
    public static string? GetDriveRoot(string path)
    {
        var n = Normalize(path);
        if (n.Length >= 2 && char.IsLetter(n[0]) && n[1] == ':') return char.ToUpperInvariant(n[0]) + @":\";
        return null;
    }

    public static bool IsUnc(string path) => Normalize(path).StartsWith(@"\\", StringComparison.Ordinal);

    public static bool IsDriveRoot(string path)
    {
        var n = Normalize(path);
        return n.Length == 3 && n[1] == ':' && n[2] == '\\';
    }

    public static bool IsFullyQualified(string path)
    {
        var n = Normalize(path);
        return GetDriveRoot(n) != null && n.Length >= 3;
    }

    public static string Combine(params string[] parts)
    {
        var filtered = parts.Where(s => !string.IsNullOrEmpty(s)).Select(s => s.Replace('/', '\\').Trim('\\'));
        var first = parts.FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? string.Empty;
        var joined = string.Join('\\', filtered);
        if (first.StartsWith(@"\\")) joined = @"\\" + joined;
        return Normalize(joined);
    }

    /// <summary>最后一段名称。</summary>
    public static string GetName(string path)
    {
        var n = Normalize(path);
        var idx = n.LastIndexOf('\\');
        return idx >= 0 ? n[(idx + 1)..] : n;
    }

    /// <summary>相对于 parent 的路径段（child 必须位于 parent 下）。</summary>
    public static IReadOnlyList<string> RelativeSegments(string child, string parent)
    {
        if (!IsSameOrUnder(child, parent)) return Array.Empty<string>();
        var c = Normalize(child);
        var p = Normalize(parent).TrimEnd('\\');
        var rest = c.Length > p.Length ? c[(p.Length)..].Trim('\\') : string.Empty;
        return rest.Length == 0 ? Array.Empty<string>() : rest.Split('\\');
    }

    /// <summary>不适合交给 cmd/mklink 或易混淆的字符（MVP 直接拒绝而不是尝试转义）。</summary>
    public static bool ContainsUnsafeShellChars(string path) =>
        path.IndexOfAny(new[] { '%', '"', '\r', '\n', '\0', '|', '<', '>', '*', '?' }) >= 0;
}
