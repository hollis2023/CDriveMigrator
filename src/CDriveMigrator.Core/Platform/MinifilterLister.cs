using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CDriveMigrator.Core.Migration;

namespace CDriveMigrator.Core.Platform;

/// <summary>
/// 只读枚举已加载的文件系统微型筛选器名称（FilterFindFirst / FilterFindNext）。
/// 仅作诊断提示，不加载、卸载、附加或更改任何筛选器。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MinifilterLister : IMinifilterLister
{
    private const int FilterFullInformation = 0;
    private const int ErrorNoMoreItems = unchecked((int)0x80070103);
    private const int ErrorInsufficientBuffer = unchecked((int)0x8007007A);

    public IReadOnlyList<string> ListLoadedFilters()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<string>();
        var names = new List<string>();
        try
        {
            var bufSize = 16 * 1024;
            var buf = Marshal.AllocHGlobal(bufSize);
            var find = IntPtr.Zero;
            try
            {
                int hr;
                while (true)
                {
                    hr = FilterFindFirst(FilterFullInformation, buf, bufSize, out int needed, out find);
                    if (hr == ErrorInsufficientBuffer && needed > bufSize && needed < 1024 * 1024)
                    {
                        Marshal.FreeHGlobal(buf);
                        bufSize = needed + 256;
                        buf = Marshal.AllocHGlobal(bufSize);
                        continue;
                    }
                    break;
                }
                if (hr == ErrorNoMoreItems) return names;
                if (hr < 0) return names;
                CollectNames(buf, names);

                while (true)
                {
                    hr = FilterFindNext(find, FilterFullInformation, buf, bufSize, out int needed);
                    if (hr == ErrorInsufficientBuffer && needed > bufSize && needed < 1024 * 1024)
                    {
                        Marshal.FreeHGlobal(buf);
                        bufSize = needed + 256;
                        buf = Marshal.AllocHGlobal(bufSize);
                        continue;
                    }
                    if (hr == ErrorNoMoreItems || hr < 0) break;
                    CollectNames(buf, names);
                }
            }
            finally
            {
                if (find != IntPtr.Zero)
                {
                    try { FilterFindClose(find); } catch { /* 忽略关闭失败 */ }
                }
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            // 诊断失败不影响迁移
        }
        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// FILTER_FULL_INFORMATION：NextEntryOffset(4) FrameID(4) NumberOfInstances(4) FilterNameLength(2) FilterNameBuffer[]。
    /// 可能一条缓冲里有多个条目。
    /// </summary>
    private static void CollectNames(IntPtr buf, List<string> names)
    {
        int offset = 0;
        for (int guard = 0; guard < 64; guard++)
        {
            var next = Marshal.ReadInt32(buf, offset);
            var nameLenBytes = (ushort)Marshal.ReadInt16(buf, offset + 12);
            if (nameLenBytes > 0 && nameLenBytes < 2048 && (nameLenBytes % 2) == 0)
            {
                var name = Marshal.PtrToStringUni(IntPtr.Add(buf, offset + 14), nameLenBytes / 2);
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name.TrimEnd('\0').Trim());
            }
            if (next <= 0) break;
            offset += next;
        }
    }

    [DllImport("fltlib.dll", CharSet = CharSet.Unicode)]
    private static extern int FilterFindFirst(int dwInformationClass, IntPtr lpBuffer, int dwBufferSize, out int lpBytesReturned, out IntPtr lpFilterFind);

    [DllImport("fltlib.dll", CharSet = CharSet.Unicode)]
    private static extern int FilterFindNext(IntPtr hFilterFind, int dwInformationClass, IntPtr lpBuffer, int dwBufferSize, out int lpBytesReturned);

    [DllImport("fltlib.dll")]
    private static extern int FilterFindClose(IntPtr hFilterFind);
}
