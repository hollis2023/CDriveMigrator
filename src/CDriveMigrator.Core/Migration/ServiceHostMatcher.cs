namespace CDriveMigrator.Core.Migration;

/// <summary>占用进程与其作为专用宿主的 Windows 服务之间的对应关系。</summary>
public sealed record ServiceHostMatch(ProcessRef Process, ServiceRef Service);

/// <summary>
/// 把占用进程 PID 与 Windows 服务对应起来，并排除不能安全临时停止的情况：
/// svchost 共享宿主、受保护进程名单，以及同一 PID 上挂了多个服务的进程。
/// </summary>
public static class ServiceHostMatcher
{
    public static IReadOnlyList<ServiceHostMatch> Select(
        IReadOnlyList<ProcessRef> holders,
        IReadOnlyList<ServiceRef> servicesWithPid)
    {
        if (holders.Count == 0 || servicesWithPid.Count == 0)
            return Array.Empty<ServiceHostMatch>();

        var byPid = servicesWithPid
            .Where(s => s.Pid is > 0)
            .GroupBy(s => s.Pid!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<ServiceHostMatch>();
        foreach (var p in holders)
        {
            if (p.Pid <= 0) continue;
            if (KnownAppProcesses.IsProtectedFromKill(p.Name)) continue;
            if (p.Name.Equals("svchost", StringComparison.OrdinalIgnoreCase)) continue;
            if (!byPid.TryGetValue(p.Pid, out var svcs)) continue;
            if (svcs.Count != 1) continue; // 共享宿主：一个 PID 对应多个服务，不能只停其中一个
            result.Add(new ServiceHostMatch(p, svcs[0]));
        }
        return result;
    }

    public static string StoppedLogLine(ServiceHostMatch match)
    {
        var path = string.IsNullOrWhiteSpace(match.Process.HeldPath) ? "该目录" : match.Process.HeldPath;
        var svc = string.IsNullOrWhiteSpace(match.Service.DisplayName)
                  || match.Service.DisplayName.Equals(match.Service.ServiceName, StringComparison.OrdinalIgnoreCase)
            ? match.Service.ServiceName
            : $"{match.Service.DisplayName}({match.Service.ServiceName})";
        return $"发现 {match.Process.Name}(PID {match.Process.Pid}) 占用 {path}，属于服务 {svc}，已临时停止";
    }
}
