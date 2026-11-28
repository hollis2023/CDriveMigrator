using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CDriveMigrator.Core.Cleanup;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Jobs;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobKind { Migrate, Restore, DeleteBackup, AdminCleanup }

/// <summary>
/// 主程序（普通权限）→ 管理员 Helper 的任务文件。
/// 通信方式：主程序把 job.json 写到 %LOCALAPPDATA%\CDriveMigrator\jobs\{id}\，
/// 以"--job 路径 --sha256 哈希"启动 Helper（UAC 由 Helper 的 manifest 触发），
/// Helper 校验哈希后执行，进度写 progress.log，结果写 result.json，然后退出。
/// </summary>
public sealed record HelperJob
{
    public const int CurrentSchema = 1;
    public int SchemaVersion { get; init; } = CurrentSchema;
    public Guid JobId { get; init; } = Guid.NewGuid();
    public JobKind Kind { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    /// <summary>发起任务的用户环境（Helper 可能以另一个管理员账户运行，需要用发起者的用户目录评估风险）。</summary>
    public required KnownRoots Roots { get; init; }
    public string RequestedBy { get; init; } = Environment.UserName;
    /// <summary>用户在 UI 中已确认执行（Helper 拒绝未确认的任务）。</summary>
    public bool ConfirmedByUser { get; init; }

    public MigrationPlan? Plan { get; init; }
    public IReadOnlyList<MigrationRecordRef>? Records { get; init; }
    public bool DeleteTargetAfterRestore { get; init; }
    public MigrationOptions? Options { get; init; }
    /// <summary>AdminCleanup：只传类别 ID，路径由 Helper 自己按目录表生成，不接受任意路径。</summary>
    public IReadOnlyList<string>? CleanupCategoryIds { get; init; }
    /// <summary>删除备份时，用户已确认安全检查警告，允许在联接/大小校验未完全通过的情况下删除。</summary>
    public bool ForceDeleteBackup { get; init; }
}

public sealed record HelperResult
{
    public Guid JobId { get; init; }
    public bool Success { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<ItemResult> Items { get; init; } = Array.Empty<ItemResult>();
    public CleanupResult? Cleanup { get; init; }
    public DateTime FinishedUtc { get; init; } = DateTime.UtcNow;
}

public static class JobFiles
{
    public const string JobFileName = "job.json";
    public const string ResultFileName = "result.json";
    public const string ProgressFileName = "progress.log";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Json);

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>写入任务文件并返回其哈希（作为 Helper 命令行参数传递，防止启动后被替换）。</summary>
    public static (string JobPath, string Hash) WriteJob(string jobsRoot, HelperJob job)
    {
        var dir = Path.Combine(jobsRoot, job.JobId.ToString("N"));
        Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(Serialize(job));
        var path = Path.Combine(dir, JobFileName);
        File.WriteAllBytes(path, bytes);
        return (path, Sha256Hex(bytes));
    }

    /// <summary>Helper 侧：读取并校验任务文件。一次性读入内存，之后只使用内存副本。</summary>
    public static HelperJob ReadAndVerify(string jobPath, string expectedHash)
    {
        if (!string.Equals(Path.GetFileName(jobPath), JobFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("任务文件名不正确");
        var dirName = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(jobPath)) ?? "");
        var parentName = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(jobPath)) ?? "") ?? "");
        if (!Guid.TryParseExact(dirName, "N", out _) || !string.Equals(parentName, "jobs", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("任务文件不在预期的 jobs\\{id} 目录中");

        var bytes = File.ReadAllBytes(jobPath);
        if (!string.Equals(Sha256Hex(bytes), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("任务文件哈希不匹配（文件在提交后被修改），拒绝执行");
        var job = Deserialize<HelperJob>(System.Text.Encoding.UTF8.GetString(bytes)) ?? throw new InvalidDataException("任务文件为空");
        if (job.SchemaVersion != HelperJob.CurrentSchema) throw new InvalidDataException("任务文件版本不受支持");
        if (!job.ConfirmedByUser) throw new InvalidDataException("任务未经用户确认");
        if (DateTime.UtcNow - job.CreatedUtc > TimeSpan.FromMinutes(30)) throw new InvalidDataException("任务已过期（超过 30 分钟），请在主程序中重新发起");
        return job;
    }

    /// <summary>校验任务中发起者的目录表是否与 Helper 所在系统一致（防止伪造 Windows/Program Files 位置）。</summary>
    public static void ValidateRoots(KnownRoots requested, KnownRoots helperEnv)
    {
        void Same(string a, string b, string name)
        {
            if (!WinPath.EqualsPath(a, b)) throw new InvalidDataException($"任务中的 {name} 与本机不一致");
        }
        Same(requested.SystemDrive, helperEnv.SystemDrive, "系统盘");
        Same(requested.WindowsDir, helperEnv.WindowsDir, "Windows 目录");
        Same(requested.ProgramFiles, helperEnv.ProgramFiles, "Program Files");
        Same(requested.ProgramFilesX86, helperEnv.ProgramFilesX86, "Program Files (x86)");
        Same(requested.ProgramData, helperEnv.ProgramData, "ProgramData");
        if (!WinPath.IsStrictlyUnder(requested.UserProfile, helperEnv.UsersRoot)) throw new InvalidDataException("用户目录不在 Users 下");
        if (!WinPath.IsStrictlyUnder(requested.LocalAppData, requested.UserProfile)) throw new InvalidDataException("LocalAppData 不在用户目录下");
        if (!WinPath.IsStrictlyUnder(requested.RoamingAppData, requested.UserProfile)) throw new InvalidDataException("AppData 不在用户目录下");
    }
}
