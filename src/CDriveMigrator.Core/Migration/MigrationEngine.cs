using CDriveMigrator.Core.Scanning;
using CDriveMigrator.Core.Jobs;
using CDriveMigrator.Core.Logging;
using CDriveMigrator.Core.Models;
using CDriveMigrator.Core.Paths;
using CDriveMigrator.Core.Planning;

namespace CDriveMigrator.Core.Migration;

public sealed record ItemResult
{
    public Guid ItemId { get; init; }
    public string DisplayName { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string? BackupPath { get; init; }
    public bool BackupDeleted { get; init; }
    public ItemOutcome Outcome { get; init; }
    public string Message { get; init; } = "";
    public long BytesMoved { get; init; }
    public IReadOnlyList<JournalEntry> Steps { get; init; } = Array.Empty<JournalEntry>();
    /// <summary>子目录回退时，每个被尝试迁移的子目录的独立结果。</summary>
    public IReadOnlyList<ItemResult> ChildResults { get; init; } = Array.Empty<ItemResult>();
    /// <summary>删除备份：部分文件被占用，已登记重启后删除。</summary>
    public bool BackupPendingReboot { get; init; }
    /// <summary>删除备份：已登记重启后删除的路径。</summary>
    public IReadOnlyList<string> PendingRebootPaths { get; init; } = Array.Empty<string>();
    /// <summary>删除备份：本次已释放的字节数。</summary>
    public long BytesFreed { get; init; }

    /// <summary>算作"已处理"：成功，或删除备份时剩余项已登记重启后删除。</summary>
    public bool IsDone => Outcome == ItemOutcome.Succeeded || BackupPendingReboot;
}

/// <summary>
/// 迁移执行引擎（在管理员 Helper 中运行）。顺序：
/// 预检 → 检测占用 → 关闭进程 → 空间预检 → 备份清单 → robocopy 复制 → 校验 → 原目录改名为备份 → 建联接 → 冒烟 → (可选) 删备份。
/// 任一步失败按 journal 反向回滚。
/// </summary>
public sealed class MigrationEngine
{
    private readonly IMigrationOperations _ops;
    private readonly IJournalStore _store;
    private readonly ILog _log;
    private readonly Func<string, RiskAssessment>? _reassess;
    private readonly Func<DateTime> _clock;
    private readonly IHandleOccupancyScanner? _handleScanner;
    private readonly IMinifilterLister? _minifilters;
    private readonly TimeSpan _stepHeartbeat;
    private readonly RobustTreeDeleter? _backupDeleter;
    private readonly ILockedFileHolderFinder? _holderFinder;

    public MigrationEngine(IMigrationOperations ops, IJournalStore? store = null, ILog? log = null,
        Func<string, RiskAssessment>? reassess = null, Func<DateTime>? clock = null,
        IHandleOccupancyScanner? handleScanner = null, TimeSpan? stepHeartbeatInterval = null,
        IMinifilterLister? minifilters = null,
        RobustTreeDeleter? backupDeleter = null, ILockedFileHolderFinder? holderFinder = null)
    {
        _backupDeleter = backupDeleter;
        _holderFinder = holderFinder;
        _ops = ops;
        _store = store ?? NullJournalStore.Instance;
        _log = log ?? NullLog.Instance;
        _reassess = reassess;
        _clock = clock ?? (() => DateTime.Now);
        _handleScanner = handleScanner;
        _minifilters = minifilters;
        _stepHeartbeat = stepHeartbeatInterval ?? TimeSpan.FromSeconds(10);
    }

    public static string MakeBackupPath(string source, DateTime now) =>
        WinPath.Normalize(source) + CdmBackup.Marker + now.ToString("yyyyMMddHHmmss");

    public IReadOnlyList<ItemResult> ExecutePlan(MigrationPlan plan, string? copyLogDirectory = null, CancellationToken ct = default)
    {
        var results = new List<ItemResult>();
        foreach (var item in plan.Items)
        {
            if (ct.IsCancellationRequested)
            {
                results.Add(new ItemResult { ItemId = item.Id, DisplayName = item.DisplayName, SourcePath = item.SourcePath, TargetPath = item.TargetPath, Outcome = ItemOutcome.Skipped, Message = "已取消" });
                continue;
            }
            var log = copyLogDirectory is null ? null : Path.Combine(copyLogDirectory, $"robocopy-{item.Id:N}.log");
            results.Add(ExecuteItem(item, plan.Options, log, ct));
        }
        return results;
    }

