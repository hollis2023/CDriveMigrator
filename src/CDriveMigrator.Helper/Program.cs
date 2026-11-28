using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using CDriveMigrator.Core.Cleanup;
using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Platform;
using CDriveMigrator.Core.Risk;
using CDriveMigrator.Core.Scanning;

namespace CDriveMigrator.Helper;

/// <summary>
/// 管理员 Helper：只做 复制 / 改名 / 建联接 / 回滚 / 删除备份 / Windows\Temp 清理。
/// - 只接受主程序生成、且哈希匹配的一次性任务文件；
/// - 窗口可见，执行完自动退出；不常驻、不创建服务/计划任务/自启动项、不修改引导配置。
/// </summary>
internal static class Program
{
    private const int ExitOk = 0, ExitFailed = 1, ExitBadArgs = 2, ExitBusy = 3;

    private static int Main(string[] args)
    {
        DisableQuickEdit();
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var asm = Assembly.GetExecutingAssembly();
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "0.0";
        Console.Title = $"C盘迁移助手 - 管理员操作 v{version}（请勿关闭）";
        Console.WriteLine($"C盘迁移助手 管理员操作组件 v{version}");
        Console.WriteLine("本窗口执行你在主程序中确认的操作，完成后会自动关闭。");
        Console.WriteLine(new string('-', 60));

        string? jobPath = null, hash = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--job") jobPath = args[i + 1];
            if (args[i] == "--sha256") hash = args[i + 1];
        }
        if (jobPath is null || hash is null)
        {
            Console.WriteLine("用法：CDriveMigrator.Helper.exe --job <job.json> --sha256 <hash>");
            Console.WriteLine("此程序由主程序自动调用，无需手动运行。");
            Pause(5);
            return ExitBadArgs;
        }

        using var mutex = new Mutex(false, @"Global\CDriveMigrator.Helper.SingleInstance");
        if (!mutex.WaitOne(0))
        {
            Console.WriteLine("已有一个管理员任务在运行。");
            return ExitBusy;
        }

        var jobDir = Path.GetDirectoryName(Path.GetFullPath(jobPath))!;
        var fileLog = new FileLog(Path.Combine(jobDir, JobFiles.ProgressFileName));
        var log = new CompositeLog(fileLog, new ConsoleLog());
        HelperResult result;
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("未以管理员身份运行");

            var job = JobFiles.ReadAndVerify(jobPath, hash);
            var localRoots = KnownRoots.FromEnvironment();
            JobFiles.ValidateRoots(job.Roots, localRoots);
            log.Info($"任务 {job.JobId:N} 类型 {job.Kind}，发起用户 {job.RequestedBy}，执行账户 {Environment.UserName}");

