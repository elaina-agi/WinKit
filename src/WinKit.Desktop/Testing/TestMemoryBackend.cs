using WinKit.Core.Memory;

namespace WinKit.Desktop.Testing;

// UI fixtures never touch real user processes or real Windows standby lists.
internal sealed class TestMemoryBackend(bool allowStandbyPurge) : IMemoryBackend
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Mb = 1024L * 1024;

    private readonly List<ProcessMemoryInfo> _processes =
    [
        new(1001, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", 1, 133_800_000_000_000_001, 460 * Mb, 520 * Mb, 610 * Mb, 620, 42, false, null),
        new(1002, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", 1, 133_800_000_000_000_002, 290 * Mb, 340 * Mb, 380 * Mb, 340, 24, false, null),
        new(1003, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", 1, 133_800_000_000_000_003, 180 * Mb, 210 * Mb, 240 * Mb, 210, 16, false, null),
        new(2001, "Code", @"C:\Users\Demo\AppData\Local\Programs\Microsoft VS Code\Code.exe", 1, 133_800_000_000_000_004, 340 * Mb, 390 * Mb, 490 * Mb, 510, 31, false, null),
        new(2002, "Code", @"C:\Users\Demo\AppData\Local\Programs\Microsoft VS Code\Code.exe", 1, 133_800_000_000_000_005, 210 * Mb, 240 * Mb, 290 * Mb, 280, 18, false, null),
        new(3001, "Memory Compression", null, 0, 133_800_000_000_000_006, 720 * Mb, 720 * Mb, 720 * Mb, 0, 46, true, "系统服务会话（Session 0）"),
        new(3002, "dwm", @"C:\Windows\System32\dwm.exe", 1, 133_800_000_000_000_007, 190 * Mb, 230 * Mb, 220 * Mb, 840, 22, true, "系统桌面、安全或虚拟化核心进程"),
        new(3003, "WinKit", @"C:\Apps\WinKit\WinKit.exe", 1, 133_800_000_000_000_008, 52 * Mb, 68 * Mb, 60 * Mb, 260, 14, true, "WinKit 自身进程")
    ];

    private long _availableBytes = 10 * Gb + 400 * Mb;
    private long _standbyBytes = 4 * Gb + 200 * Mb;

    public MemorySnapshot CaptureSnapshot() => new(DateTimeOffset.Now, BuildOverview(), _processes.ToArray());

    public ProcessActionResult TrimWorkingSet(ProcessMemoryInfo target)
    {
        var index = _processes.FindIndex(p => p.ProcessId == target.ProcessId && p.CreationTimeFileTime == target.CreationTimeFileTime);
        if (index < 0) return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");
        var current = _processes[index];
        var reclaimed = current.PrivateWorkingSetBytes / 2;
        _processes[index] = current with
        {
            PrivateWorkingSetBytes = Math.Max(16 * Mb, current.PrivateWorkingSetBytes - reclaimed),
            WorkingSetBytes = Math.Max(20 * Mb, current.WorkingSetBytes - reclaimed)
        };
        _availableBytes = Math.Min(32 * Gb, _availableBytes + reclaimed);
        return new(target, ProcessActionStatus.Succeeded, reclaimed, "已裁剪工作集。");
    }

    public ProcessActionResult TerminateProcess(ProcessMemoryInfo target)
    {
        var index = _processes.FindIndex(p => p.ProcessId == target.ProcessId && p.CreationTimeFileTime == target.CreationTimeFileTime);
        if (index < 0) return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");
        var removed = _processes[index];
        _processes.RemoveAt(index);
        _availableBytes = Math.Min(32 * Gb, _availableBytes + removed.PrivateWorkingSetBytes);
        return new(target, ProcessActionStatus.Succeeded, removed.PrivateWorkingSetBytes, "进程已结束。");
    }

    public StandbyPurgeResult PurgeStandbyList()
    {
        var before = BuildOverview();
        if (!allowStandbyPurge)
            return new(StandbyPurgeStatus.NotAuthorized, before, before, 0, null, "需要管理员权限才能清理系统备用缓存。");

        var freed = Math.Max(0L, _standbyBytes - 400 * Mb);
        _standbyBytes -= freed;
        _availableBytes = Math.Min(32 * Gb, _availableBytes + freed);
        var after = BuildOverview();
        return new(StandbyPurgeStatus.Succeeded, before, after, freed, freed, "已执行系统备用缓存（Standby List）清理。");
    }

    private MemoryOverview BuildOverview()
    {
        var total = 32 * Gb;
        var used = Math.Max(0, total - _availableBytes);
        var load = (int)Math.Clamp(Math.Round(used * 100.0 / total), 0, 100);
        return new MemoryOverview(
            TotalPhysicalBytes: total,
            AvailablePhysicalBytes: _availableBytes,
            MemoryLoadPercent: load,
            CommitTotalBytes: 23 * Gb + 600 * Mb,
            CommitLimitBytes: 38 * Gb,
            SystemCacheBytes: _standbyBytes + 900 * Mb,
            KernelPagedBytes: 680 * Mb,
            KernelNonPagedBytes: 320 * Mb,
            StandbyListBytes: allowStandbyPurge ? _standbyBytes : null,
            ModifiedListBytes: allowStandbyPurge ? 180 * Mb : null,
            ProcessCount: _processes.Count,
            HandleCount: _processes.Sum(p => p.HandleCount),
            ThreadCount: _processes.Sum(p => p.ThreadCount));
    }
}