    public ItemResult ExecuteItem(MigrationItem item, MigrationOptions options, string? copyLogFile = null, CancellationToken ct = default, int fallbackDepth = 0)
    {
        if (ct.IsCancellationRequested)
        {
            return new ItemResult
            {
                ItemId = item.Id, DisplayName = item.DisplayName,
                SourcePath = item.SourcePath, TargetPath = item.TargetPath,
                Outcome = ItemOutcome.Skipped, Message = "已取消",
            };
        }

        var j = new MigrationJournal
        {
            ItemId = item.Id,
            DisplayName = item.DisplayName,
            SourcePath = WinPath.Normalize(item.SourcePath),
            TargetPath = WinPath.Normalize(item.TargetPath),
        };
        var src = item.SourcePath;
        var dst = item.TargetPath;
        FileManifest? manifest = null;
        _log.Info($"===== 开始迁移：{item.DisplayName}  {src} → {dst}");

        try
        {
            // 1. 预检
            Step(j, MigrationStep.Precheck, () =>
            {
                if (!_ops.DirectoryExists(src)) throw new StepFailedException("源目录不存在");
                if (_ops.IsReparsePoint(src)) throw new StepFailedException("源目录已经是联接（可能已迁移）");
                if (_ops.DirectoryExists(dst))
                {
                    if (_ops.IsReparsePoint(dst) || !_ops.IsDirectoryEmpty(dst)) throw new StepFailedException("目标文件夹已存在且非空");
                    j.TargetPreExisted = true;
                }
                if (_reassess != null)
                {
                    var risk = _reassess(src);
                    if (!risk.CanMigrate) throw new StepFailedException("执行前复核为\"不迁\"：" + risk.ReasonText);
                    if (risk.Level > item.Risk && !item.UserConfirmed)
                        throw new StepFailedException($"执行前复核风险升高为 {risk.Level.ToDisplay()}，需要重新确认");
                }
                return "OK";
            });

            // 2-3. 检测占用 / 多轮清理（关进程 → 可选停服务 → 等待 → 再扫描，防止云服务拉起新 PID）
            var procs = Step(j, MigrationStep.DetectProcesses, () => _ops.FindProcessesUsing(src, ct), p => p.Count == 0 ? "无占用" : "占用进程：" + Describe(p));
            Step(j, MigrationStep.StopProcesses, () => ClearOccupancy(j, src, options, initial: procs, ct: ct));


            ct.ThrowIfCancellationRequested();

            // 4. 空间预检（估计值）
            Step(j, MigrationStep.SpaceCheck, () => CheckSpace(dst, item.EstimatedBytes, options));

            // 5. 备份清单
            manifest = Step(j, MigrationStep.BuildManifest, () =>
            {
                var m = _ops.BuildManifest(src, ct);
                if (m.SkippedReparsePoints > 0)
                    throw new StepFailedException($"源目录内含 {m.SkippedReparsePoints} 个联接/符号链接，自动迁移可能破坏链接结构，已中止");
                if (m.DriverFiles > 0)
                    throw new StepFailedException($"源目录含 {m.DriverFiles} 个驱动文件（.sys），已中止");
                if (m.Inaccessible > 0)
                    throw new StepFailedException($"源目录有 {m.Inaccessible} 个条目无法读取，已中止以免数据丢失");
                _store.SaveManifest(item.Id, m);
                return m;
            }, m => $"{m.Files.Count} 个文件，{Scanning.SizeFormatter.Format(m.TotalBytes)}");
            Step(j, MigrationStep.SpaceCheck, () => CheckSpace(dst, manifest.TotalBytes, options));

            ct.ThrowIfCancellationRequested();

            // 6. 复制
            Step(j, MigrationStep.Copy, () =>
            {
                if (!j.TargetPreExisted) { _ops.CreateDirectory(dst); j.TargetCreated = true; }
                j.CopyStarted = true;
                _store.Save(j);
                var r = CopyTreeWithRetry(j, src, dst, options, copyLogFile, ct);
                if (!r.Success) throw new StepFailedException(CopyFailureMessage(r, src, copyLogFile));
                return r.Detail;
            });

            // 7. 校验（失败时对缺失/大小不一致的文件定点补拷并重试，以源目录当前状态为准）
            manifest = VerifyWithRetry(j, src, dst, manifest, options, copyLogFile, ct);
            _store.SaveManifest(item.Id, manifest);

            // 切换前再清理一次占用（复制期间可能有程序/服务被拉起）
            var late = _ops.FindProcessesUsing(src, ct);
            if (late.Count > 0)
                ClearOccupancy(j, src, options, initial: late, ct: ct);

            // 8. 原目录改名为备份（先清只读；遇拒绝访问则查占用、按授权强杀后重试）
            var backup = MakeBackupPath(src, _clock());
            Step(j, MigrationStep.RenameSource, () =>
            {
                if (_ops.DirectoryExists(backup)) throw new StepFailedException("备份路径已存在：" + backup);
                j.BackupPath = backup;
                _store.Save(j);
                RenameSourceWithRetry(j, src, backup, options, ct);
                j.SourceRenamed = true;
                // 有些程序以"允许删除/改名"的共享方式打开文件，改名会成功但它们会继续写入备份目录——此时必须回滚
                var holders = _ops.FindProcessesUsing(backup, ct);
                if (holders.Count > 0)
                    throw new StepFailedException(BusyMessage(src, holders, "改名后发现仍有程序持有该目录中的文件", options));
                return backup;
            });

            // 9. 建联接
            Step(j, MigrationStep.CreateJunction, () =>
            {
                _ops.CreateJunction(src, dst);
                j.JunctionCreated = true;
                var t = _ops.GetJunctionTarget(src);
                if (t is null || !WinPath.EqualsPath(t, dst)) throw new StepFailedException($"联接目标不符：{t ?? "(无)"}");
                return $"{src} ⇒ {dst}";
            });

            // 10. 冒烟
            Step(j, MigrationStep.SmokeTest, () =>
            {
                var s = _ops.SmokeTest(src, dst, manifest);
                if (!s.Ok) throw new StepFailedException("冒烟测试失败：" + s.Detail);
                return s.Detail;
            });

            j.Outcome = ItemOutcome.Succeeded;
            _store.Save(j);

            // 11. 可选删除备份（失败不回滚，仅提示）
            if (options.DeleteBackupOnSuccess)
            {
                try
                {
                    _ops.DeleteTree(backup);
                    j.BackupDeleted = true;
                    j.Add(MigrationStep.DeleteBackup, StepStatus.Succeeded, backup);
                }
                catch (Exception ex)
                {
                    j.Add(MigrationStep.DeleteBackup, StepStatus.Failed, ex.Message);
                    _log.Warn($"删除备份失败（迁移本身已成功）：{ex.Message}");
                }
                _store.Save(j);
            }

            RestartStoppedServices(j);
            _log.Info($"迁移成功：{item.DisplayName}");
            return ToResult(j, manifest, "迁移成功" + (j.BackupDeleted ? "，已删除备份" : $"，备份保留在 {j.BackupPath}（确认程序正常后可删除以释放空间）"));
        }
        catch (Exception ex)
        {
            var reason = ex is StepFailedException ? ex.Message : ex is OperationCanceledException ? "用户取消" : $"{ex.GetType().Name}: {ex.Message}";
            _log.Error($"迁移失败：{item.DisplayName}：{reason}，开始回滚");
            var ok = Rollback(j);
            RestartStoppedServices(j);
            j.Outcome = ok ? ItemOutcome.RolledBack : ItemOutcome.RollbackFailed;
            _store.Save(j);
            var msg = ok ? $"失败并已回滚：{reason}" : $"失败且回滚未完成：{reason}。请勿删除 {j.BackupPath ?? j.SourcePath}，按日志手工恢复";
            var failed = ToResult(j, manifest, msg);
            if (ok && SubfolderFallback.ShouldTrigger(options, ex, fallbackDepth, manifest?.TotalBytes ?? item.EstimatedBytes))
                return RunSubfolderFallback(item, options, copyLogFile, ct, fallbackDepth, failed);
            return failed;
        }
    }

    /// <summary>按 journal 反向回滚。返回是否完全恢复。</summary>
    public bool Rollback(MigrationJournal j)
    {
        bool ok = true;
        void Try(string what, Action a)
        {
            try { a(); j.Add(MigrationStep.Rollback, StepStatus.Succeeded, what); _log.Info("回滚：" + what); }
            catch (Exception ex) { ok = false; j.Add(MigrationStep.Rollback, StepStatus.Failed, $"{what}：{ex.Message}"); _log.Error($"回滚失败：{what}：{ex.Message}"); }
            _store.Save(j);
        }

        if (j.JunctionCreated || (j.SourceRenamed && _ops.IsReparsePoint(j.SourcePath)))
            Try("删除联接 " + j.SourcePath, () => { _ops.RemoveJunction(j.SourcePath); j.JunctionCreated = false; });

        if (j.SourceRenamed && j.BackupPath != null)
        {
            if (!ok)
            {
                j.Add(MigrationStep.Rollback, StepStatus.Skipped, "联接未删除，跳过还原改名");
            }
            else if (_ops.DirectoryExists(j.SourcePath))
            {
                ok = false;
                j.Add(MigrationStep.Rollback, StepStatus.Failed, "原路径被占用，无法把备份改回原名：" + j.BackupPath);
            }
            else
            {
                Try($"备份改回原名 {j.BackupPath} → {j.SourcePath}", () => { _ops.MoveDirectory(j.BackupPath, j.SourcePath); j.SourceRenamed = false; });
            }
        }

        // 只有在原数据确认回到原位时才删除目标副本
        if (ok && (j.TargetCreated || j.CopyStarted) && _ops.DirectoryExists(j.SourcePath) && !_ops.IsReparsePoint(j.SourcePath))
        {
            if (_ops.DirectoryExists(j.TargetPath))
                Try("删除目标副本 " + j.TargetPath, () =>
                {
                    _ops.DeleteTree(j.TargetPath);
                    if (j.TargetPreExisted) _ops.CreateDirectory(j.TargetPath);
                });
        }
        return ok;
    }

