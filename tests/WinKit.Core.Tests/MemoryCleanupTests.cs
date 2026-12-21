using System.Diagnostics;
using WinKit.Core.Memory;

namespace WinKit.Core.Tests;

internal static class MemoryCleanupTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests() =>
    [
        ("Memory: process protection policy fails closed on system, session 0, self and critical", ProtectionPolicy),
        ("Memory: application aggregation merges processes and sorts by private working set", AggregationAndSorting),
        ("Memory: actions require a snapshot and reject forged, stale or protected targets", SnapshotAuthorization),
        ("Memory: trim deduplicates targets and isolates per-process failures", TrimFlowAndPartialFailure),
        ("Memory: terminate enforces protection and handles already-exited targets", TerminateFlow),
        ("Memory: cancellation refuses remaining unprocessed targets", CancellationRefusesRemaining),
        ("Memory: standby purge surfaces authorized, unauthorized and failed results honestly", StandbyPurgeStates),
        ("Memory: live Windows snapshot matches current process metrics accurately", LiveWindowsSnapshot),
        ("Memory: live Windows trim and terminate work safely on an owned child worker only", LiveOwnedWorkerTrimAndTerminate),
    ];

    private static Task ProtectionPolicy()
    {
        var selfPid = 4242;
        var session = 1;
        Assert(ProcessProtection.Evaluate(0, "Idle", 0, selfPid, session).IsProtected, "PID 0 must be protected.");
        Assert(ProcessProtection.Evaluate(4, "System", 0, selfPid, session).IsProtected, "PID 4 must be protected.");
        Assert(ProcessProtection.Evaluate(selfPid, "WinKit.exe", session, selfPid, session).IsProtected, "Self process must be protected.");
        Assert(ProcessProtection.Evaluate(500, "chrome.exe", 0, selfPid, session).IsProtected, "Session 0 must be protected.");
        Assert(ProcessProtection.Evaluate(501, "chrome.exe", 2, selfPid, session).IsProtected, "Other user sessions must be protected.");
        Assert(ProcessProtection.Evaluate(502, "dwm.exe", session, selfPid, session).IsProtected, "DWM must be protected.");
        Assert(ProcessProtection.Evaluate(503, "EXPLORER.EXE", session, selfPid, session).IsProtected, "Explorer must be protected.");
        Assert(ProcessProtection.Evaluate(504, "vmmemWSL", session, selfPid, session).IsProtected, "vmmemWSL must be protected.");
        Assert(ProcessProtection.Evaluate(505, "", session, selfPid, session).IsProtected, "Unnamed process must fail closed.");
        Assert(ProcessProtection.Evaluate(506, "app.exe", session, selfPid, session, isCriticalProcess: true).IsProtected, "Critical process must be protected.");

        var normal = ProcessProtection.Evaluate(600, "chrome.exe", session, selfPid, session);
        Assert(!normal.IsProtected && normal.Reason is null, "Normal interactive user app should be actionable.");
        Assert(ProcessProtection.NormalizeName("Code.EXE") == "Code", "NormalizeName should strip .exe case-insensitively.");
        return Task.CompletedTask;
    }

    private static Task AggregationAndSorting()
    {
        var list = new[]
        {
            MakeProcess(101, "chrome", 300_000_000, 400_000_000, false, @"C:\Apps\chrome.exe"),
            MakeProcess(102, "CHROME", 200_000_000, 250_000_000, false, @"C:\Apps\chrome.exe"),
            MakeProcess(201, "Code", 150_000_000, 300_000_000, false, @"C:\Apps\Code.exe"),
            MakeProcess(301, "svchost", 800_000_000, 900_000_000, true, @"C:\Windows\System32\svchost.exe", "系统服务会话（Session 0）"),
            MakeProcess(401, "mixed", 50_000_000, 60_000_000, true, null, "系统服务会话（Session 0）"),
            MakeProcess(402, "mixed", 70_000_000, 90_000_000, false, @"C:\Apps\mixed.exe"),
        };

        var groups = MemoryCleanupService.AggregateByApplication(list);
        Assert(groups.Count == 4, $"Expected 4 groups, got {groups.Count}.");
        Assert(groups[0].DisplayName == "svchost" && groups[0].IsProtected && !groups[0].CanAct, "Top protected group mismatch.");
        Assert(groups[1].DisplayName.Equals("chrome", StringComparison.OrdinalIgnoreCase)
            && groups[1].ProcessCount == 2
            && groups[1].TotalPrivateWorkingSetBytes == 500_000_000
            && groups[1].TotalPrivateCommitBytes == 650_000_000
            && groups[1].ActionableProcessCount == 2, "Chrome aggregation mismatch.");
        Assert(groups[2].DisplayName == "Code", "Code ordering mismatch.");
        Assert(groups[3].DisplayName == "mixed" && !groups[3].IsProtected && groups[3].ActionableProcessCount == 1
            && groups[3].ProcessCount == 2, "Mixed group should only count actionable processes.");
        return Task.CompletedTask;
    }

    private static async Task SnapshotAuthorization()
    {
        var app = MakeProcess(1001, "notepad", 50_000_000, 60_000_000, false);
        var protectedProc = MakeProcess(4, "System", 20_000_000, 20_000_000, true, null, "Windows 内核与系统核心进程");
        var backend = new FakeMemoryBackend(MakeOverview(), [app, protectedProc]);
        var service = new MemoryCleanupService(backend);

        var noSnap = await service.TrimWorkingSetsAsync([app]);
        Assert(noSnap.Count == 1 && noSnap[0].Status == ProcessActionStatus.Refused, "Trim without snapshot must be refused.");
        Assert(backend.TrimCalls.Count == 0, "Backend should not be called without snapshot.");

        await service.CaptureSnapshotAsync();
        var forged = new[]
        {
            app with { ProcessId = 9999 },
            app with { CreationTimeFileTime = app.CreationTimeFileTime + 1 },
            app with { Name = "forged" },
            protectedProc,
        };
        var trimRefused = await service.TrimWorkingSetsAsync(forged);
        Assert(trimRefused.All(r => r.Status == ProcessActionStatus.Refused), "Forged and protected targets must be refused on trim.");
        var killRefused = await service.TerminateProcessesAsync(forged);
        Assert(killRefused.All(r => r.Status == ProcessActionStatus.Refused), "Forged and protected targets must be refused on terminate.");
        Assert(backend.TrimCalls.Count == 0 && backend.TerminateCalls.Count == 0, "Refused targets must never reach backend.");

        // Capturing a fresh snapshot with a new CreationTime invalidates the old process object (PID reuse).
        var reused = app with { CreationTimeFileTime = app.CreationTimeFileTime + 100 };
        backend.Processes = [reused];
        await service.CaptureSnapshotAsync();
        var stale = await service.TerminateProcessesAsync([app]);
        Assert(stale.Count == 1 && stale[0].Status == ProcessActionStatus.Refused, "Stale PID snapshot must be refused.");
    }

    private static async Task TrimFlowAndPartialFailure()
    {
        var ok = MakeProcess(1001, "chrome", 200_000_000, 220_000_000, false);
        var denied = MakeProcess(1002, "chrome", 150_000_000, 180_000_000, false);
        var exited = MakeProcess(1003, "chrome", 100_000_000, 120_000_000, false);
        var backend = new FakeMemoryBackend(MakeOverview(), [ok, denied, exited])
        {
            OnTrim = proc => proc.ProcessId switch
            {
                1001 => new(proc, ProcessActionStatus.Succeeded, 80_000_000, "已裁剪工作集。"),
                1002 => new(proc, ProcessActionStatus.Failed, 0, "访问被拒绝。"),
                _ => new(proc, ProcessActionStatus.AlreadyExited, 0, "进程已退出。"),
            }
        };
        var service = new MemoryCleanupService(backend);
        await service.CaptureSnapshotAsync();

        // Duplicate entry must only execute once.
        var results = await service.TrimWorkingSetsAsync([ok, ok, denied, exited]);
        Assert(results.Count == 3, $"Expected 3 deduplicated results, got {results.Count}.");
        Assert(results[0].Status == ProcessActionStatus.Succeeded && results[0].ReclaimedBytes == 80_000_000, "Succeeded trim mismatch.");
        Assert(results[1].Status == ProcessActionStatus.Failed, "Failed trim should not stop remaining targets.");
        Assert(results[2].Status == ProcessActionStatus.AlreadyExited, "Exited trim status mismatch.");
        Assert(backend.TrimCalls.Count == 3, "Backend should receive 3 unique trim calls.");
    }

    private static async Task TerminateFlow()
    {
        var a = MakeProcess(2001, "appA", 120_000_000, 150_000_000, false);
        var b = MakeProcess(2002, "appB", 80_000_000, 90_000_000, false);
        var backend = new FakeMemoryBackend(MakeOverview(), [a, b])
        {
            OnTerminate = proc => proc.ProcessId == 2001
                ? new(proc, ProcessActionStatus.Succeeded, proc.PrivateWorkingSetBytes, "进程已结束。")
                : new(proc, ProcessActionStatus.AlreadyExited, 0, "进程已退出。")
        };
        var service = new MemoryCleanupService(backend);
        await service.CaptureSnapshotAsync();

        var results = await service.TerminateProcessesAsync([a, b]);
        Assert(results.Count == 2, "Expected 2 terminate results.");
        Assert(results[0].Status == ProcessActionStatus.Succeeded && results[1].Status == ProcessActionStatus.AlreadyExited, "Unexpected terminate statuses.");
    }

    private static async Task CancellationRefusesRemaining()
    {
        var a = MakeProcess(3001, "appA", 50_000_000, 60_000_000, false);
        var b = MakeProcess(3002, "appB", 50_000_000, 60_000_000, false);
        using var cts = new CancellationTokenSource();
        var backend = new FakeMemoryBackend(MakeOverview(), [a, b])
        {
            OnTrim = proc =>
            {
                cts.Cancel();
                return new(proc, ProcessActionStatus.Succeeded, 10_000_000, "ok");
            }
        };
        var service = new MemoryCleanupService(backend);
        await service.CaptureSnapshotAsync();

        var results = await service.TrimWorkingSetsAsync([a, b], cts.Token);
        Assert(results.Count == 2, "Expected 2 results.");
        Assert(results[0].Status == ProcessActionStatus.Succeeded && results[1].Status == ProcessActionStatus.Refused,
            "Second item must be refused once cancelled.");
        Assert(backend.TrimCalls.Count == 1, "Cancelled target must not invoke backend.");
    }

    private static async Task StandbyPurgeStates()
    {
        var before = MakeOverview(available: 8_000_000_000, standby: 4_000_000_000);
        var after = MakeOverview(available: 11_000_000_000, standby: 1_000_000_000);
        var backend = new FakeMemoryBackend(before, [])
        {
            OnPurge = () => new(StandbyPurgeStatus.NotAuthorized, before, before, 0, null, "需要管理员权限。")
        };
        var service = new MemoryCleanupService(backend);
        var denied = await service.PurgeStandbyListAsync();
        Assert(denied.Status == StandbyPurgeStatus.NotAuthorized && denied.AvailableDeltaBytes == 0, "Expected NotAuthorized.");

        backend.OnPurge = () => new(StandbyPurgeStatus.Succeeded, before, after, 3_000_000_000, 3_000_000_000, "已清理。");
        var ok = await service.PurgeStandbyListAsync();
        Assert(ok.Status == StandbyPurgeStatus.Succeeded && ok.AvailableDeltaBytes == 3_000_000_000 && ok.StandbyDeltaBytes == 3_000_000_000,
            "Expected exact before/after delta.");
    }

    private static async Task LiveWindowsSnapshot()
    {
        var service = MemoryCleanupService.CreateForWindows();
        var snapshot = await service.CaptureSnapshotAsync();
        Assert(snapshot.Overview.TotalPhysicalBytes > 256L * 1024 * 1024, "Total physical memory invalid.");
        Assert(snapshot.Overview.AvailablePhysicalBytes > 0 && snapshot.Overview.AvailablePhysicalBytes <= snapshot.Overview.TotalPhysicalBytes,
            "Available physical memory out of range.");
        Assert(snapshot.Overview.CommitLimitBytes >= snapshot.Overview.TotalPhysicalBytes / 2, "Commit limit invalid.");
        Assert(snapshot.Overview.SystemCacheBytes > 0 && snapshot.Overview.ProcessCount > 5, "Performance counters invalid.");

        var self = snapshot.Processes.FirstOrDefault(p => p.ProcessId == Environment.ProcessId);
        Assert(self is not null, "Live snapshot did not include current test process.");
        Assert(self!.IsProtected && self.ProtectionReason == "WinKit 自身进程", "Current process must be self-protected.");
        Assert(self.WorkingSetBytes > 1024 * 1024, $"Current process WorkingSetBytes invalid: {self.WorkingSetBytes}.");
        Assert(self.PrivateWorkingSetBytes > 0 && self.PrivateWorkingSetBytes <= self.WorkingSetBytes * 2,
            $"Current process PrivateWorkingSetBytes out of expected range: {self.PrivateWorkingSetBytes} vs WS {self.WorkingSetBytes}.");
        Assert(self.PrivateCommitBytes > 1024 * 1024, $"Current process PrivateCommitBytes invalid: {self.PrivateCommitBytes}.");
        Assert(self.CreationTimeFileTime > 0 && !string.IsNullOrEmpty(self.ExecutablePath), "Current process identity/path missing.");

        var groups = MemoryCleanupService.AggregateByApplication(snapshot.Processes);
        Assert(groups.Count > 3 && groups[0].TotalPrivateWorkingSetBytes >= groups[^1].TotalPrivateWorkingSetBytes, "Group ordering failed.");
    }

    private static async Task LiveOwnedWorkerTrimAndTerminate()
    {
        var testExe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate test executable.");
        var startInfo = new ProcessStartInfo(testExe) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add("--memory-sleep-worker");
        using var child = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start owned worker.");
        try
        {
            var service = MemoryCleanupService.CreateForWindows();
            ProcessMemoryInfo? target = null;
            for (var attempt = 0; attempt < 25; attempt++)
            {
                var snap = await service.CaptureSnapshotAsync();
                target = snap.Processes.FirstOrDefault(p => p.ProcessId == child.Id);
                if (target is { PrivateWorkingSetBytes: > 0 }) break;
                await Task.Delay(80);
            }
            Assert(target is not null, "Owned worker did not appear in live snapshot.");
            Assert(!target!.IsProtected, $"Owned worker unexpectedly protected: {target.ProtectionReason}");

            var trim = await service.TrimWorkingSetsAsync([target]);
            Assert(trim.Count == 1 && trim[0].Status == ProcessActionStatus.Succeeded,
                $"Expected live trim Succeeded, got {trim[0].Status}: {trim[0].Message}");

            var kill = await service.TerminateProcessesAsync([target]);
            Assert(kill.Count == 1 && kill[0].Status == ProcessActionStatus.Succeeded,
                $"Expected live terminate Succeeded, got {kill[0].Status}: {kill[0].Message}");
            Assert(child.WaitForExit(5000), "Owned worker did not exit after TerminateProcessesAsync.");

            var secondKill = await service.TerminateProcessesAsync([target]);
            Assert(secondKill.Count == 1 && secondKill[0].Status == ProcessActionStatus.AlreadyExited,
                $"Second terminate should report AlreadyExited, got {secondKill[0].Status}: {secondKill[0].Message}");
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); child.WaitForExit(3000); }
                catch { /* Ignore cleanup race if already exited. */ }
            }
        }
    }

    private static MemoryOverview MakeOverview(long available = 10_000_000_000, long? standby = 3_000_000_000) =>
        new(
            TotalPhysicalBytes: 32_000_000_000,
            AvailablePhysicalBytes: available,
            MemoryLoadPercent: 69,
            CommitTotalBytes: 24_000_000_000,
            CommitLimitBytes: 40_000_000_000,
            SystemCacheBytes: 5_000_000_000,
            KernelPagedBytes: 600_000_000,
            KernelNonPagedBytes: 300_000_000,
            StandbyListBytes: standby,
            ModifiedListBytes: standby.HasValue ? 200_000_000 : null,
            ProcessCount: 140,
            HandleCount: 95_000,
            ThreadCount: 2_200);

    private static ProcessMemoryInfo MakeProcess(
        int pid, string name, long privateWs, long commit, bool isProtected,
        string? path = null, string? reason = null) =>
        new(pid, name, path, isProtected ? 0 : 1, 133_500_000_000_000_000L + pid,
            privateWs, privateWs + 20_000_000, commit, 200, 12, isProtected, reason);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeMemoryBackend(MemoryOverview overview, IReadOnlyList<ProcessMemoryInfo> processes) : IMemoryBackend
    {
        public MemoryOverview Overview { get; set; } = overview;
        public IReadOnlyList<ProcessMemoryInfo> Processes { get; set; } = processes;
        public List<ProcessMemoryInfo> TrimCalls { get; } = [];
        public List<ProcessMemoryInfo> TerminateCalls { get; } = [];
        public Func<ProcessMemoryInfo, ProcessActionResult>? OnTrim { get; set; }
        public Func<ProcessMemoryInfo, ProcessActionResult>? OnTerminate { get; set; }
        public Func<StandbyPurgeResult>? OnPurge { get; set; }

        public MemorySnapshot CaptureSnapshot() => new(DateTimeOffset.Now, Overview, Processes);

        public ProcessActionResult TrimWorkingSet(ProcessMemoryInfo target)
        {
            TrimCalls.Add(target);
            return OnTrim?.Invoke(target) ?? new(target, ProcessActionStatus.Succeeded, 16_000_000, "trimmed");
        }

        public ProcessActionResult TerminateProcess(ProcessMemoryInfo target)
        {
            TerminateCalls.Add(target);
            return OnTerminate?.Invoke(target) ?? new(target, ProcessActionStatus.Succeeded, target.PrivateWorkingSetBytes, "terminated");
        }

        public StandbyPurgeResult PurgeStandbyList() =>
            OnPurge?.Invoke() ?? new(StandbyPurgeStatus.Succeeded, Overview, Overview, 0, 0, "ok");
    }
}
