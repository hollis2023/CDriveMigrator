using System.Collections;

namespace CDriveMigrator.Core.Paths;

/// <summary>可提供源路径、以及可选目标路径的列表项（扫描项、计划项、已迁移记录）。</summary>
public interface IPathCopyItem
{
    string? CopySourcePath { get; }
    string? CopyTargetPath { get; }
}

/// <summary>简单的源/目标路径对，便于命令参数与单元测试。</summary>
public sealed record PathCopyPair(string? CopySourcePath, string? CopyTargetPath) : IPathCopyItem;

public static class PathCopyFormatter
{
    public const string Arrow = " -> ";

    public static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    public static IReadOnlyList<IPathCopyItem> Normalize(IEnumerable<IPathCopyItem>? items) =>
        items is null ? Array.Empty<IPathCopyItem>() : items.Where(i => i is not null).ToList();

    /// <summary>复制源路径：每项一行，跳过空源。</summary>
    public static string FormatSources(IEnumerable<IPathCopyItem> items) =>
        JoinLines(Normalize(items).Select(i => i.CopySourcePath).Where(HasText)!);

    /// <summary>复制目标路径：每项一行，跳过空目标。</summary>
    public static string FormatTargets(IEnumerable<IPathCopyItem> items) =>
        JoinLines(Normalize(items).Select(i => i.CopyTargetPath).Where(HasText)!);

    /// <summary>复制源和目标：每项一行「源 -> 目标」；没有目标时只写源。</summary>
    public static string FormatSourceAndTarget(IEnumerable<IPathCopyItem> items)
    {
        var lines = new List<string>();
        foreach (var i in Normalize(items))
        {
            var source = i.CopySourcePath ?? "";
            var target = i.CopyTargetPath ?? "";
            if (!HasText(source) && !HasText(target)) continue;
            lines.Add(HasText(target) ? (HasText(source) ? source + Arrow + target : target) : source);
        }
        return JoinLines(lines);
    }

    /// <summary>
    /// Ctrl+C：有目标时为「源 + Tab + 目标」，否则只复制源。多选时一行一项。
    /// 便于粘贴到表格；没有源、只有目标时写目标。
    /// </summary>
    public static string FormatStandard(IEnumerable<IPathCopyItem> items)
    {
        var lines = new List<string>();
        foreach (var i in Normalize(items))
        {
            var source = i.CopySourcePath ?? "";
            var target = i.CopyTargetPath ?? "";
            if (!HasText(source) && !HasText(target)) continue;
            if (HasText(source) && HasText(target)) lines.Add(source + "\t" + target);
            else lines.Add(HasText(source) ? source : target);
        }
        return JoinLines(lines);
    }

    private static string JoinLines(IEnumerable<string> lines) => string.Join(Environment.NewLine, lines);
}

public interface IClipboardService
{
    /// <summary>写入剪贴板。实现应在被占用时重试；全部失败时返回 false，不得抛出。</summary>
    bool TrySetText(string text);
}

public interface IShellService
{
    bool PathExists(string path);
    bool IsReparsePoint(string path);
    /// <summary>打开文件夹本身（explorer "path"）。</summary>
    void OpenFolder(string path);
    /// <summary>在资源管理器中定位并选中该项（explorer /select,"path"）。</summary>
    void SelectInExplorer(string path);
}

/// <summary>路径复制与在资源管理器中打开。命令可执行性与格式化均可单测；剪贴板与外壳通过接口注入。</summary>
public sealed class PathCopyActions
{
    public const string CopiedStatus = "已复制";
    public const string ClipboardFailedStatus = "复制失败：剪贴板正被其他程序占用，请稍后再试";
    public const string NothingToCopyStatus = "没有可复制的路径";

    private readonly IClipboardService _clipboard;
    private readonly IShellService _shell;
    private readonly Action<string> _setStatus;

    public PathCopyActions(IClipboardService clipboard, IShellService shell, Action<string> setStatus)
    {
        _clipboard = clipboard;
        _shell = shell;
        _setStatus = setStatus;
    }

    public IShellService Shell => _shell;

    public static IReadOnlyList<IPathCopyItem> Coerce(object? parameter)
    {
        if (parameter is IPathCopyItem one) return new[] { one };
        if (parameter is IEnumerable<IPathCopyItem> typed) return NormalizeList(typed);
        if (parameter is IEnumerable raw) return raw.OfType<IPathCopyItem>().ToList();
        return Array.Empty<IPathCopyItem>();
    }

    private static IReadOnlyList<IPathCopyItem> NormalizeList(IEnumerable<IPathCopyItem> items) =>
        items as IReadOnlyList<IPathCopyItem> ?? items.Where(i => i is not null).ToList();

    public bool CanCopySource(object? parameter) => Coerce(parameter).Any(i => PathCopyFormatter.HasText(i.CopySourcePath));
    public void CopySource(object? parameter) => TryCopy(PathCopyFormatter.FormatSources(Coerce(parameter)), out _);

    public bool CanCopyTarget(object? parameter) => Coerce(parameter).Any(i => PathCopyFormatter.HasText(i.CopyTargetPath));
    public void CopyTarget(object? parameter) => TryCopy(PathCopyFormatter.FormatTargets(Coerce(parameter)), out _);

    public bool CanCopySourceAndTarget(object? parameter) =>
        Coerce(parameter).Any(i => PathCopyFormatter.HasText(i.CopySourcePath) || PathCopyFormatter.HasText(i.CopyTargetPath));
    public void CopySourceAndTarget(object? parameter) => TryCopy(PathCopyFormatter.FormatSourceAndTarget(Coerce(parameter)), out _);

    public bool CanCopyStandard(object? parameter) => CanCopySourceAndTarget(parameter);
    public void CopyStandard(object? parameter) => TryCopy(PathCopyFormatter.FormatStandard(Coerce(parameter)), out _);

    public bool CanOpenSource(object? parameter) => Coerce(parameter).Any(i => Exists(i.CopySourcePath));
    public void OpenSource(object? parameter)
    {
        foreach (var i in Coerce(parameter))
            OpenPath(i.CopySourcePath, treatJunctionAsFolder: true);
    }

    public bool CanOpenTarget(object? parameter) => Coerce(parameter).Any(i => Exists(i.CopyTargetPath));
    public void OpenTarget(object? parameter)
    {
        foreach (var i in Coerce(parameter))
            OpenPath(i.CopyTargetPath, treatJunctionAsFolder: false);
    }

    /// <summary>把任意文本写入剪贴板（结果对话框的「复制全部」等）。</summary>
    public bool TryCopy(string text, out string status)
    {
        if (string.IsNullOrEmpty(text))
        {
            status = NothingToCopyStatus;
            _setStatus(status);
            return false;
        }
        var ok = _clipboard.TrySetText(text);
        status = ok ? CopiedStatus : ClipboardFailedStatus;
        _setStatus(status);
        return ok;
    }

    public void CopyText(string text) => TryCopy(text, out _);

    private bool Exists(string? path) => PathCopyFormatter.HasText(path) && _shell.PathExists(path!);

    private void OpenPath(string? path, bool treatJunctionAsFolder)
    {
        if (!Exists(path)) return;
        if (treatJunctionAsFolder && _shell.IsReparsePoint(path!))
            _shell.OpenFolder(path!);
        else
            _shell.SelectInExplorer(path!);
    }
}