    // ---------------- 还原与删除备份 ----------------

    /// <summary>
    /// 撤销一次成功的迁移：把目标内容复制回 C 盘临时目录，校验后删除联接并改名为原路径。
    /// </summary>
    public ItemResult Restore(MigrationRecordRef record, MigrationOptions options, bool deleteTargetAfter, string? copyLogFile = null, CancellationToken ct = default)
    {
        var j = new MigrationJournal { ItemId = record.Id, DisplayName = record.DisplayName, SourcePath = record.SourcePath, TargetPath = record.TargetPath, BackupPath = record.BackupPath };
        var src = record.SourcePath;
        var dst = record.TargetPath;
        string? temp = null;
        bool junctionRemoved = false;
        try
        {
            Step(j, MigrationStep.Precheck, () =>
            {
                var t = _ops.GetJunctionTarget(src);
                if (t is null || !WinPath.EqualsPath(t, dst)) throw new StepFailedException("原路径不是指向记录目标的联接，无法自动还原");
                if (!_ops.DirectoryExists(dst)) throw new StepFailedException("目标目录不存在：" + dst);
                return "OK";
            });

            var procs = _ops.FindProcessesUsing(dst, ct);
            if (procs.Count > 0)
                Step(j, MigrationStep.StopProcesses, () => ClearOccupancy(j, dst, options, initial: procs, ct: ct));

            // 迁移后程序写入的是目标盘上的数据，C 盘备份已过期，所以总是从目标复制回来
            var manifest = Step(j, MigrationStep.BuildManifest, () => _ops.BuildManifest(dst, ct), m => $"{m.Files.Count} 个文件");
            Step(j, MigrationStep.SpaceCheck, () => CheckSpace(src, manifest.TotalBytes, options));
            temp = WinPath.Normalize(src) + ".cdm-restore-" + _clock().ToString("yyyyMMddHHmmss");
            Step(j, MigrationStep.Copy, () =>
            {
                _ops.CreateDirectory(temp);
                var r = _ops.CopyTree(dst, temp, options.CopyThreads, copyLogFile, ct);
                if (!r.Success) throw new StepFailedException($"复制回 C 盘失败（{r.ExitCode}）：{r.Detail}");
                return r.Detail;
            });
            manifest = VerifyWithRetry(j, dst, temp, manifest, options, copyLogFile, ct);

            Step(j, MigrationStep.Restore, () =>
            {
                _ops.RemoveJunction(src);
                junctionRemoved = true;
                _ops.MoveDirectory(temp, src);
                temp = null;
                return "已从目标盘复制回原位置";
            });

            if (deleteTargetAfter)
            {
                try { _ops.DeleteTree(dst); j.Add(MigrationStep.DeleteBackup, StepStatus.Succeeded, "已删除目标盘副本 " + dst); }
                catch (Exception ex) { j.Add(MigrationStep.DeleteBackup, StepStatus.Failed, ex.Message); }
            }
            RestartStoppedServices(j);
            j.Outcome = ItemOutcome.Succeeded;
            _store.Save(j);
            var staleBackup = record.BackupPath != null && _ops.DirectoryExists(record.BackupPath)
                ? $"；迁移时的旧备份 {record.BackupPath} 已过期，可在确认后手动删除" : "";
            return ToResult(j, null, "已还原到 C 盘原位置" + (deleteTargetAfter ? "" : $"（目标盘副本 {dst} 保留，可手动删除）") + staleBackup);
        }
        catch (Exception ex)
        {
            var reason = ex is StepFailedException ? ex.Message : ex.Message;
            bool ok = true;
            if (junctionRemoved && !_ops.DirectoryExists(src))
            {
                try { _ops.CreateJunction(src, dst); j.Add(MigrationStep.Rollback, StepStatus.Succeeded, "已重新建立联接"); }
                catch (Exception e2) { ok = false; j.Add(MigrationStep.Rollback, StepStatus.Failed, e2.Message); }
            }
            if (temp != null && _ops.DirectoryExists(temp))
            {
                try { _ops.DeleteTree(temp); } catch { /* 留给用户手工删除 */ }
            }
            RestartStoppedServices(j);
            j.Outcome = ok ? ItemOutcome.RolledBack : ItemOutcome.RollbackFailed;
            _store.Save(j);
            return ToResult(j, null, (ok ? "还原失败，已保持迁移状态：" : "还原失败且未能恢复联接：") + reason);
        }
    }

