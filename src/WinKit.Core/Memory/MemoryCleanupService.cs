namespace WinKit.Core.Memory;

/// <summary>
/// Windows-focused, fail-closed memory diagnostics and controlled cleanup service.
/// Only targets verified against the latest captured snapshot can be trimmed or terminated;
/// all actions are serialized per service instance.
/// </summary>
public sealed class MemoryCleanupService(IMemoryBackend backend)
{
    private readonly IMemoryBackend _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private SnapshotIndex? _latestSnapshot;

    private sealed record SnapshotIndex(IReadOnlyDictionary<(int ProcessId, long CreationTimeFileTime), ProcessMemoryInfo> ByIdentity);

    public static MemoryCleanupService CreateForWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("内存诊断与清理工具仅支持 Windows。");
        return new MemoryCleanupService(new WindowsMemoryBackend());
    }

    public async Task<MemorySnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = _backend.CaptureSnapshot();
                var index = new Dictionary<(int, long), ProcessMemoryInfo>(snapshot.Processes.Count);
                foreach (var process in snapshot.Processes)
                    index[(process.ProcessId, process.CreationTimeFileTime)] = process;
                _latestSnapshot = new SnapshotIndex(index);
                return snapshot;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    public Task<IReadOnlyList<ProcessActionResult>> TrimWorkingSetsAsync(
        IReadOnlyList<ProcessMemoryInfo> targets, CancellationToken cancellationToken = default)
        => ExecuteProcessActionsAsync(targets, terminate: false, cancellationToken);

    public Task<IReadOnlyList<ProcessActionResult>> TerminateProcessesAsync(
        IReadOnlyList<ProcessMemoryInfo> targets, CancellationToken cancellationToken = default)
        => ExecuteProcessActionsAsync(targets, terminate: true, cancellationToken);

    public async Task<StandbyPurgeResult> PurgeStandbyListAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _backend.PurgeStandbyList();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    public static IReadOnlyList<ProcessGroupSummary> AggregateByApplication(IReadOnlyList<ProcessMemoryInfo> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        return processes
            .GroupBy(
                process => string.IsNullOrWhiteSpace(process.Name) ? $"PID {process.ProcessId}" : process.Name,
                StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(p => p.PrivateWorkingSetBytes)
                    .ThenByDescending(p => p.PrivateCommitBytes)
                    .ThenBy(p => p.ProcessId)
                    .ToArray();
                var actionable = ordered.Count(p => !p.IsProtected);
                var firstProtectedReason = ordered.FirstOrDefault(p => p.IsProtected)?.ProtectionReason;
                var displayName = ordered[0].Name;
                if (string.IsNullOrWhiteSpace(displayName)) displayName = group.Key;
                var path = ordered.FirstOrDefault(p => !string.IsNullOrEmpty(p.ExecutablePath))?.ExecutablePath;
                return new ProcessGroupSummary(
                    GroupKey: group.Key,
                    DisplayName: displayName,
                    ExecutablePath: path,
                    Processes: ordered,
                    TotalPrivateWorkingSetBytes: ordered.Sum(p => p.PrivateWorkingSetBytes),
                    TotalWorkingSetBytes: ordered.Sum(p => p.WorkingSetBytes),
                    TotalPrivateCommitBytes: ordered.Sum(p => p.PrivateCommitBytes),
                    TotalHandleCount: ordered.Sum(p => p.HandleCount),
                    TotalThreadCount: ordered.Sum(p => p.ThreadCount),
                    ActionableProcessCount: actionable,
                    IsProtected: actionable == 0,
                    ProtectionReason: actionable == 0 ? firstProtectedReason ?? "受保护进程" : null);
            })
            .OrderByDescending(group => group.TotalPrivateWorkingSetBytes)
            .ThenByDescending(group => group.TotalPrivateCommitBytes)
            .ThenBy(group => group.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<ProcessActionResult>> ExecuteProcessActionsAsync(
        IReadOnlyList<ProcessMemoryInfo> targets, bool terminate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targets);
        // Materialize before entering the serialized gate so caller mutations cannot inject targets.
        var items = targets.ToArray();
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var snapshot = _latestSnapshot;
                if (snapshot is null)
                {
                    return (IReadOnlyList<ProcessActionResult>)items
                        .Select(item => new ProcessActionResult(item, ProcessActionStatus.Refused, 0, "没有有效的内存快照；请先刷新后再操作。"))
                        .ToArray();
                }

                var results = new List<ProcessActionResult>(items.Length);
                var seen = new HashSet<(int, long)>();
                foreach (var item in items)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        results.Add(new ProcessActionResult(item, ProcessActionStatus.Refused, 0, "操作已取消，未处理该进程。"));
                        continue;
                    }

                    var key = (item.ProcessId, item.CreationTimeFileTime);
                    if (!seen.Add(key)) continue;

                    if (!snapshot.ByIdentity.TryGetValue(key, out var verified) || verified != item)
                    {
                        results.Add(new ProcessActionResult(item, ProcessActionStatus.Refused, 0, "目标不是最新快照中的原始进程项，已拒绝。"));
                        continue;
                    }

                    if (verified.IsProtected)
                    {
                        results.Add(new ProcessActionResult(verified, ProcessActionStatus.Refused, 0,
                            verified.ProtectionReason ?? "受保护进程，已拒绝操作。"));
                        continue;
                    }

                    try
                    {
                        var result = terminate
                            ? _backend.TerminateProcess(verified)
                            : _backend.TrimWorkingSet(verified);
                        results.Add(result);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                    {
                        results.Add(new ProcessActionResult(verified, ProcessActionStatus.Failed, 0, error.Message));
                    }
                }
                return results.AsReadOnly();
            }).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }
}
