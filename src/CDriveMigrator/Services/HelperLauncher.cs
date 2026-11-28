using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CDriveMigrator.Core.Jobs;

namespace CDriveMigrator.Services;

public sealed class HelperCancelledException() : Exception("用户在 UAC 提示中取消了提权，未执行任何操作。");

/// <summary>
/// 启动管理员 Helper：写入一次性任务文件 → 以标准方式启动（UAC 同意框由 Helper 的 manifest 触发）→ 跟踪进度日志 → 读取结果。
/// </summary>
public sealed class HelperLauncher
{
    public async Task<HelperResult> RunAsync(HelperJob job, Action<string> onProgressLine, CancellationToken ct = default)
    {
        if (!File.Exists(AppPaths.HelperExe))
            throw new FileNotFoundException("找不到管理员组件 CDriveMigrator.Helper.exe，请重新安装。", AppPaths.HelperExe);

        var (jobPath, hash) = JobFiles.WriteJob(AppPaths.JobsDir, job);
        var jobDir = Path.GetDirectoryName(jobPath)!;
        var progressPath = Path.Combine(jobDir, JobFiles.ProgressFileName);
        var resultPath = Path.Combine(jobDir, JobFiles.ResultFileName);

        var psi = new ProcessStartInfo(AppPaths.HelperExe)
        {
            UseShellExecute = true, // 让 Windows 根据 manifest 弹出 UAC
            Arguments = $"--job \"{jobPath}\" --sha256 {hash}",
            WorkingDirectory = AppContext.BaseDirectory,
        };

        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            throw new HelperCancelledException();
        }
        if (p is null) throw new InvalidOperationException("无法启动管理员组件");

        long offset = 0;
        using (p)
        {
            while (!p.HasExited)
            {
                offset = Tail(progressPath, offset, onProgressLine);
                await Task.Delay(400, ct).ConfigureAwait(false);
            }
            Tail(progressPath, offset, onProgressLine);
        }

        if (!File.Exists(resultPath))
            return new HelperResult { JobId = job.JobId, Success = false, Error = "管理员组件未返回结果（可能被关闭或被安全软件阻止）。详见 " + progressPath };
        return JobFiles.Deserialize<HelperResult>(await File.ReadAllTextAsync(resultPath, ct).ConfigureAwait(false))
               ?? new HelperResult { JobId = job.JobId, Success = false, Error = "结果文件无法解析" };
    }

    private static long Tail(string path, long offset, Action<string> onLine)
    {
        if (!File.Exists(path)) return offset;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= offset) return offset;
            fs.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);
            var text = reader.ReadToEnd();
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0) return offset;
            foreach (var line in text[..lastNewline].Split('\n'))
                if (line.Trim().Length > 0) onLine(line.TrimEnd('\r'));
            return offset + System.Text.Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);
        }
        catch (IOException)
        {
            return offset;
        }
    }
}
