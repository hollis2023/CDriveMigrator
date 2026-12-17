using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Windows;
using CDriveMigrator.Core.Cleanup;
using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Migration;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;
using CDriveMigrator.Core.Platform;
using CDriveMigrator.Core.Risk;
using CDriveMigrator.Core.Scanning;
using CDriveMigrator.Services;

namespace CDriveMigrator.ViewModels;

public sealed class MainViewModel : ObservableObject, ILog
{
    private const string Title = "C盘迁移助手";
    private readonly KnownRoots _roots = KnownRoots.FromEnvironment();
    private readonly RegistryServiceCatalog _services = new();
    private readonly RiskRuleEngine _rules;
    private readonly FileLog _fileLog;
    private readonly HelperLauncher _launcher = new();
    private readonly MigrationRecordStore _recordStore = new(AppPaths.RecordsFile);
    private CancellationTokenSource? _scanCts;

    public MainViewModel() : this(null, null) { }

    public MainViewModel(IClipboardService? clipboard, IShellService? shell)
    {
        _rules = new RiskRuleEngine(_roots, _services);
        _fileLog = new FileLog(AppPaths.TodayLog);
        PathCopy = new PathCopyActions(
            clipboard ?? new WpfClipboardService(),
            shell ?? new WindowsShellService(),
            s => Status = s);

        ScanCommand = new AsyncCommand(ScanAsync, () => !IsBusy);
        CancelScanCommand = new RelayCommand(() => _scanCts?.Cancel(), () => _scanCts != null);
        BrowseTargetCommand = new RelayCommand(BrowseTarget);
        AddToPlanCommand = new RelayCommand(AddSelectedToPlan, () => ScanItems.Any(s => s.IsSelected));
        OpenHintCommand = new RelayCommand(p => OpenHint(p as ScanItemViewModel));
        ValidatePlanCommand = new RelayCommand(() => ValidatePlan());
        RemoveFromPlanCommand = new RelayCommand(() => { foreach (var p in PlanItems.Where(p => p.IsSelected).ToList()) PlanItems.Remove(p); });
        RunLowRiskCommand = new AsyncCommand(RunOneClickLowRiskAsync, () => !IsBusy && PlanItems.Count > 0);
        RunSelectedCommand = new AsyncCommand(RunSelectedIndividuallyAsync, () => !IsBusy && PlanItems.Any(p => p.IsSelected));
        RefreshRecordsCommand = new RelayCommand(LoadRecords);
        RestoreCommand = new AsyncCommand(RestoreSelectedAsync, () => !IsBusy && Records.Any(r => r.IsSelected));
        DeleteBackupCommand = new AsyncCommand(DeleteBackupSelectedAsync, () => !IsBusy && Records.Any(r => r.IsSelected));
        PreviewCleanupCommand = new AsyncCommand(() => RunCleanupAsync(dryRun: true), () => !IsBusy);
        RunCleanupCommand = new AsyncCommand(() => RunCleanupAsync(dryRun: false), () => !IsBusy && CleanupItems.Any(c => c.IsSelected));
        OpenLogFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.LogsDir));
        OpenDataFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.Root));
        CopySourcePathCommand = new RelayCommand(p => PathCopy.CopySource(p), p => PathCopy.CanCopySource(p));
        CopyTargetPathCommand = new RelayCommand(p => PathCopy.CopyTarget(p), p => PathCopy.CanCopyTarget(p));
        CopySourceAndTargetCommand = new RelayCommand(p => PathCopy.CopySourceAndTarget(p), p => PathCopy.CanCopySourceAndTarget(p));
        CopyStandardCommand = new RelayCommand(p => PathCopy.CopyStandard(p), p => PathCopy.CanCopyStandard(p));
        OpenSourceInExplorerCommand = new RelayCommand(p => PathCopy.OpenSource(p), p => PathCopy.CanOpenSource(p));
        OpenTargetInExplorerCommand = new RelayCommand(p => PathCopy.OpenTarget(p), p => PathCopy.CanOpenTarget(p));
        CopyTargetRootCommand = new RelayCommand(
            () => PathCopy.CopyText(TargetRoot),
            () => !string.IsNullOrWhiteSpace(TargetRoot));
        OpenTargetRootCommand = new RelayCommand(OpenTargetRoot, () => PathCopy.Shell.PathExists(TargetRoot));
        CopyBackupPathCommand = new RelayCommand(p => PathCopy.TryCopy(FormatBackupPaths(p), out _), p => FormatBackupPaths(p).Length > 0);
        OpenBackupInExplorerCommand = new RelayCommand(OpenBackupPaths, p => BackupPathList(p).Any(path => PathCopy.Shell.PathExists(path)));
        RefreshBackupsCommand = new AsyncCommand(RefreshBackupsAsync, () => !IsBusy);
        DeleteLeftoverBackupCommand = new AsyncCommand(DeleteLeftoverBackupsAsync, () => !IsBusy && BackupItems.Any(b => b.IsSelected));
        ShowBackupDiffCommand = new RelayCommand(ShowBackupDiff, p => DiffPairs(p).Count > 0);
        ShowSelectedBackupDiffCommand = new RelayCommand(
            () => ShowBackupDiff(BackupItems.Where(b => b.IsSelected).ToList()),
            () => DiffPairs(BackupItems.Where(b => b.IsSelected).ToList()).Count > 0);

        foreach (var c in CleanupCatalog.Build(_roots)) CleanupItems.Add(new CleanupItemViewModel(c));
        NotOfferedText = string.Join(Environment.NewLine, NotOfferedCleanups.Items.Select(i => $"• {i.Name}：{i.Reason}"));

        var sig = SignatureChecker.Check(Environment.ProcessPath);
        var helperSig = SignatureChecker.Check(AppPaths.HelperExe);
        IsSigned = sig == SignatureState.Signed && helperSig == SignatureState.Signed;
        SignatureText = IsSigned
            ? "本程序已通过 Authenticode 数字签名验证。"
            : $"注意：本程序{(sig == SignatureState.Invalid || helperSig == SignatureState.Invalid ? "签名无效" : "未经数字签名")}（开发/测试版本）。Windows SmartScreen 或安全软件可能提示\"未知发布者\"或拦截，这是未签名程序的正常现象；请只从可信来源获取本程序。";
        IsElevatedText = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)
            ? "当前以管理员运行（无需如此，普通权限即可）"
            : "当前为普通权限；执行迁移时会弹出 UAC 请求管理员权限";

        TargetRoot = SuggestTargetRoot();
        ReconcilePendingRebootRecords();
        LoadRecords();
        Info($"启动。系统盘 {_roots.SystemDrive}，用户目录 {_roots.UserProfile}，数据目录 {AppPaths.Root}");
    }

    // ---------------- 绑定属性 ----------------

    public ObservableCollection<ScanItemViewModel> ScanItems { get; } = new();
    public ObservableCollection<PlanItemViewModel> PlanItems { get; } = new();
    public ObservableCollection<RecordViewModel> Records { get; } = new();
    public ObservableCollection<CleanupItemViewModel> CleanupItems { get; } = new();
    public ObservableCollection<BackupItemViewModel> BackupItems { get; } = new();

    public string BackupReclaimableText
    {
        get
        {
            if (BackupItems.Count == 0)
                return "未发现本工具留下的迁移备份。可先在「扫描」页执行一次扫描。";
            var bytes = BackupItems.Sum(b => b.Bytes);
            var unsafeCount = BackupItems.Count(b => !b.IsSafeToDelete);
            var msg = $"发现 {BackupItems.Count} 项残留备份，可回收约 {SizeFormatter.Format(bytes)}。";
            if (unsafeCount > 0) msg += $" 其中 {unsafeCount} 项未通过安全检查，删除前需确认。";
            return msg;
        }
    }

    public string SignatureText { get; }
    public bool IsSigned { get; }
    public bool IsUnsigned => !IsSigned;
    public string IsElevatedText { get; }
    public string NotOfferedText { get; }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }

    private string _status = "就绪";
    public string Status { get => _status; set => Set(ref _status, value); }

    private double _progress, _progressMax = 1;
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public double ProgressMax { get => _progressMax; set => Set(ref _progressMax, value); }

    private int _minSizeMb = 200;
    public int MinSizeMb { get => _minSizeMb; set => Set(ref _minSizeMb, Math.Max(0, value)); }

    private bool _includePrograms = true;
    public bool IncludeInstalledPrograms { get => _includePrograms; set => Set(ref _includePrograms, value); }

    private bool _showDoNotMigrate;
    public bool ShowDoNotMigrate { get => _showDoNotMigrate; set { if (Set(ref _showDoNotMigrate, value)) ApplyScanFilter(); } }

    private string _targetRoot = "";
    public string TargetRoot { get => _targetRoot; set => Set(ref _targetRoot, value); }

    private bool _allowClose = true, _allowKill, _deleteBackup, _allowStopServices = true, _allowSubfolderFallback = true;
    public bool AllowCloseProcesses { get => _allowClose; set => Set(ref _allowClose, value); }
    public bool AllowForceKill { get => _allowKill; set => Set(ref _allowKill, value); }
    public bool AllowStopRelatedServices { get => _allowStopServices; set => Set(ref _allowStopServices, value); }
    public bool DeleteBackupOnSuccess { get => _deleteBackup; set => Set(ref _deleteBackup, value); }
    public bool AllowSubfolderFallback { get => _allowSubfolderFallback; set => Set(ref _allowSubfolderFallback, value); }

    private bool _deleteTargetAfterRestore;
    public bool DeleteTargetAfterRestore { get => _deleteTargetAfterRestore; set => Set(ref _deleteTargetAfterRestore, value); }

    private readonly StringBuilder _logText = new();
    public string LogText => _logText.ToString();

    public string DriveSummary
    {
        get
        {
            try
            {
                var d = new DriveInfo(_roots.SystemDrive);
                return $"系统盘 {_roots.SystemDrive}  可用 {SizeFormatter.Format(d.AvailableFreeSpace)} / 共 {SizeFormatter.Format(d.TotalSize)}";
            }
            catch { return ""; }
        }
    }

    // ---------------- 命令 ----------------

    public AsyncCommand ScanCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public RelayCommand BrowseTargetCommand { get; }
    public RelayCommand AddToPlanCommand { get; }
    public RelayCommand OpenHintCommand { get; }
    public RelayCommand ValidatePlanCommand { get; }
    public RelayCommand RemoveFromPlanCommand { get; }
    public AsyncCommand RunLowRiskCommand { get; }
    public AsyncCommand RunSelectedCommand { get; }
    public RelayCommand RefreshRecordsCommand { get; }
    public AsyncCommand RestoreCommand { get; }
    public AsyncCommand DeleteBackupCommand { get; }
    public AsyncCommand PreviewCleanupCommand { get; }
    public AsyncCommand RunCleanupCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }
    public PathCopyActions PathCopy { get; }
    public RelayCommand CopySourcePathCommand { get; }
    public RelayCommand CopyTargetPathCommand { get; }
    public RelayCommand CopySourceAndTargetCommand { get; }
    public RelayCommand CopyStandardCommand { get; }
    public RelayCommand OpenSourceInExplorerCommand { get; }
    public RelayCommand OpenTargetInExplorerCommand { get; }
    public RelayCommand CopyTargetRootCommand { get; }
    public RelayCommand OpenTargetRootCommand { get; }
    public RelayCommand CopyBackupPathCommand { get; }
    public RelayCommand OpenBackupInExplorerCommand { get; }
    public AsyncCommand RefreshBackupsCommand { get; }
    public AsyncCommand DeleteLeftoverBackupCommand { get; }
    public RelayCommand ShowBackupDiffCommand { get; }
    public RelayCommand ShowSelectedBackupDiffCommand { get; }

    // ---------------- 扫描 ----------------

    private List<ScanItemViewModel> _allScanItems = new();
    private string? _chromeScanHint;
    public string? ChromeScanHint { get => _chromeScanHint; private set => Set(ref _chromeScanHint, value); }

    private async Task ScanAsync()
    {
        IsBusy = true;
        _scanCts = new CancellationTokenSource();
        ScanItems.Clear();
        ChromeScanHint = null;
        Status = "正在扫描……（只读，不会修改任何文件）";
        Info("开始扫描");
        try
        {
            var scanner = new Scanner(_roots, _rules, IncludeInstalledPrograms ? new RegistryInstalledProgramSource() : null);
            var progress = new Progress<ScanProgress>(p =>
            {
                ProgressMax = Math.Max(1, p.Total);
                Progress = p.Done;
                Status = $"扫描 {p.Done}/{p.Total}：{p.CurrentPath}";
            });
            var items = await scanner.ScanAsync(new ScanOptions
            {
                MinBytes = MinSizeMb * 1024L * 1024,
                IncludeInstalledPrograms = IncludeInstalledPrograms,
            }, progress, _scanCts.Token);
            if (scanner.FindChromeUserDataLink() is { } chromeLink)
            {
                var target = Scanner.TryReadJunctionTarget(chromeLink);
                var location = target is null ? chromeLink : $"{chromeLink} → {target}";
                ChromeScanHint = $"Chrome 缓存已跳过。检测到目录联接或符号链接（{location}）。若由本工具迁移，可在「已迁移 / 还原」查看记录。";
            }
            // 隐藏本工具已成功迁移且联接仍完好的项；曾迁移但路径被重建的予以标注
            var records = _recordStore.Load();
            var filtered = MigratedScanFilter.Apply(items, records);
            var hidden = items.Count - filtered.Count;
            _allScanItems = filtered.Select(i => new ScanItemViewModel(i)).ToList();
            ApplyScanFilter();
            var low = _allScanItems.Where(i => i.Risk == RiskLevel.Low).Sum(i => i.Bytes);
            Status = $"扫描完成：{_allScanItems.Count} 项" + (hidden > 0 ? $"（已隐藏 {hidden} 项已迁移联接）" : "") + $"，其中低风险可迁移约 {SizeFormatter.Format(low)}";
            try
            {
                var leftovers = await Task.Run(() => scanner.CollectLeftoverBackups(
                    new ScanOptions { IncludeInstalledPrograms = IncludeInstalledPrograms },
                    records,
                    ct: _scanCts.Token), _scanCts.Token);
                ReplaceBackupItems(leftovers);
                if (leftovers.Count > 0)
                    Status += $"；残留迁移备份 {leftovers.Count} 项，可回收约 {SizeFormatter.Format(leftovers.Sum(b => b.BackupBytes))}";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Warn("扫描残留备份失败：" + ex.Message); }
            Info(Status);
        }
        catch (OperationCanceledException)
        {
            Status = "扫描已取消";
        }
        finally
        {
            _scanCts = null;
            IsBusy = false;
            OnPropertyChanged(nameof(DriveSummary));
        }
    }

    private void ApplyScanFilter()
    {
        ScanItems.Clear();
        foreach (var i in _allScanItems.Where(i => ShowDoNotMigrate || i.CanMigrate)) ScanItems.Add(i);
    }

    private void BrowseTarget()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择迁移目标根目录（建议非系统盘的 NTFS 分区）" };
        if (dlg.ShowDialog() == true) TargetRoot = dlg.FolderName;
    }

    private string SuggestTargetRoot()
    {
        try
        {
            var d = DriveInfo.GetDrives()
                .Where(x => x.IsReady && x.DriveType == DriveType.Fixed && x.DriveFormat is "NTFS" or "ReFS"
                            && !string.Equals(x.RootDirectory.FullName, _roots.SystemDrive, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.AvailableFreeSpace).FirstOrDefault();
            return d is null ? "" : Path.Combine(d.RootDirectory.FullName, "CDriveMigrator");
        }
        catch { return ""; }
    }

    private void AddSelectedToPlan()
    {
        if (string.IsNullOrWhiteSpace(TargetRoot))
        {
            MessageBox.Show("请先选择迁移目标根目录（例如 D:\\CDriveMigrator）。", Title);
            return;
        }
        var added = new List<ScanItemViewModel>();
        foreach (var s in ScanItems.Where(s => s.IsSelected && s.CanMigrate).ToList())
        {
            if (PlanItems.Any(p => WinPath.EqualsPath(p.Source, s.Path)))
            {
                // 已在计划中：仍从扫描列表移除，避免重复显示
                added.Add(s);
                continue;
            }
            PlanItems.Add(new PlanItemViewModel(MigrationPlanner.CreateItem(s.Item, TargetRoot)));
            added.Add(s);
        }
        if (added.Count > 0)
        {
            foreach (var s in added)
            {
                _allScanItems.Remove(s);
                ScanItems.Remove(s);
            }
            Status = $"已加入计划 {added.Count} 项，已从扫描列表移除（重新扫描时未迁移的会再出现）";
            Info(Status);
        }
        ValidatePlan();
    }

    private void OpenHint(ScanItemViewModel? item)
    {
        if (item?.Hint is not { } hint) return;
        var r = MessageBox.Show(hint.Message + (hint.LaunchUri != null ? "\n\n是否现在打开对应的系统设置页面？" : ""), "官方迁移方式",
            hint.LaunchUri != null ? MessageBoxButton.YesNo : MessageBoxButton.OK, MessageBoxImage.Information);
        if (r == MessageBoxResult.Yes && hint.LaunchUri != null)
            Process.Start(new ProcessStartInfo(hint.LaunchUri) { UseShellExecute = true });
    }

    // ---------------- 计划与执行 ----------------

    private MigrationOptions CurrentOptions() => new()
    {
        AllowCloseProcesses = AllowCloseProcesses,
        AllowForceKill = AllowForceKill,
        AllowStopRelatedServices = AllowStopRelatedServices,
        DeleteBackupOnSuccess = DeleteBackupOnSuccess,
        AllowSubfolderFallback = AllowSubfolderFallback,
    };

    private PlanValidationResult ValidatePlan(IEnumerable<PlanItemViewModel>? subset = null, ExecutionMode mode = ExecutionMode.Individual)
    {
        var items = (subset ?? PlanItems).ToList();
        var plan = new MigrationPlan { TargetRoot = TargetRoot, Items = items.Select(i => i.Item).ToList(), Options = CurrentOptions(), Mode = mode };
        var result = new PlanValidator(_roots, _rules).Validate(plan, new RealPlanEnvironment());
        foreach (var vm in items)
        {
            var errors = result.ErrorsFor(vm.Item.Id).Where(e => e.Code != "M-NEEDS-CONFIRM").ToList();
            var warnings = result.Issues.Where(i => i.ItemId == vm.Item.Id && i.Severity == IssueSeverity.Warning).ToList();
            vm.IsValid = errors.Count == 0;
            vm.Status = errors.Count > 0 ? "✗ " + string.Join("；", errors.Select(e => e.Message))
                : vm.Risk != RiskLevel.Low && !vm.Confirmed ? "需单独确认"
                : warnings.Count > 0 ? "⚠ " + string.Join("；", warnings.Select(w => w.Message))
                : "✓ 可执行";
        }
        var global = result.Issues.Where(i => i.ItemId == null && i.Severity == IssueSeverity.Error).ToList();
        if (global.Count > 0) Status = string.Join("；", global.Select(g => g.Message));
        return result;
    }

    /// <summary>一键：只执行勾选且低风险、校验通过的项目。</summary>
    private async Task RunOneClickLowRiskAsync()
    {
        var candidates = PlanItems.Where(p => p.IsSelected && p.Risk == RiskLevel.Low).ToList();
        var others = PlanItems.Count(p => p.IsSelected && p.Risk != RiskLevel.Low);
        if (candidates.Count == 0)
        {
            MessageBox.Show("计划中没有勾选的低风险项。中/高风险项请使用\"逐项确认执行\"。", Title);
            return;
        }
        var result = ValidatePlan(candidates, ExecutionMode.OneClickLowRisk);
        var valid = candidates.Where(c => result.ItemIsValid(c.Item.Id)).ToList();
        if (valid.Count == 0)
        {
            MessageBox.Show("没有通过校验的低风险项，请查看\"状态\"列。", Title);
            return;
        }
        var msg = new StringBuilder();
        msg.AppendLine($"将一键迁移以下 {valid.Count} 个低风险项目（共约 {SizeFormatter.Format(valid.Sum(v => v.Item.EstimatedBytes))}）：");
        foreach (var v in valid.Take(15)) msg.AppendLine($"  • {v.Name}  →  {v.Target}");
        if (valid.Count > 15) msg.AppendLine($"  ……等 {valid.Count} 项");
        if (others > 0) msg.AppendLine($"\n另有 {others} 个中/高风险项不会在一键中执行。");
        msg.AppendLine("\n过程：关闭占用程序 → 复制 → 校验 → 原目录改名备份 → 建立联接 → 验证；任一步失败自动回滚。");
        msg.AppendLine("接下来 Windows 会请求管理员权限。是否继续？");
        if (MessageBox.Show(msg.ToString(), "确认一键迁移", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await ExecuteMigrationAsync(valid, ExecutionMode.OneClickLowRisk);
    }

    /// <summary>逐项：中/高风险项分别弹窗确认。</summary>
    private async Task RunSelectedIndividuallyAsync()
    {
        var selected = PlanItems.Where(p => p.IsSelected).ToList();
        foreach (var p in selected.Where(p => p.Risk != RiskLevel.Low && !p.Confirmed))
        {
            var icon = p.Risk == RiskLevel.High ? MessageBoxImage.Warning : MessageBoxImage.Question;
            var text = $"【{p.RiskText}风险】{p.Name}\n{p.Source}\n→ {p.Target}\n\n原因：{p.Reasons}\n\n" +
                       "迁移后原位置是一个指向新位置的目录联接，程序通常无感知；但更新、修复或卸载程序可能受影响。\n" +
                       "确认迁移该项？";
            var ok = MessageBox.Show(text, "单独确认", MessageBoxButton.YesNo, icon) == MessageBoxResult.Yes;
            if (ok && p.Risk == RiskLevel.High)
                ok = MessageBox.Show($"再次确认：{p.Name} 为高风险项。\n建议先在该程序官网确认是否支持更改安装位置，或者用\"卸载后重装到其他盘\"代替。\n\n仍要迁移吗？",
                    "高风险二次确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
            p.Confirmed = ok;
            if (!ok) p.IsSelected = false;
        }
        selected = PlanItems.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0) return;

        var result = ValidatePlan(selected, ExecutionMode.Individual);
        var valid = selected.Where(c => result.ItemIsValid(c.Item.Id)).ToList();
        if (valid.Count == 0)
        {
            MessageBox.Show("没有通过校验的项目，请查看\"状态\"列。", Title);
            return;
        }
        var summary = $"将迁移 {valid.Count} 个项目（约 {SizeFormatter.Format(valid.Sum(v => v.Item.EstimatedBytes))}）。\n" +
                      (AllowCloseProcesses ? "占用目录的程序会被请求关闭" + (AllowForceKill ? "，超时将强制结束整棵进程树" : "") + "。\n" : "若程序正在使用目录将跳过该项。\n") +
                      (AllowStopRelatedServices ? "将临时停止 WPS/Kingsoft 等相关 Windows 服务（完成后尝试恢复，不改开机启动）。\n" : "") +
                      "请先完全退出这些程序（包括系统托盘图标和后台进程，例如豆包、飞书、微信、WPS 等）。WPS 还需结束 wpscloudsvr / promecefpluginhost，并可能临时停止「WPS 云服务」；否则进程会被服务拉起新 PID，导致校验失败并回滚。\n" +
                      "接下来 Windows 会请求管理员权限。是否继续？";
        if (MessageBox.Show(summary, "确认执行", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await ExecuteMigrationAsync(valid, ExecutionMode.Individual);
    }

    private async Task ExecuteMigrationAsync(List<PlanItemViewModel> items, ExecutionMode mode)
    {
        IsBusy = true;
        try
        {
            foreach (var i in items) i.Status = "执行中……";
            var job = new HelperJob
            {
                Kind = JobKind.Migrate,
                Roots = _roots,
                ConfirmedByUser = true,
                Plan = new MigrationPlan { TargetRoot = TargetRoot, Items = items.Select(i => i.Item).ToList(), Options = CurrentOptions(), Mode = mode },
            };
            Info($"提交迁移任务 {job.JobId:N}（{items.Count} 项，模式 {mode}）");
            var result = await RunHelperAsync(job);
            if (result is null) { foreach (var i in items) i.Status = "未执行（已取消提权）"; return; }

            foreach (var r in result.Items)
            {
                var vm = items.FirstOrDefault(i => i.Item.Id == r.ItemId);
                if (vm != null) vm.Status = OutcomeMark(r.Outcome) + r.Message;
            }
            SaveRecords(JobKind.Migrate, result.Items);
            foreach (var done in items.Where(i => result.Items.Any(r => r.ItemId == i.Item.Id && r.Outcome == ItemOutcome.Succeeded)).ToList())
                PlanItems.Remove(done);
            ShowJobSummary("迁移", result);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(DriveSummary));
        }
    }

    private async Task<HelperResult?> RunHelperAsync(HelperJob job)
    {
        Status = "等待管理员权限确认……";
        try
        {
            var result = await _launcher.RunAsync(job, line => Application.Current.Dispatcher.Invoke(() =>
            {
                AppendLog(line);
                Status = line.Length > 120 ? line[..120] : line;
            }));
            if (!string.IsNullOrEmpty(result.Error)) Error(result.Error);
            Status = result.Success ? "完成" : "完成（有失败项）";
            return result;
        }
        catch (HelperCancelledException ex)
        {
            Warn(ex.Message);
            Status = ex.Message;
            return null;
        }
    }

    private void ShowJobSummary(string what, HelperResult result)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(result.Error)) sb.AppendLine("错误：" + result.Error);
        foreach (var r in result.Items)
            sb.AppendLine($"{OutcomeMark(r.Outcome).Trim()} {r.DisplayName}：{r.Message}");
        if (result.Cleanup != null) sb.AppendLine($"已清理 {result.Cleanup.TotalFiles} 个文件，释放 {SizeFormatter.Format(result.Cleanup.TotalBytes)}");
        ResultDialog.Show(Application.Current?.MainWindow, $"{what}结果", sb.Length == 0 ? "完成" : sb.ToString(), PathCopy);
    }

    // ---------------- 记录 / 还原 / 删除备份 ----------------

    private void LoadRecords()
    {
        Records.Clear();
        foreach (var r in _recordStore.Load().OrderByDescending(r => r.MigratedUtc)) Records.Add(new RecordViewModel(r));
    }

    private void SaveRecords(JobKind kind, IEnumerable<ItemResult> results)
    {
        var updated = MigrationRecordStore.Apply(_recordStore.Load(), kind, results);
        _recordStore.Save(updated);
        LoadRecords();
    }

    private async Task RestoreSelectedAsync()
    {
        var sel = Records.Where(r => r.IsSelected && r.Record.State != RecordState.Restored).ToList();
        if (sel.Count == 0) return;
        var text = $"将把 {sel.Count} 个项目从目标盘复制回 C 盘原位置，并删除联接。\n需要 C 盘有足够空间。" +
                   (DeleteTargetAfterRestore ? "\n完成后将删除目标盘上的副本。" : "\n目标盘副本将保留。") + "\n\n继续？";
        if (MessageBox.Show(text, "确认还原", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        IsBusy = true;
        try
        {
            var job = new HelperJob
            {
                Kind = JobKind.Restore, Roots = _roots, ConfirmedByUser = true,
                Records = sel.Select(s => s.Record.ToRef()).ToList(),
                Options = CurrentOptions(), DeleteTargetAfterRestore = DeleteTargetAfterRestore,
            };
            var result = await RunHelperAsync(job);
            if (result is null) return;
            SaveRecords(JobKind.Restore, result.Items);
            ShowJobSummary("还原", result);
        }
        finally { IsBusy = false; OnPropertyChanged(nameof(DriveSummary)); }
    }

    private async Task DeleteBackupSelectedAsync()
    {
        var sel = Records.Where(r => r.IsSelected && r.Record.HasBackupOnDisk && !string.IsNullOrEmpty(r.Record.BackupPath)).ToList();
        if (sel.Count == 0)
        {
            MessageBox.Show("所选记录没有可删除的备份。", Title);
            return;
        }
        var text = "删除备份后才会真正释放 C 盘空间，但之后将无法快速回滚。\n请先确认相关程序在迁移后能正常运行。\n\n" +
                   string.Join("\n", sel.Select(s => "• " + s.Record.BackupPath)) + "\n\n确认删除这些备份？";
        if (MessageBox.Show(text, "确认删除备份", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        IsBusy = true;
        try
        {
            var job = new HelperJob { Kind = JobKind.DeleteBackup, Roots = _roots, ConfirmedByUser = true, Records = sel.Select(s => s.Record.ToRef()).ToList() };
            var result = await RunHelperAsync(job);
            if (result is null) return;
            SaveRecords(JobKind.DeleteBackup, result.Items);
            RemoveDeletedBackupItems(result.Items);
            ShowJobSummary("删除备份", result);
        }
        finally { IsBusy = false; OnPropertyChanged(nameof(DriveSummary)); OnPropertyChanged(nameof(BackupReclaimableText)); }
    }

    // ---------------- 清理 ----------------

    private async Task RunCleanupAsync(bool dryRun)
    {
        var selected = CleanupItems.Where(c => c.IsSelected).ToList();
        var targets = dryRun ? CleanupItems.ToList() : selected;
        if (targets.Count == 0) return;

        if (!dryRun)
        {
            var text = "将清理以下类别（只删除可重建的缓存/临时文件，正在使用的文件会自动跳过）：\n\n" +
                       string.Join("\n", selected.Select(s => $"• {s.Name}  {s.Preview}")) + "\n\n继续？";
            if (MessageBox.Show(text, "确认清理", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        }

        IsBusy = true;
        try
        {
            var userCats = targets.Where(t => !t.Category.RequiresAdmin).ToList();
            var adminCats = targets.Where(t => t.Category.RequiresAdmin).ToList();
            var allowed = CleanupCatalog.AllowedRoots(_roots).Where(r => !WinPath.IsSameOrUnder(r, _roots.WindowsDir));
            var engine = new CleanupEngine(allowed, new SystemProcessProbe(), this);
            Status = dryRun ? "正在计算可清理大小……" : "正在清理……";
            var r = await Task.Run(() => engine.Run(userCats.Select(u => u.Category), dryRun));
            foreach (var c in r.Categories)
            {
                var vm = CleanupItems.First(i => i.Category.Id == c.CategoryId);
                vm.Preview = c.Blocked ? c.Message ?? "被阻止" : $"{(dryRun ? "约" : "已释放")} {SizeFormatter.Format(c.Bytes)}（{c.Files} 个文件{(c.Skipped > 0 ? $"，跳过 {c.Skipped}" : "")}）";
            }

            if (adminCats.Count > 0)
            {
                if (dryRun)
                {
                    // 预览用普通权限尽力统计（无权限的文件会被跳过）
                    var adminEngine = new CleanupEngine(new[] { WinPath.Combine(_roots.WindowsDir, "Temp") }, null, this);
                    var ar = await Task.Run(() => adminEngine.Run(adminCats.Select(a => a.Category), dryRun: true));
                    foreach (var c in ar.Categories)
                        CleanupItems.First(i => i.Category.Id == c.CategoryId).Preview = $"约 {SizeFormatter.Format(c.Bytes)}（普通权限可见部分）";
                }
                else
                {
                    var job = new HelperJob { Kind = JobKind.AdminCleanup, Roots = _roots, ConfirmedByUser = true, CleanupCategoryIds = adminCats.Select(a => a.Category.Id).ToList() };
                    var hr = await RunHelperAsync(job);
                    if (hr?.Cleanup != null)
                        foreach (var c in hr.Cleanup.Categories)
                            CleanupItems.First(i => i.Category.Id == c.CategoryId).Preview = $"已释放 {SizeFormatter.Format(c.Bytes)}（{c.Files} 个文件）";
                }
            }
            Status = dryRun ? $"预览完成：普通权限类别合计约 {SizeFormatter.Format(r.TotalBytes)}" : $"清理完成：释放 {SizeFormatter.Format(r.TotalBytes)}（不含管理员类别）";
            Info(Status);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(DriveSummary));
        }
    }

    // ---------------- 日志 ----------------

    public void Write(LogLevel level, string message)
    {
        _fileLog.Write(level, message);
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {message}";
        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess()) d.Invoke(() => AppendLog(line));
        else AppendLog(line);
    }

    private void Info(string m) => Write(LogLevel.Info, m);
    private void Warn(string m) => Write(LogLevel.Warning, m);
    private void Error(string m) => Write(LogLevel.Error, m);

    private void AppendLog(string line)
    {
        _logText.AppendLine(line);
        if (_logText.Length > 400_000) _logText.Remove(0, _logText.Length - 300_000);
        OnPropertyChanged(nameof(LogText));
    }

    private static string OutcomeMark(ItemOutcome o) => o switch
    {
        ItemOutcome.Succeeded => "✓ ",
        ItemOutcome.PartialSuccess => "⚠ ",
        _ => "✗ ",
    };

    private void ReplaceBackupItems(IEnumerable<LeftoverBackup> leftovers)
    {
        BackupItems.Clear();
        foreach (var b in leftovers) BackupItems.Add(new BackupItemViewModel(b));
        OnPropertyChanged(nameof(BackupReclaimableText));
    }

    private void RemoveDeletedBackupItems(IEnumerable<ItemResult> results)
    {
        // 已登记重启后删除的：保留在列表中，状态改为「重启后删除」
        foreach (var r in results.Where(r => r.BackupPendingReboot && !string.IsNullOrEmpty(r.BackupPath)))
        {
            var idx = BackupItems.ToList().FindIndex(b => WinPath.EqualsPath(b.Backup, r.BackupPath!));
            if (idx < 0) continue;
            var old = BackupItems[idx];
            BackupItems[idx] = new BackupItemViewModel(old.Item with
            {
                PendingReboot = true,
                PendingRebootCount = r.PendingRebootPaths.Count,
                BackupBytes = Math.Max(0, old.Item.BackupBytes - r.BytesFreed),
            });
        }
        var deleted = new HashSet<string>(
            results.Where(r => r.Outcome == ItemOutcome.Succeeded && !string.IsNullOrEmpty(r.BackupPath))
                .Select(r => WinPath.Normalize(r.BackupPath!)),
            StringComparer.OrdinalIgnoreCase);
        if (deleted.Count == 0) return;
        foreach (var vm in BackupItems.Where(b => deleted.Contains(WinPath.Normalize(b.Backup))).ToList())
            BackupItems.Remove(vm);
        OnPropertyChanged(nameof(BackupReclaimableText));
    }

    private async Task RefreshBackupsAsync()
    {
        IsBusy = true;
        Status = "正在扫描残留迁移备份……";
        try
        {
            var scanner = new Scanner(_roots, _rules, null);
            var records = _recordStore.Load();
            var leftovers = await Task.Run(() => scanner.CollectLeftoverBackups(
                new ScanOptions { IncludeInstalledPrograms = false }, records));
            ReplaceBackupItems(leftovers);
            Status = leftovers.Count == 0
                ? "未发现本工具留下的迁移备份"
                : $"发现 {leftovers.Count} 项残留备份，可回收约 {SizeFormatter.Format(leftovers.Sum(b => b.BackupBytes))}";
            Info(Status);
        }
        catch (Exception ex)
        {
            Error("扫描残留备份失败：" + ex.Message);
            Status = ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task DeleteLeftoverBackupsAsync()
    {
        var sel = BackupItems.Where(b => b.IsSelected).ToList();
        if (sel.Count == 0)
        {
            MessageBox.Show("请先勾选要删除的备份。", Title);
            return;
        }
        var unsafeOnes = sel.Where(b => !b.IsSafeToDelete).ToList();
        var total = SizeFormatter.Format(sel.Sum(b => b.Bytes));
        if (unsafeOnes.Count > 0)
        {
            var warn = "以下备份未通过安全检查（原路径不是指向现有目标的联接，或目标体积/文件数明显小于备份）。强制删除后将无法用该备份回滚。\n\n" +
                       string.Join("\n", unsafeOnes.Select(u => "• " + u.Backup + "\n  " + u.StatusText)) +
                       $"\n\n将同时删除共 {sel.Count} 项备份（合计 {total}）。仍然删除吗？";
            warn += "\n\n点「查看差异」可列出备份比目标多出来的是哪些文件夹、各有多大，以及是否属于缓存/更新类。";
            while (true)
            {
                var choice = ChoiceDialog.Ask(Application.Current?.MainWindow, "安全检查未通过", warn, showDiff: DiffPairs(unsafeOnes).Count > 0);
                if (choice == DeleteChoice.Yes) break;
                if (choice == DeleteChoice.No) return;
                ShowBackupDiff(unsafeOnes);
            }
        }
        else
        {
            var text = "删除备份后才会真正释放 C 盘空间，但之后将无法快速回滚。\n请先确认相关程序在迁移后能正常运行。\n\n" +
                       string.Join("\n", sel.Select(s => "• " + s.Backup)) +
                       $"\n\n合计可回收约 {total}。确认删除这些备份？";
            if (MessageBox.Show(text, "确认删除备份", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        IsBusy = true;
        try
        {
            var records = _recordStore.Load();
            var refs = sel.Select(s => s.ToRef(CdmBackup.FindRecord(records, s.Backup, s.Source))).ToList();
            var job = new HelperJob
            {
                Kind = JobKind.DeleteBackup,
                Roots = _roots,
                ConfirmedByUser = true,
                ForceDeleteBackup = unsafeOnes.Count > 0,
                Records = refs,
            };
            var result = await RunHelperAsync(job);
            if (result is null) return;
            SaveRecords(JobKind.DeleteBackup, result.Items);
            RemoveDeletedBackupItems(result.Items);
            ShowJobSummary("删除备份", result);
        }
        finally { IsBusy = false; OnPropertyChanged(nameof(DriveSummary)); OnPropertyChanged(nameof(BackupReclaimableText)); }
    }

    // ---------------- 查看差异 ----------------

    /// <summary>从所选行（备份页或已迁移页）取出 (备份, 目标) 对；缺任一项的跳过。</summary>
    private static List<(string Backup, string Target)> DiffPairs(object? parameter)
    {
        IEnumerable raw = parameter is IEnumerable e && parameter is not string ? e : (parameter is null ? Array.Empty<object>() : new[] { parameter });
        var list = new List<(string, string)>();
        foreach (var o in raw)
        {
            (string? b, string? t) = o switch
            {
                BackupItemViewModel bi => (bi.Backup, bi.Target),
                RecordViewModel r => (r.Backup, r.Target),
                _ => (null, null),
            };
            if (!string.IsNullOrWhiteSpace(b) && !string.IsNullOrWhiteSpace(t)
                && !list.Any(x => WinPath.EqualsPath(x.Item1, b!)))
                list.Add((b!, t!));
        }
        return list;
    }

    private void ShowBackupDiff(object? parameter)
    {
        var pairs = DiffPairs(parameter);
        if (pairs.Count == 0)
        {
            MessageBox.Show("所选项目缺少备份路径或目标路径，无法对比。", Title);
            return;
        }
        Info($"查看差异：{pairs.Count} 项");
        BackupDiffWindow.Show(Application.Current?.MainWindow, pairs, PathCopy);
    }

    /// <summary>启动时：已登记重启后删除、且备份目录已不存在的记录改为「备份已删除」。</summary>
    private void ReconcilePendingRebootRecords()
    {
        try
        {
            var (list, changed) = MigrationRecordStore.ReconcilePendingReboot(_recordStore.Load(), Directory.Exists);
            if (changed == 0) return;
            _recordStore.Save(list);
            Info($"重启后删除已完成：{changed} 项备份已由 Windows 删除");
        }
        catch (Exception ex) { Warn("检查重启后删除状态失败：" + ex.Message); }
    }

    private static IEnumerable<string> BackupPathList(object? parameter)
    {
        IEnumerable raw = parameter is IEnumerable e && parameter is not string ? e : (parameter is null ? Array.Empty<object>() : new[] { parameter });
        foreach (var o in raw)
        {
            var path = o switch
            {
                BackupItemViewModel b => b.Backup,
                RecordViewModel r => r.Backup,
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(path)) yield return path;
        }
    }

    private static string FormatBackupPaths(object? parameter) =>
        string.Join(Environment.NewLine, BackupPathList(parameter).Distinct(StringComparer.OrdinalIgnoreCase));

    private void OpenBackupPaths(object? parameter)
    {
        foreach (var path in BackupPathList(parameter))
        {
            if (PathCopy.Shell.PathExists(path)) PathCopy.Shell.OpenFolder(path);
        }
    }

    private void OpenTargetRoot()
    {
        if (string.IsNullOrWhiteSpace(TargetRoot) || !PathCopy.Shell.PathExists(TargetRoot)) return;
        PathCopy.Shell.OpenFolder(TargetRoot);
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false });
    }
}