    /// <summary>删除迁移留下的 C 盘备份。默认仅在联接健康且目标体积大致不小于备份时删除；force 表示用户已确认警告。</summary>
    public ItemResult DeleteBackup(MigrationRecordRef record, bool force = false)
    {
        var j = new MigrationJournal { ItemId = record.Id, DisplayName = record.DisplayName, SourcePath = record.SourcePath, TargetPath = record.TargetPath, BackupPath = record.BackupPath };
        TreeDeleteResult? treeResult = null;
        IReadOnlyList<LockHolder> holders = Array.Empty<LockHolder>();
        var pendingReboot = false;
        try
        {
            Step(j, MigrationStep.DeleteBackup, () =>
            {
                if (record.BackupPath is null) throw new StepFailedException("记录中没有备份路径");
                var b = WinPath.Normalize(record.BackupPath);
                if (!CdmBackup.TryParse(b, out var original, out _) ||
                    !b.StartsWith(WinPath.Normalize(record.SourcePath) + CdmBackup.Marker, StringComparison.OrdinalIgnoreCase) ||
                    !WinPath.EqualsPath(original, record.SourcePath))
                    throw new StepFailedException("备份路径格式不符，拒绝删除：" + b);

                var junction = _ops.GetJunctionTarget(record.SourcePath);
                var targetExists = !string.IsNullOrEmpty(record.TargetPath) && _ops.DirectoryExists(record.TargetPath);
                DirectoryStats backupStats = DirectoryStats.Empty, targetStats = DirectoryStats.Empty;
                try { if (_ops.DirectoryExists(b)) backupStats = _ops.MeasureDirectory(b); } catch (Exception ex) { _log.Warn("统计备份大小失败：" + ex.Message); }
                DirectoryStats? targetStatsOrNull = null;
                try { if (targetExists) { targetStats = _ops.MeasureDirectory(record.TargetPath); targetStatsOrNull = targetStats; } }
                catch (Exception ex) { _log.Warn("统计目标大小失败：" + ex.Message); }

                var ev = CdmBackup.Evaluate(b, backupStats, junction, targetExists, targetStatsOrNull,
                    new MigrationRecord { Id = record.Id, DisplayName = record.DisplayName, SourcePath = record.SourcePath, TargetPath = record.TargetPath, BackupPath = b, State = RecordState.Migrated });
                if (!ev.IsSafeToDelete)
                {
                    var detail = string.Join("；", ev.Warnings);
                    if (!force)
                        throw new StepFailedException("安全检查未通过，未删除备份：" + detail + "。如仍要删除，请在界面中确认警告后重试。");
                    _log.Warn("用户已确认警告，仍将删除备份 " + b + "：" + detail);
                }

                if (!_ops.DirectoryExists(b)) return "备份已不存在";
                try { _ops.ClearReadOnlyAttributes(b); }
                catch (Exception ex) { _log.Warn("清除备份只读属性时出错（继续尝试删除）：" + ex.Message); }
                if (_backupDeleter is null)
                {
                    _ops.DeleteTree(b);
                    j.BackupDeleted = true;
                    return "已删除 " + b;
                }

                var r = _backupDeleter.Delete(b, scheduleOnReboot: false);
                treeResult = r;
                if (r.Deleted)
                {
                    j.BackupDeleted = true;
                    return $"已删除 {b}（释放 {SizeFormatter.Format(r.FreedBytes)}）";
                }
                // 只读地查明占用者（句柄表 + 已加载模块）；不结束任何进程、不关闭句柄
                if (r.LockedFiles.Count > 0 && _holderFinder != null)
                {
                    try
                    {
                        holders = _holderFinder.FindHolders(b, r.LockedFiles.Select(l => l.Path).ToList(), TimeSpan.FromSeconds(20));
                        foreach (var h in holders)
                            _log.Info($"占用：{h.ExeName}（PID {h.Pid}{(h.IsProtected ? "，受保护进程，不会结束" : "")}）{h.How} {h.HeldPath}");
                    }
                    catch (Exception ex) { _log.Warn("查找占用进程失败：" + ex.Message); }
                }
                r = _backupDeleter.ScheduleOnReboot(r);
                treeResult = r;
                var msg = BackupDeleteMessages.Describe(r, holders);
                if (!r.PendingRebootComplete) throw new StepFailedException(msg);
                pendingReboot = true;
                return msg;
            });
            if (pendingReboot && treeResult != null)
            {
                j.Outcome = ItemOutcome.PartialSuccess;
                return ToResult(j, null, BackupDeleteMessages.Describe(treeResult, holders)) with
                {
                    BackupPendingReboot = true,
                    PendingRebootPaths = treeResult.PendingReboot,
                    BytesFreed = treeResult.FreedBytes,
                };
            }
            j.Outcome = ItemOutcome.Succeeded;
            return ToResult(j, null, "备份已删除，C 盘空间已释放") with { BytesFreed = treeResult?.FreedBytes ?? 0 };
        }
        catch (Exception ex)
        {
            j.Outcome = ItemOutcome.Skipped;
            var freed = treeResult?.FreedBytes ?? 0;
            var text = ex.Message.StartsWith("未能完全删除备份", StringComparison.Ordinal) ? ex.Message : "未删除备份：" + ex.Message;
            return ToResult(j, null, text) with { BytesFreed = freed };
        }
    }

    // ---------------- 校验与补拷 ----------------

    /// <summary>
    /// 校验目标与清单；不一致时最多 <see cref="MigrationOptions.VerifyRetryCount"/> 次：
    /// 再确认占用进程已退出 → 记录源文件当前状态 → 只补拷不一致的文件 → 再读源状态 → 以源当前状态更新清单（写日志）→ 完整再校验。
    /// 只有"目标与源当前状态一致，且补拷期间源文件没有再变化"才算通过；源仍在变化说明还有程序在写，判定失败。
    /// 不会为了通过而放宽大小比较或忽略任何文件。
    /// </summary>
    private FileManifest VerifyWithRetry(MigrationJournal j, string from, string to, FileManifest manifest, MigrationOptions options, string? logFile, CancellationToken ct)
    {
        j.Add(MigrationStep.Verify, StepStatus.Started);
        var v = VerifyResult.Compare(manifest, _ops.ListFiles(to, ct));
        if (v.Ok)
        {
            var ok = v.Summary + (v.ExtraFiles > 0 ? $"（目标多出 {v.ExtraFiles} 个复制期间新建的文件）" : "");
            j.Add(MigrationStep.Verify, StepStatus.Succeeded, ok);
            _log.Info($"[Verify] {ok}");
            _store.Save(j);
            return manifest;
        }

        _log.Warn($"[Verify] 首次{v.Summary}；开始定点补拷（最多 {options.VerifyRetryCount} 次）");
        j.Add(MigrationStep.Verify, StepStatus.Failed, "首次" + v.Summary + "，进入定点补拷");
        _store.Save(j);

        IReadOnlyList<string> unstable = Array.Empty<string>();
        var bad = v.MismatchedPaths;
        for (int attempt = 1; attempt <= options.VerifyRetryCount; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bad = v.MismatchedPaths;
            var volatileCount = bad.Count(VolatileFiles.IsVolatile);
            _log.Info($"[补拷 {attempt}/{options.VerifyRetryCount}] {bad.Count} 个文件（其中 Chromium/Electron 可变文件 {volatileCount} 个）：{Preview(bad)}");

            // 再次清理占用（含服务拉起的新 PID）
            var procs = _ops.FindProcessesUsing(from, ct);
            if (procs.Count > 0)
                ClearOccupancy(j, from, options, initial: procs, ct: ct);

            if (options.RetryDelayMilliseconds > 0) Thread.Sleep(options.RetryDelayMilliseconds);

            var before = Stamps(from, bad);
            var r = _ops.CopyFiles(from, to, bad, logFile, ct);
            if (!r.Success)
                throw new StepFailedException($"定点补拷失败（robocopy 退出码 {r.ExitCode}）：{r.Detail}。文件可能仍被占用，{ExitHint(from)}");
            var after = Stamps(from, bad);
            unstable = bad.Where(p => before[p] != after[p]).ToList();

            // 以源目录当前状态为准更新清单，并逐项记录（不静默丢弃）
            var expected = manifest.Files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
            foreach (var (rel, stamp) in after)
            {
                expected.TryGetValue(rel, out var old);
                var tag = VolatileFiles.IsVolatile(rel) ? "[可变]" : "[普通]";
                if (stamp is null) _log.Warn($"[补拷] {tag} {rel}：源中已不存在（被应用删除），从清单移除");
                else if (old is null || old.Length != stamp.Length) _log.Info($"[补拷] {tag} {rel}：清单 {old?.Length.ToString() ?? "无"} 字节 → 源当前 {stamp.Length} 字节，已按源当前状态重新复制");
            }
            manifest = manifest.WithUpdated(after);

            v = VerifyResult.Compare(manifest, _ops.ListFiles(to, ct));
            if (unstable.Count > 0)
                _log.Warn($"[补拷 {attempt}] 复制过程中源文件仍在变化：{Preview(unstable)}");
            if (v.Ok && unstable.Count == 0)
            {
                var msg = $"第 {attempt} 次定点补拷后校验通过（{bad.Count} 个文件已按源当前状态重新复制，其中可变文件 {volatileCount} 个）";
                j.Add(MigrationStep.Verify, StepStatus.Succeeded, msg);
                _log.Info($"[Verify] {msg}");
                _store.Save(j);
                return manifest;
            }
            j.Add(MigrationStep.Verify, StepStatus.Failed, $"第 {attempt} 次补拷后：{v.Summary}；源仍在变化 {unstable.Count} 个");
            _store.Save(j);
        }

        // 全部重试仍失败：给出可操作的中文原因
        var stillBusy = _ops.FindProcessesUsing(from, ct);
        if (stillBusy.Count > 0)
            throw new StepFailedException(BusyMessage(from, stillBusy, $"多次补拷后校验仍失败（{Preview(v.MismatchedPaths.Count > 0 ? v.MismatchedPaths : unstable)}）", options));
        if (unstable.Count > 0)
            throw new StepFailedException(
                $"多次补拷后仍有 {unstable.Count} 个文件在被写入（{Preview(unstable)}），说明仍有程序（可能是托盘/后台进程或 WebView2 子进程）在使用该目录，但未能识别出具体进程。{ExitHint(from)}");
        throw new StepFailedException($"多次补拷后{v.Summary}。{ExitHint(from)}");
    }

