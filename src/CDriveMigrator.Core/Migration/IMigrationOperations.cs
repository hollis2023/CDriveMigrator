namespace CDriveMigrator.Core.Migration;

public sealed record ProcessRef(int Pid, string Name, string? ImagePath, string Reason, string? HeldPath = null);

public sealed record CopyResult(bool Success, int ExitCode, string Detail);

public sealed record SmokeResult(bool Ok, string Detail);

/// <summary>
/// 迁移引擎依赖的底层操作。Windows 实现见 <c>Platform.WindowsMigrationOperations</c>（robocopy、mklink /J、Restart Manager），
/// 单元测试使用内存假实现来验证步骤顺序和回滚。
/// </summary>
public interface IMigrationOperations
{
    bool DirectoryExists(string path);
    bool IsReparsePoint(string path);
    bool IsDirectoryEmpty(string path);
    long GetFreeBytes(string path);
    /// <summary>直接子目录（含联接，不跟随）。目录不存在或无法枚举时返回空列表。</summary>
    IReadOnlyList<string> ListChildDirectories(string path);
    /// <summary>统计目录大小与特征（不跟随内部联接）。</summary>
    Models.DirectoryStats MeasureDirectory(string path, CancellationToken ct = default);

    /// <summary>找出正在使用该目录（映像路径位于其下或锁定其中文件）的进程。实现应有总体时限并可取消。</summary>
    IReadOnlyList<ProcessRef> FindProcessesUsing(string directory, CancellationToken ct = default);
    /// <summary>请求关闭进程；force=true 时超时后强制结束整棵进程树。返回仍存活的（原请求列表中的）进程；调用方应再 FindProcessesUsing 查新 PID。</summary>
    IReadOnlyList<ProcessRef> CloseProcesses(IReadOnlyList<ProcessRef> processes, bool force, TimeSpan timeout);

    /// <summary>按目录关联模式枚举相关 Windows 服务（名/显示名子串匹配，如 WPS/Kingsoft；以及映像路径片段）。</summary>
    IReadOnlyList<ServiceRef> FindRelatedServices(string directory);
    /// <summary>
    /// 按进程 PID 查找以其为宿主的 Windows 服务（EnumServicesStatusEx / QueryServiceStatusEx 的 PID 对应）。
    /// 实现应跳过已停止（PID=0）的项；共享宿主与受保护进程的过滤由调用方用 <see cref="ServiceHostMatcher"/> 完成。
    /// </summary>
    IReadOnlyList<ServiceRef> FindServicesByPids(IReadOnlyList<int> pids);
    /// <summary>停止仍在运行的服务；返回本次成功停下的服务（供结束后 Start）。不改启动类型。</summary>
    IReadOnlyList<ServiceRef> StopServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout);
    /// <summary>尝试启动服务；失败由实现记日志或抛出，由调用方决定是否掩盖。</summary>
    void StartServices(IReadOnlyList<ServiceRef> services, TimeSpan timeout);

    FileManifest BuildManifest(string directory, CancellationToken ct);
    void CreateDirectory(string path);
    CopyResult CopyTree(string source, string target, int threads, string? logFile, CancellationToken ct);
    IReadOnlyDictionary<string, long> ListFiles(string directory, CancellationToken ct);
    /// <summary>读取单个文件当前的大小/修改时间；不存在返回 null。</summary>
    FileStamp? GetFileStamp(string path);
    /// <summary>只复制指定的相对路径文件（覆盖目标），用于校验失败后的定点补拷。</summary>
    CopyResult CopyFiles(string sourceRoot, string targetRoot, IReadOnlyList<string> relativePaths, string? logFile, CancellationToken ct);
    /// <summary>清除目录树只读属性（不改 ACL）。改名/删除前调用，避免只读导致 Access denied。</summary>
    void ClearReadOnlyAttributes(string directory);
    void MoveDirectory(string from, string to);
    void CreateJunction(string linkPath, string targetPath);
    /// <summary>返回联接指向的目标（非联接返回 null）。</summary>
    string? GetJunctionTarget(string linkPath);
    /// <summary>只删除联接本身，不触及目标内容。</summary>
    void RemoveJunction(string linkPath);
    /// <summary>递归删除目录（不跟随内部联接）。</summary>
    void DeleteTree(string path);
    SmokeResult SmokeTest(string linkPath, string expectedTarget, FileManifest manifest);
}

/// <summary>Windows 服务引用（用于迁移前临时停止、结束后恢复）。</summary>
public sealed record ServiceRef(string ServiceName, string DisplayName, string Status, int? Pid = null);
