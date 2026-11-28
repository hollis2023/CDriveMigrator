using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CDriveMigrator.Core.Migration;

/// <summary>robocopy /UNILOG 中解析出的一个失败文件。</summary>
public sealed record RobocopyFailedFile(string Path, int ErrorCode, string? Hex, string? Reason);

/// <summary>
/// 解码 robocopy 控制台输出（中文 Windows 为 OEM 代码页，如 936/GBK，不能当 UTF-8 读），
/// 并解析 /UNILOG（UTF-16）日志中的失败文件行。
/// </summary>
public static class RobocopyLog
{
    // 2026/11/12 12:00:00 ERROR 32 (0x00000020) Copying File C:\path
    // 2026/11/12 12:00:00 错误 32 (0x00000020) 正在复制文件 C:\path
    private static readonly Regex ErrorLine = new(
        @"(?:ERROR|错误)\s+(\d+)\s+\((0x[0-9A-Fa-f]+)\)\s+.*?(?:(?:[A-Za-z]:\\|\\\\)[^\r\n]+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static void EnsureCodePagesRegistered() =>
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>控制台 OEM 代码页编码。测试可传入明确的代码页（如 936）。</summary>
    public static Encoding GetOemEncoding(int? codePage = null)
    {
        EnsureCodePagesRegistered();
        var cp = codePage ?? TryGetOemCodePage() ?? 936;
        return Encoding.GetEncoding(cp);
    }

    public static string DecodeOem(byte[] bytes, int? codePage = null) =>
        GetOemEncoding(codePage).GetString(bytes);

    /// <summary>读取 robocopy /UNILOG 生成的 Unicode（UTF-16）日志文本。</summary>
    public static string ReadUnilogText(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0)
            return Encoding.Unicode.GetString(bytes);
        return Encoding.Unicode.GetString(bytes);
    }

    public static string ReadUnilogFile(string path) => ReadUnilogText(File.ReadAllBytes(path));

    public static IReadOnlyList<RobocopyFailedFile> ParseUnilog(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<RobocopyFailedFile>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var list = new List<RobocopyFailedFile>();
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var m = ErrorLine.Match(line);
            if (!m.Success) continue;
            var code = int.Parse(m.Groups[1].Value);
            var hex = m.Groups[2].Value;
            var path = ExtractPath(line);
            if (string.IsNullOrEmpty(path)) continue;
            string? reason = null;
            if (i + 1 < lines.Length)
            {
                var next = lines[i + 1].Trim();
                if (next.Length > 0 && !ErrorLine.IsMatch(next) && !next.StartsWith("----", StringComparison.Ordinal)
                    && !next.StartsWith("----", StringComparison.Ordinal))
                    reason = next;
            }
            list.Add(new RobocopyFailedFile(path, code, hex, reason));
        }
        return list;
    }

    public static IReadOnlyList<RobocopyFailedFile> ParseUnilogFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Array.Empty<RobocopyFailedFile>();
        try { return ParseUnilog(ReadUnilogFile(path)); }
        catch { return Array.Empty<RobocopyFailedFile>(); }
    }

    /// <summary>最多列出 10 个失败路径及 Windows 错误说明，并在浏览器配置文件失败时给出退出提示。</summary>
    public static string FormatFailure(int exitCode, IReadOnlyList<RobocopyFailedFile> failures, string? consoleTail = null, int maxFiles = 10)
    {
        var sb = new StringBuilder();
        sb.Append($"复制失败（robocopy 退出码 {exitCode}）");
        if (failures.Count > 0)
        {
            sb.Append($"，{failures.Count} 个文件失败：");
            foreach (var f in failures.Take(maxFiles))
            {
                var reason = FirstNonEmpty(f.Reason, WindowsErrorText(f.ErrorCode));
                sb.Append("\n  • ").Append(f.Path);
                sb.Append("（错误 ").Append(f.ErrorCode);
                if (!string.IsNullOrEmpty(f.Hex)) sb.Append(' ').Append(f.Hex);
                if (!string.IsNullOrEmpty(reason)) sb.Append('：').Append(reason);
                sb.Append('）');
            }
            if (failures.Count > maxFiles)
                sb.Append("\n  ……等 ").Append(failures.Count).Append(" 个");
        }
        else if (!string.IsNullOrWhiteSpace(consoleTail))
            sb.Append('：').Append(consoleTail.Trim());

        var hint = BrowserExitHint(failures.Select(f => f.Path));
        if (!string.IsNullOrEmpty(hint))
            sb.Append('\n').Append(hint);
        return sb.ToString();
    }

    public static string? BrowserExitHint(IEnumerable<string> paths)
    {
        var chrome = false;
        var edge = false;
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p)) continue;
            if (p.Contains(@"\Google\Chrome", StringComparison.OrdinalIgnoreCase) ||
                p.Contains(@"\Google\", StringComparison.OrdinalIgnoreCase) ||
                IsBrowserProfileFile(p))
            {
                if (p.Contains(@"\Microsoft\Edge", StringComparison.OrdinalIgnoreCase) ||
                    p.Contains(@"\Edge\", StringComparison.OrdinalIgnoreCase))
                    edge = true;
                else
                    chrome = true;
            }
            if (p.Contains(@"\Microsoft\Edge", StringComparison.OrdinalIgnoreCase))
                edge = true;
        }
        if (chrome && !edge) return "请彻底退出 Chrome（含后台运行）后重试";
        if (edge && !chrome) return "请彻底退出 Edge（含后台运行）后重试";
        if (chrome && edge) return "请彻底退出 Chrome（含后台运行）后重试";
        return null;
    }

    public static bool IsBrowserProfileFile(string path)
    {
        var name = path.Replace('/', '\\');
        var file = name.Contains('\\') ? name[(name.LastIndexOf('\\') + 1)..] : name;
        if (file.Equals("Cookies", StringComparison.OrdinalIgnoreCase) ||
            file.Equals("Preferences", StringComparison.OrdinalIgnoreCase) ||
            file.Equals("Secure Preferences", StringComparison.OrdinalIgnoreCase) ||
            file.Equals("Local State", StringComparison.OrdinalIgnoreCase) ||
            file.Contains("User Data", StringComparison.OrdinalIgnoreCase))
            return true;
        return name.Contains(@"\User Data\", StringComparison.OrdinalIgnoreCase)
            || name.Contains(@"\EBWebView\", StringComparison.OrdinalIgnoreCase);
    }

    public static string WindowsErrorText(int code) => code switch
    {
        2 => "系统找不到指定的文件",
        3 => "系统找不到指定的路径",
        5 => "拒绝访问",
        19 => "媒体受写保护",
        21 => "设备未就绪",
        32 => "另一个程序正在使用此文件，进程无法访问",
        33 => "另一个程序已锁定文件的一部分，进程无法访问",
        53 => "找不到网络路径",
        80 => "文件已存在",
        87 => "参数错误",
        112 => "磁盘空间不足",
        183 => "当文件已存在时，无法创建该文件",
        _ => $"Windows 错误 {code}",
    };

    private static string? ExtractPath(string line)
    {
        var idx = line.IndexOf(@":\", StringComparison.Ordinal);
        if (idx >= 1 && char.IsLetter(line[idx - 1]))
            return line[(idx - 1)..].Trim();
        idx = line.IndexOf(@"\\", StringComparison.Ordinal);
        if (idx >= 0) return line[idx..].Trim();
        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v;
        return null;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private static int? TryGetOemCodePage()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var cp = (int)GetOEMCP();
            return cp > 0 ? cp : null;
        }
        catch { return null; }
    }
}