    private Dictionary<string, FileStamp?> Stamps(string root, IEnumerable<string> rels) =>
        rels.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(r => r, r => _ops.GetFileStamp(WinPath.Combine(root, r)), StringComparer.OrdinalIgnoreCase);

    private static string Preview(IReadOnlyList<string> paths) =>
        paths.Count == 0 ? "无" : string.Join(", ", paths.Take(5)) + (paths.Count > 5 ? $" 等 {paths.Count} 个" : "");

    /// <summary>
    /// 对占用进程：若 PID 是专用 Windows 服务宿主（非 svchost / 非受保护），且允许强制结束或允许停服务，
    /// 则临时停止该服务（结束后恢复），而不是只杀进程以免被服务拉起；否则沿用现有关闭/结束逻辑。
    /// </summary>
    private (List<ProcessRef> Alive, List<ServiceRef> Stopped) ReleaseHolders(MigrationJournal j, IReadOnlyList<ProcessRef> holders, MigrationOptions options)
    {
        var hosted = ServiceHostMatcher.Select(holders, _ops.FindServicesByPids(holders.Select(p => p.Pid).ToList()));
        var servicePids = hosted.Select(h => h.Process.Pid).ToHashSet();
        var toClose = holders.Where(p => !servicePids.Contains(p.Pid)).ToList();
        var alive = new List<ProcessRef>();
        var force = options.AllowForceKill;

        if (toClose.Count > 0)
        {
            var still = _ops.CloseProcesses(toClose, force, TimeSpan.FromSeconds(options.ProcessCloseTimeoutSeconds));
            j.StoppedProcesses.AddRange(toClose.Where(p => !still.Any(a => a.Pid == p.Pid)).Select(p => $"{p.Name}({p.Pid})"));
            alive.AddRange(still);
        }

        var stopped = new List<ServiceRef>();
        var canStopHosted = force || options.AllowStopRelatedServices;
        if (hosted.Count > 0 && canStopHosted)
        {
            try
            {
                stopped = _ops.StopServices(hosted.Select(h => h.Service).ToList(),
                    TimeSpan.FromSeconds(Math.Max(15, options.ProcessCloseTimeoutSeconds))).ToList();
            }
            catch (Exception ex)
            {
                _log.Warn($"按占用 PID 停止服务失败：{ex.Message}");
            }
            foreach (var s in stopped)
            {
                if (!j.ServicesToRestart.Any(x => x.ServiceName.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase)))
                    j.ServicesToRestart.Add(s);
                var match = hosted.FirstOrDefault(h => h.Service.ServiceName.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    _log.Info(ServiceHostMatcher.StoppedLogLine(match));
            }
            var stoppedNames = stopped.Select(s => s.ServiceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var h in hosted)
            {
                if (!stoppedNames.Contains(h.Service.ServiceName))
                    alive.Add(h.Process);
            }
        }
        else
        {
            foreach (var h in hosted) alive.Add(h.Process);
        }

        return (alive, stopped);
    }