            result = job.Kind switch
            {
                JobKind.Migrate => RunMigrate(job, jobDir, log),
                JobKind.Restore => RunRecords(job, jobDir, log, restore: true),
                JobKind.DeleteBackup => RunRecords(job, jobDir, log, restore: false),
                JobKind.AdminCleanup => RunAdminCleanup(job, localRoots, log),
                _ => throw new InvalidDataException("未知任务类型"),
            };
        }
        catch (Exception ex)
        {
            log.Error("任务失败：" + ex.Message);
            result = new HelperResult { Success = false, Error = ex.Message };
        }

        try
        {
            var resultPath = Path.Combine(jobDir, JobFiles.ResultFileName);
            File.WriteAllText(resultPath + ".tmp", JobFiles.Serialize(result));
            File.Move(resultPath + ".tmp", resultPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine("写入结果失败：" + ex.Message);
        }

        Console.WriteLine(new string('-', 60));
        Console.WriteLine(result.Success ? "完成。" : "有失败项，详见主程序日志。");
        Pause(result.Success ? 2 : 8);
        return result.Success ? ExitOk : ExitFailed;
    }

    private static HelperResult RunMigrate(HelperJob job, string jobDir, ILog log)
    {
        var plan = job.Plan ?? throw new InvalidDataException("迁移任务缺少计划");
        var rules = new RiskRuleEngine(job.Roots, new RegistryServiceCatalog());
        var validation = new PlanValidator(job.Roots, rules).Validate(plan, new RealPlanEnvironment());
        foreach (var issue in validation.Issues)
            log.Write(issue.Severity == IssueSeverity.Error ? LogLevel.Error : LogLevel.Warning, $"[复核] {issue.Code} {issue.Message}");

        if (validation.Issues.Any(i => i.ItemId == null && i.Severity == IssueSeverity.Error))
            return new HelperResult { JobId = job.JobId, Success = false, Error = "计划复核未通过：" + string.Join("；", validation.Issues.Where(i => i.ItemId == null).Select(i => i.Message)) };

        var valid = plan.Items.Where(i => validation.ItemIsValid(i.Id)).ToList();
        var skipped = plan.Items.Except(valid).Select(i => new ItemResult
        {
            ItemId = i.Id, DisplayName = i.DisplayName, SourcePath = i.SourcePath, TargetPath = i.TargetPath,
            Outcome = ItemOutcome.Skipped,
            Message = "复核未通过：" + string.Join("；", validation.ErrorsFor(i.Id).Select(e => e.Message)),
        }).ToList();

        var ops = new WindowsMigrationOperations(log);
        var engine = new MigrationEngine(
            ops,
            new FileJournalStore(Path.Combine(jobDir, "journals")),
            log,
            reassess: path => rules.Assess(path, DirectorySizer.Measure(path), null, DirectorySizer.IsReparsePoint(path)),
            handleScanner: new HandleScanner(log),
            minifilters: new MinifilterLister());

        var results = engine.ExecutePlan(plan with { Items = valid }, jobDir);
        var all = skipped.Concat(results).ToList();
        return new HelperResult { JobId = job.JobId, Success = all.All(r => r.Outcome == ItemOutcome.Succeeded), Items = all };
    }

    private static HelperResult RunRecords(HelperJob job, string jobDir, ILog log, bool restore)
    {
        var records = job.Records ?? throw new InvalidDataException("任务缺少迁移记录");
        var handleScanner = new HandleScanner(log);
        var engine = new MigrationEngine(new WindowsMigrationOperations(log), new FileJournalStore(Path.Combine(jobDir, "journals")), log,
            handleScanner: handleScanner,
            minifilters: new MinifilterLister(),
            // 删除备份：能删的先删，被占用的登记重启后删除（MoveFileEx DELAY_UNTIL_REBOOT）；不结束进程、不关闭句柄
            backupDeleter: new RobustTreeDeleter(new WindowsDeleteFileSystem(), log),
            holderFinder: new WindowsLockedFileHolderFinder(handleScanner, log));
        var results = new List<ItemResult>();
        foreach (var r in records)
        {
            // 记录中的源必须在系统盘、且不是关键根目录
            if (!WinPath.IsStrictlyUnder(r.SourcePath, job.Roots.SystemDrive) || WinPath.IsStrictlyUnder(r.SourcePath, job.Roots.WindowsDir)
                || WinPath.GetDriveRoot(r.TargetPath) is null || WinPath.IsSameOrUnder(r.TargetPath, job.Roots.SystemDrive))
            {
                results.Add(new ItemResult { ItemId = r.Id, DisplayName = r.DisplayName, Outcome = ItemOutcome.Skipped, Message = "记录路径不合法，已拒绝" });
                continue;
            }
            results.Add(restore
                ? engine.Restore(r, job.Options ?? new MigrationOptions(), job.DeleteTargetAfterRestore, Path.Combine(jobDir, $"robocopy-restore-{r.Id:N}.log"))
                : engine.DeleteBackup(r, job.ForceDeleteBackup));
        }
        return new HelperResult { JobId = job.JobId, Success = results.All(x => x.IsDone), Items = results };
    }

    private static HelperResult RunAdminCleanup(HelperJob job, KnownRoots localRoots, ILog log)
    {
        var ids = job.CleanupCategoryIds ?? Array.Empty<string>();
        // 只接受目录表中标记为需要管理员的类别；路径由 Helper 自行生成
        var cats = CleanupCatalog.Build(localRoots).Where(c => c.RequiresAdmin && ids.Contains(c.Id)).ToList();
        if (cats.Count == 0) return new HelperResult { JobId = job.JobId, Success = false, Error = "没有可执行的管理员清理类别" };
        var engine = new CleanupEngine(new[] { WinPath.Combine(localRoots.WindowsDir, "Temp") }, new SystemProcessProbe(), log);
        var r = engine.Run(cats, dryRun: false);
        return new HelperResult { JobId = job.JobId, Success = true, Cleanup = r };
    }

    private static void Pause(int seconds)
    {
        try { Thread.Sleep(TimeSpan.FromSeconds(seconds)); } catch { }
    }

    // 去掉快速编辑，避免用户在控制台窗口里点一下就把 Helper 暂停；保持 ENABLE_EXTENDED_FLAGS。不记日志。
    private const int StdInputHandle = -10;
    private const uint EnableQuickEditMode = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;

    private static void DisableQuickEdit()
    {
        try
        {
            var h = GetStdHandle(StdInputHandle);
            if (h == IntPtr.Zero || h == (IntPtr)(-1)) return;
            if (!GetConsoleMode(h, out var mode)) return;
            mode &= ~EnableQuickEditMode;
            mode |= EnableExtendedFlags;
            SetConsoleMode(h, mode);
        }
        catch { /* 无控制台或调用失败时忽略 */ }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
}

internal sealed class ConsoleLog : ILog
{
    public void Write(LogLevel level, string message)
    {
        var color = Console.ForegroundColor;
        Console.ForegroundColor = level switch { LogLevel.Error => ConsoleColor.Red, LogLevel.Warning => ConsoleColor.Yellow, _ => color };
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");
        Console.ForegroundColor = color;
    }
}
