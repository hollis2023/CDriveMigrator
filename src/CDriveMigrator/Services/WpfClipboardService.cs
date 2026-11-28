using System.Windows;
using CDriveMigrator.Core.Paths;

namespace CDriveMigrator.Services;

/// <summary>
/// 写入系统剪贴板。Clipboard.SetText 在其他程序占用剪贴板时会抛出 CLIPBRD_E_CANT_OPEN，
/// 因此最多重试 5 次、间隔 100ms；仍失败则返回 false，由调用方给出非致命提示。
/// </summary>
public sealed class WpfClipboardService : IClipboardService
{
    public const int RetryCount = 5;
    public const int RetryDelayMs = 100;

    public bool TrySetText(string text)
    {
        for (var i = 0; i < RetryCount; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch
            {
                if (i == RetryCount - 1) return false;
                Thread.Sleep(RetryDelayMs);
            }
        }
        return false;
    }
}