    /// <summary>
    /// 多轮清理占用：关进程 →（可选）停相关服务 → 等待 → 再 FindProcessesUsing。
    /// 若出现新 PID（如 WPS 云服务自启）且仍允许强制，则再杀一轮；有限次后失败并给出中文提示。
    /// </summary>
    private string ClearOccupancy(MigrationJournal j, string dir, MigrationOptions options, IReadOnlyList<ProcessRef>? initial = null, CancellationToken ct = default)
    {
        var rounds = Math.Max(1, options.ProcessStopRounds);
        var budget = TimeSpan.FromSeconds(Math.Max(1, options.OccupancyClearBudgetSeconds));
        var deadline = DateTime.UtcNow + budget;
        IReadOnlyList<ProcessRef> procs = initial ?? _ops.FindProcessesUsing(dir, ct);
        var related = options.AllowStopRelatedServices ? _ops.FindRelatedServices(dir) : Array.Empty<ServiceRef>();
        var runningSvc = related.Where(s => s.Status.Equals("Running", StringComparison.OrdinalIgnoreCase)).ToList();

        if (procs.Count == 0 && runningSvc.Count == 0)
            return "无需关闭";

        if (procs.Count > 0 && !options.AllowCloseProcesses)
            throw new StepFailedException(BusyMessage(dir, procs, "目录正被使用且未允许自动关闭程序", options));

        for (int round = 1; round <= rounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
                throw new StepFailedException(BusyMessage(dir, procs, $"清理占用已超过 {options.OccupancyClearBudgetSeconds} 秒时限，仍有进程占用", options));

            procs = (round == 1 && initial != null) ? initial : _ops.FindProcessesUsing(dir, ct);
            related = options.AllowStopRelatedServices ? _ops.FindRelatedServices(dir) : Array.Empty<ServiceRef>();
            runningSvc = related.Where(s => s.Status.Equals("Running", StringComparison.OrdinalIgnoreCase)).ToList();

            if (procs.Count == 0 && runningSvc.Count == 0)
                return SummarizeCleared(j);

            _log.Info($"[占用清理 {round}/{rounds}] 进程 {procs.Count} 个：{Describe(procs)}；相关运行中服务 {runningSvc.Count} 个：{DescribeServices(runningSvc)}");

            if (procs.Count > 0)
            {
                var force = options.AllowForceKill;
                var (alive, _) = ReleaseHolders(j, procs, options);
                if (alive.Count > 0 && !force)
                    throw new StepFailedException(BusyMessage(dir, alive, "以下进程未能自动关闭", options));
            }

            if (options.AllowStopRelatedServices && runningSvc.Count > 0)
            {
                try
                {
                    var stopped = _ops.StopServices(runningSvc, TimeSpan.FromSeconds(Math.Max(15, options.ProcessCloseTimeoutSeconds)));
                    foreach (var s in stopped)
                    {
                        if (!j.ServicesToRestart.Any(x => x.ServiceName.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase)))
                            j.ServicesToRestart.Add(s);
                    }
                    _log.Info($"已临时停止服务：{DescribeServices(stopped)}（结束后将尝试恢复，不改开机启动类型）");
                }
                catch (Exception ex)
                {
                    _log.Warn($"停止相关服务失败：{ex.Message}");
                }
            }

            if (options.ProcessStopWaitMilliseconds > 0)
                Thread.Sleep(options.ProcessStopWaitMilliseconds);

            if (DateTime.UtcNow >= deadline)
                throw new StepFailedException(BusyMessage(dir, procs, $"清理占用已超过 {options.OccupancyClearBudgetSeconds} 秒时限，仍有进程占用", options));

            var again = _ops.FindProcessesUsing(dir, ct);
            var stillSvc = options.AllowStopRelatedServices
                ? _ops.FindRelatedServices(dir).Where(s => s.Status.Equals("Running", StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<ServiceRef>();

            if (again.Count == 0 && stillSvc.Count == 0)
                return SummarizeCleared(j);

            if (round == rounds)
            {
                if (again.Count > 0)
                    throw new StepFailedException(BusyMessage(dir, again, $"经 {rounds} 轮清理后仍有进程占用", options));
                throw new StepFailedException(
                    $"经 {rounds} 轮清理后仍有相关服务在运行：{DescribeServices(stillSvc)}。" + ServiceHint(dir));
            }

            if (again.Count > 0 && !options.AllowForceKill)
                throw new StepFailedException(BusyMessage(dir, again, "关闭后出现新的占用进程（可能被云服务/自启拉起）", options));

            initial = null;
            _log.Warn($"[占用清理 {round}] 仍有占用，继续下一轮：进程 {Describe(again)}；服务 {DescribeServices(stillSvc)}");
        }

        return SummarizeCleared(j);
    }

    private static string SummarizeCleared(MigrationJournal j)
    {
        var parts = new List<string>();
        if (j.StoppedProcesses.Count > 0) parts.Add("已关闭进程 " + string.Join(", ", j.StoppedProcesses.Distinct()));
        if (j.ServicesToRestart.Count > 0) parts.Add("已临时停止服务 " + DescribeServices(j.ServicesToRestart));
        return parts.Count == 0 ? "无需关闭" : string.Join("；", parts);
    }

    private void RestartStoppedServices(MigrationJournal j)
    {
        if (j.ServicesToRestart.Count == 0) return;
        try
        {
            _ops.StartServices(j.ServicesToRestart, TimeSpan.FromSeconds(30));
            _log.Info("已尝试恢复先前停止的服务：" + DescribeServices(j.ServicesToRestart));
        }
        catch (Exception ex)
        {
            _log.Warn($"恢复服务失败（不影响迁移/回滚结果，可在 services.msc 中手动启动）：{ex.Message}");
        }
    }

    internal static string AppName(string dir) => WinPath.GetName(dir);

    internal static string ServiceHint(string dir) =>
        KnownAppServices.LooksLikeWpsFamily(dir)
            ? "请打开 services.msc，手动停止「WPS 云服务」以及名称含 WPS/Kingsoft 的相关服务后重试；也可在迁移计划中勾选\"迁移前临时停止相关 Windows 服务\"。"
            : "请在 services.msc 中停止与该应用相关的服务后重试。";

    internal static string ExitHint(string dir)
    {
        var name = AppName(dir);
        var hint = $"请彻底退出「{name}」（包括系统托盘图标和后台进程；必要时在 任务管理器 > 详细信息 中结束相关进程），然后重试。";
        if (KnownAppServices.LooksLikeWpsFamily(dir))
            hint += " WPS 用户请结束 wps、wpscloudsvr、promecefpluginhost 等进程，并在 services.msc 中停止「WPS 云服务」等服务。";
        return hint;
    }


    /// <summary>
    /// 改名前清除只读属性；Move 遇 IOException/UnauthorizedAccessException 时有限次重试：
    /// 再查占用（Restart Manager + 探测）→ 若仍无线索或改名仍被拒绝，则深度查找占用 →
    /// 对可杀进程按计划强制结束整树 → 等待 → 再 Move。
    /// 不杀 System/csrss/lsass/explorer/MsMpEng/svchost 等；杀不了或未授权则列出进程名/PID/映像路径。
    /// 深度查找只在管理员 Helper 中按需进行，不关闭其他进程的句柄。
    /// </summary>
    private void RenameSourceWithRetry(MigrationJournal j, string src, string backup, MigrationOptions options, CancellationToken ct)
    {
        try { _ops.ClearReadOnlyAttributes(src); }
        catch (Exception ex) { _log.Warn("清除只读属性时出错（继续尝试改名）：" + ex.Message); }

        var retries = Math.Max(1, options.RenameRetryCount);
        Exception? last = null;
        int deepScans = 0;
        for (int attempt = 1; attempt <= retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                _ops.MoveDirectory(src, backup);
                if (attempt > 1) _log.Info($"[改名] 第 {attempt} 次尝试成功");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                _log.Warn($"[改名 {attempt}/{retries}] 失败：{ex.GetType().Name}: {ex.Message}");

                var holders = _ops.FindProcessesUsing(src, ct).ToList();
                // Restart Manager 未找到占用，或改名仍然失败：按需深度查找（最多两次，受总时限约束）
                if (_handleScanner != null && deepScans < 2 && (holders.Count == 0 || attempt > 1))
                {
                    deepScans++;
                    holders = MergeDeepScan(holders, src, options, ct);
                }

                if (holders.Count > 0)
                {
                    var protectedOnes = holders.Where(p => KnownAppProcesses.IsProtectedFromKill(p.Name)).ToList();
                    var others = holders.Where(p => !KnownAppProcesses.IsProtectedFromKill(p.Name)).ToList();

                    if (others.Count > 0 && options.AllowCloseProcesses)
                    {
                        var force = options.AllowForceKill;
                        if (!force && attempt == retries)
                            throw new RenameAccessDeniedException(BusyMessage(src, holders, "改名被拒绝访问，以下程序持有该目录的句柄", options), holders);
                        _log.Info($"[改名] 发现占用进程 {DescribeDetailed(holders)}，尝试" + (force ? "强制结束或临时停止其服务" : "请求关闭"));
                        var (alive, _) = ReleaseHolders(j, others, options);
                        if (alive.Count > 0 && (attempt == retries || !force))
                        {
                            var still = holders.Where(h => alive.Any(a => a.Pid == h.Pid) || protectedOnes.Any(p => p.Pid == h.Pid)).ToList();
                            throw new RenameAccessDeniedException(BusyMessage(src, still, "改名被拒绝访问，以下程序仍持有句柄且未能关闭", options), still);
                        }
                    }
                    else if (others.Count == 0 || !options.AllowCloseProcesses)
                    {
                        // 仅有受保护进程，或未允许关闭
                        if (attempt == retries)
                            throw new RenameAccessDeniedException(BusyMessage(src, holders, "改名被拒绝访问，以下程序持有该目录的句柄", options), holders);
                    }
                }
                else if (attempt == retries)
                {
                    throw new RenameAccessDeniedException(
                        $"改名失败（拒绝访问）：{ex.Message}。未识别到具体占用进程，可能是杀毒软件、Windows 搜索索引或筛选器驱动短暂锁定。" +
                        "请稍等片刻后重试；若反复失败，请检查「受控文件夹访问」是否拦截，或暂时排除该目录后重试。");
                }

                if (options.RenameRetryDelayMilliseconds > 0)
                    Thread.Sleep(options.RenameRetryDelayMilliseconds);
            }
        }

        throw new RenameAccessDeniedException($"改名失败：{last?.Message ?? "未知错误"}");
    }

