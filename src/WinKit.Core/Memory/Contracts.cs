namespace WinKit.Core.Memory;

public sealed record MemoryOverview(
    long TotalPhysicalBytes,
    long AvailablePhysicalBytes,
    int MemoryLoadPercent,
    long CommitTotalBytes,
    long CommitLimitBytes,
    long SystemCacheBytes,
    long KernelPagedBytes,
    long KernelNonPagedBytes,
    long? StandbyListBytes,
    long? ModifiedListBytes,
    int ProcessCount,
    int HandleCount,
    int ThreadCount)
{
    public long UsedPhysicalBytes => Math.Max(0, TotalPhysicalBytes - AvailablePhysicalBytes);
    public int CommitLoadPercent => CommitLimitBytes > 0
        ? (int)Math.Clamp(Math.Round(CommitTotalBytes * 100.0 / CommitLimitBytes), 0, 100)
        : 0;
}

public sealed record ProcessMemoryInfo(
    int ProcessId,
    string Name,
    string? ExecutablePath,
    int SessionId,
    long CreationTimeFileTime,
    long PrivateWorkingSetBytes,
    long WorkingSetBytes,
    long PrivateCommitBytes,
    int HandleCount,
    int ThreadCount,
    bool IsProtected,
    string? ProtectionReason)
{
    public bool CanTrim => !IsProtected;
    public bool CanTerminate => !IsProtected;
}

public sealed record ProcessGroupSummary(
    string GroupKey,
    string DisplayName,
    string? ExecutablePath,
    IReadOnlyList<ProcessMemoryInfo> Processes,
    long TotalPrivateWorkingSetBytes,
    long TotalWorkingSetBytes,
    long TotalPrivateCommitBytes,
    int TotalHandleCount,
    int TotalThreadCount,
    int ActionableProcessCount,
    bool IsProtected,
    string? ProtectionReason)
{
    public int ProcessCount => Processes.Count;
    public bool CanAct => ActionableProcessCount > 0;
}

public sealed record MemorySnapshot(
    DateTimeOffset CapturedAt,
    MemoryOverview Overview,
    IReadOnlyList<ProcessMemoryInfo> Processes);

public enum ProcessActionStatus { Succeeded, AlreadyExited, Refused, Failed }

public sealed record ProcessActionResult(
    ProcessMemoryInfo Process,
    ProcessActionStatus Status,
    long ReclaimedBytes,
    string Message);

public enum StandbyPurgeStatus { Succeeded, NotAuthorized, Failed }

public sealed record StandbyPurgeResult(
    StandbyPurgeStatus Status,
    MemoryOverview? Before,
    MemoryOverview? After,
    long AvailableDeltaBytes,
    long? StandbyDeltaBytes,
    string Message);

public interface IMemoryBackend
{
    MemorySnapshot CaptureSnapshot();
    ProcessActionResult TrimWorkingSet(ProcessMemoryInfo target);
    ProcessActionResult TerminateProcess(ProcessMemoryInfo target);
    StandbyPurgeResult PurgeStandbyList();
}