    /// <summary>调用深度查找占用，把新发现的进程合并进已有列表并记中文日志（含句柄表统计）。</summary>
    private List<ProcessRef> MergeDeepScan(List<ProcessRef> holders, string src, MigrationOptions options, CancellationToken ct)
    {
        HandleScanResult scan;
        try
        {
            var seconds = Math.Max(1, options.DeepHandleLookupTimeoutSeconds);
            scan = _handleScanner!.FindOccupants(src, TimeSpan.FromSeconds(seconds), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("深度查找占用失败：" + ex.Message);
            return holders;
        }

        var failedNames = scan.OpenProcessFailedNames is { Count: > 0 }
            ? "（" + string.Join("、", scan.OpenProcessFailedNames) + (scan.OpenProcessFailedCount > scan.OpenProcessFailedNames.Count ? "…" : "") + "）"
            : "";
        var tableNote = scan.TableUnavailable ? "系统句柄表未能在时限内读取；" : "";
        _log.Info(
            $"深度查找占用：{tableNote}系统句柄共 {scan.SystemHandlesEnumerated} 个，其中已检查 File 类型 {scan.FileHandlesConsidered} 个；" +
            $"无法打开的进程 {scan.OpenProcessFailedCount} 个{failedNames}；匹配 {scan.Occupants.Count} 个。");

        LogMinifilters();

        var found = scan.Occupants;
        if (found.Count == 0)
        {
            var fallbackHint = options.AllowSubfolderFallback
                ? "将尝试改为逐个迁移符合条件的子目录。"
                : "可在迁移计划中勾选「顶层目录被锁时自动改为迁移子目录」。";
            _log.Info(
                "深度查找占用：未发现持有该目录句柄的进程。很可能是自我保护筛选器驱动或受保护进程在锁定该目录" +
                "（例如腾讯 QQProtect 自我保护），因此句柄扫描看不到占用者。" + fallbackHint);
            return holders;
        }

        _log.Info("深度查找占用：发现 " + found.Count + " 个进程占用：" + string.Join("、", found.Select(o => o.Describe())));
        foreach (var o in found)
        {
            var idx = holders.FindIndex(h => h.Pid == o.Pid);
            if (idx < 0) { holders.Add(o.ToProcessRef()); continue; }
            if (string.IsNullOrEmpty(holders[idx].HeldPath) && !string.IsNullOrEmpty(o.SampleHandlePath))
                holders[idx] = holders[idx] with { HeldPath = o.SampleHandlePath };
        }
        return holders;
    }

    private void LogMinifilters()
    {
        if (_minifilters is null) return;
        try
        {
            var names = _minifilters.ListLoadedFilters();
            if (names.Count == 0)
            {
                _log.Info("已加载的文件系统筛选器：未能列出（仅诊断，不会对它们做任何操作）。");
                return;
            }
            _log.Info("已加载的文件系统筛选器（仅诊断，不会对它们做任何操作）：" + string.Join("、", names));
        }
        catch (Exception ex)
        {
            _log.Warn("列出文件系统筛选器失败（仅诊断，已忽略）：" + ex.Message);
        }
    }

    /// <summary>顶层回滚完成后，逐个迁移符合条件的直接子目录；每个子目录独立 journal 与回滚。</summary>
    private ItemResult RunSubfolderFallback(MigrationItem item, MigrationOptions options, string? copyLogFile, CancellationToken ct, int fallbackDepth, ItemResult topLevelFailure)
    {
        _log.Info($"顶层目录改名被拒绝且未找到可结束的占用进程，已回滚顶层尝试。改为逐个迁移符合条件的子目录：{item.SourcePath}");
        IReadOnlyList<string> children;
        try { children = _ops.ListChildDirectories(item.SourcePath); }
        catch (Exception ex)
        {
            _log.Warn("枚举子目录失败：" + ex.Message);
            return topLevelFailure;
        }

        var entries = new List<SubfolderEntry>();
        foreach (var dir in children)
        {
            var name = WinPath.GetName(dir);
            var reparse = _ops.IsReparsePoint(dir);
            long bytes = 0;
            int drivers = 0;
            if (!reparse)
            {
                try
                {
                    var stats = _ops.MeasureDirectory(dir, ct);
                    bytes = stats.TotalBytes;
                    drivers = stats.DriverFiles;
                }
                catch (Exception ex)
                {
                    _log.Warn($"统计子目录 {name} 失败：{ex.Message}");
                }
            }
            entries.Add(new SubfolderEntry(dir, name, reparse, bytes, drivers));
        }

        var minBytes = options.SubfolderFallbackMinBytes > 0 ? options.SubfolderFallbackMinBytes : SubfolderFallback.DefaultMinBytes;
        var (candidates, skipped) = SubfolderFallback.Select(entries, minBytes, _reassess);
        foreach (var s in skipped)
            _log.Info($"子目录回退：跳过 {s.Name}（{s.Reason}）");

        if (candidates.Count == 0)
        {
            _log.Info("没有符合条件的可迁移子目录，保持原失败结果。");
            return topLevelFailure;
        }

        _log.Info($"子目录回退：将尝试 {candidates.Count} 个候选（阈值 {Scanning.SizeFormatter.Format(minBytes)}）。");
        var attempted = new List<ItemResult>();
        var cancelled = false;
        var logDir = string.IsNullOrEmpty(copyLogFile) ? null : Path.GetDirectoryName(copyLogFile);
        foreach (var cand in candidates)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                attempted.Add(new ItemResult
                {
                    ItemId = Guid.NewGuid(),
                    DisplayName = $"{item.DisplayName}/{cand.Name}",
                    SourcePath = cand.Path,
                    TargetPath = WinPath.Combine(item.TargetPath, cand.Name),
                    Outcome = ItemOutcome.Skipped,
                    Message = "已取消",
                });
                continue;
            }

            var child = new MigrationItem
            {
                Id = Guid.NewGuid(),
                DisplayName = $"{item.DisplayName}/{cand.Name}",
                SourcePath = cand.Path,
                TargetPath = WinPath.Combine(item.TargetPath, cand.Name),
                Risk = item.Risk,
                RiskReasons = item.RiskReasons,
                EstimatedBytes = cand.Bytes,
                UserConfirmed = true,
            };
            var childLog = logDir is null ? null : Path.Combine(logDir, $"robocopy-{child.Id:N}.log");
            _log.Info($"===== 子目录迁移：{child.DisplayName}  {child.SourcePath} → {child.TargetPath}");
            attempted.Add(ExecuteItem(child, options, childLog, ct, fallbackDepth + 1));
        }

        var summary = SubfolderFallback.Summarize(attempted, skipped, cancelled);
        var leaves = SubfolderFallback.FlattenLeaves(attempted);
        var migrated = leaves.Count(r => r.Outcome is ItemOutcome.Succeeded or ItemOutcome.PartialSuccess);
        var failed = leaves.Count(r => r.Outcome is ItemOutcome.RolledBack or ItemOutcome.RollbackFailed);
        var outcome = SubfolderFallback.ParentOutcome(migrated, failed);
        _log.Info(summary);
        return new ItemResult
        {
            ItemId = item.Id,
            DisplayName = item.DisplayName,
            SourcePath = item.SourcePath,
            TargetPath = item.TargetPath,
            Outcome = outcome,
            Message = summary,
            BytesMoved = leaves.Where(r => r.Outcome is ItemOutcome.Succeeded or ItemOutcome.PartialSuccess).Sum(r => r.BytesMoved),
            ChildResults = attempted,
            Steps = topLevelFailure.Steps,
        };
    }

    internal static string BusyMessage(string dir, IReadOnlyList<ProcessRef> procs, string prefix, MigrationOptions options)
    {
        var msg = $"{prefix}：{DescribeDetailed(procs)}。" +
            $"请完全退出这些程序（包括系统托盘图标和后台进程，可在 任务管理器 > 详细信息 中结束）后重试" +
            (options.AllowForceKill ? "。" : "；也可以在迁移计划中勾选\"关闭超时后强制结束\"（可能丢失未保存的数据）。") +
            (KnownAppServices.LooksLikeWpsFamily(dir) ? " " + ServiceHint(dir) : "");
        var hint = OccupancyHints.ForProtectedHolders(procs);
        if (!string.IsNullOrEmpty(hint)) msg = msg.TrimEnd() + " " + hint;
        return msg;
    }

    internal static string DescribeDetailed(IEnumerable<ProcessRef> procs) =>
        string.Join("、", procs.Select(DescribeHolder));

    internal static string DescribeHolder(ProcessRef p)
    {
        var parts = new List<string> { $"PID {p.Pid}" };
        if (!string.IsNullOrEmpty(p.ImagePath)) parts.Add(p.ImagePath);
        if (!string.IsNullOrEmpty(p.HeldPath)) parts.Add("占用 " + p.HeldPath);
        return $"{p.Name}（{string.Join("，", parts)}）";
    }

    internal static string CopyFailureMessage(CopyResult r, string source, string? logFile)
    {
        var failures = RobocopyLog.ParseUnilogFile(logFile);
        if (failures.Count > 0) return RobocopyLog.FormatFailure(r.ExitCode, failures, r.Detail);
        var hint = RobocopyLog.BrowserExitHint(new[] { source });
        var msg = string.IsNullOrWhiteSpace(r.Detail)
            ? $"复制失败（robocopy 退出码 {r.ExitCode}）"
            : (r.Detail.Contains("复制失败", StringComparison.Ordinal) ? r.Detail : $"复制失败（robocopy 退出码 {r.ExitCode}）：{r.Detail}");
        if (!string.IsNullOrEmpty(hint) && !msg.Contains(hint, StringComparison.Ordinal))
            msg = msg.TrimEnd() + Environment.NewLine + hint;
        return msg;
    }

    /// <summary>robocopy 退出码 ≥8 时，先按计划清理占用（服务则临时停止，否则结束进程），再重试一次复制。</summary>
    private CopyResult CopyTreeWithRetry(MigrationJournal j, string src, string dst, MigrationOptions options, string? copyLogFile, CancellationToken ct)
    {
        var r = _ops.CopyTree(src, dst, options.CopyThreads, copyLogFile, ct);
        if (r.Success || r.ExitCode < 8) return r;
        _log.Warn($"复制失败（robocopy 退出码 {r.ExitCode}），先清理占用再重试一次。");
        try
        {
            var holders = _ops.FindProcessesUsing(src, ct);
            if (holders.Count > 0)
                ClearOccupancy(j, src, options, initial: holders, ct: ct);
        }
        catch (StepFailedException ex)
        {
            _log.Warn("清理占用未完全成功，仍将重试一次复制：" + ex.Message);
        }
        return _ops.CopyTree(src, dst, options.CopyThreads, copyLogFile, ct);
    }

    private static string DescribeServices(IEnumerable<ServiceRef> svcs) =>
        string.Join(", ", svcs.Select(s => $"{s.DisplayName}({s.ServiceName})"));

    // ---------------- 工具 ----------------

    private string CheckSpace(string dst, long bytes, MigrationOptions options)
    {
        var free = _ops.GetFreeBytes(dst);
        var need = (long)(bytes * options.SpaceSafetyFactor) + options.SpaceReserveBytes;
        if (free < need)
            throw new StepFailedException($"目标盘空间不足：需要 {Scanning.SizeFormatter.Format(need)}，可用 {Scanning.SizeFormatter.Format(free)}");
        return $"可用 {Scanning.SizeFormatter.Format(free)}，需要 {Scanning.SizeFormatter.Format(need)}";
    }

    private static string Describe(IEnumerable<ProcessRef> procs) => string.Join(", ", procs.Select(p => $"{p.Name}({p.Pid})"));

    private T Step<T>(MigrationJournal j, MigrationStep step, Func<T> action, Func<T, string>? describe = null)
    {
        j.Add(step, StepStatus.Started);
        _store.Save(j);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var heartbeat = new StepHeartbeat(_log, step, sw, _stepHeartbeat);
        try
        {
            var r = action();
            var detail = describe != null ? describe(r) : r?.ToString();
            j.Add(step, StepStatus.Succeeded, detail);
            _log.Info($"[{step}] {detail}");
            _store.Save(j);
            return r;
        }
        catch (Exception ex)
        {
            j.Add(step, StepStatus.Failed, ex.Message);
            _log.Error($"[{step}] 失败：{ex.Message}");
            _store.Save(j);
            throw;
        }
    }

    private static ItemResult ToResult(MigrationJournal j, FileManifest? m, string message) => new()
    {
        ItemId = j.ItemId,
        DisplayName = j.DisplayName,
        SourcePath = j.SourcePath,
        TargetPath = j.TargetPath,
        BackupPath = j.BackupPath,
        BackupDeleted = j.BackupDeleted,
        Outcome = j.Outcome,
        Message = message,
        BytesMoved = j.Outcome == ItemOutcome.Succeeded ? m?.TotalBytes ?? 0 : 0,
        Steps = j.Entries.ToList(),
    };
}

/// <summary>步骤超过心跳间隔时定期写「仍在进行」日志，便于发现卡住的步骤。</summary>
internal sealed class StepHeartbeat : IDisposable
{
    private readonly Timer? _timer;
    private int _disposed;

    public StepHeartbeat(ILog log, MigrationStep step, System.Diagnostics.Stopwatch sw, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) return;
        _timer = new Timer(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var sec = Math.Max(1, (int)sw.Elapsed.TotalSeconds);
            log.Info($"仍在进行：{step} 已用时 {sec}s");
        }, null, interval, interval);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer?.Dispose();
    }
}

/// <summary>步骤的预期失败（带用户可读原因）。</summary>
public class StepFailedException(string message) : Exception(message);

/// <summary>还原/删备份所需的迁移记录摘要。</summary>
public sealed record MigrationRecordRef(Guid Id, string DisplayName, string SourcePath, string TargetPath, string? BackupPath);
