using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace WinKit.Core.Memory;

[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsMemoryBackend : IMemoryBackend
{
    private const int SystemProcessInformationClass = 5;
    private const int SystemMemoryListInformationClass = 80;
    private const int MemoryPurgeStandbyListCommand = 4;

    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const string SeProfileSingleProcessName = "SeProfileSingleProcessPrivilege";

    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorNotAllAssigned = 1300;
    private const uint WaitObject0 = 0;

    private readonly int _currentProcessId = Environment.ProcessId;
    private readonly int _currentSessionId = GetCurrentSessionId();

    public MemorySnapshot CaptureSnapshot()
    {
        var overview = ReadOverview();
        var processes = EnumerateProcesses();
        return new MemorySnapshot(DateTimeOffset.Now, overview, processes);
    }

    public ProcessActionResult TrimWorkingSet(ProcessMemoryInfo target)
    {
        if (target.IsProtected)
            return new(target, ProcessActionStatus.Refused, 0, target.ProtectionReason ?? "受保护进程，已拒绝裁剪工作集。");

        using var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetQuota, false, target.ProcessId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidParameter)
                return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");
            return new(target, ProcessActionStatus.Failed, 0, ExplainWin32("无法打开进程以裁剪工作集", error));
        }

        if (!VerifyProcessIdentity(handle, target, out var failureStatus, out var failureMessage))
            return new(target, failureStatus, 0, failureMessage);

        var beforeWorkingSet = TryGetWorkingSetBytes(handle);
        if (!K32EmptyWorkingSet(handle))
        {
            var error = Marshal.GetLastWin32Error();
            return new(target, ProcessActionStatus.Failed, 0, ExplainWin32("裁剪工作集失败", error));
        }

        var afterWorkingSet = TryGetWorkingSetBytes(handle);
        var reclaimed = beforeWorkingSet.HasValue && afterWorkingSet.HasValue
            ? Math.Max(0L, beforeWorkingSet.Value - afterWorkingSet.Value)
            : 0L;
        return new(target, ProcessActionStatus.Succeeded, reclaimed,
            reclaimed > 0 ? "已裁剪工作集。" : "已请求裁剪工作集（当前活跃页较少或被系统保留）。");
    }

    public ProcessActionResult TerminateProcess(ProcessMemoryInfo target)
    {
        if (target.IsProtected)
            return new(target, ProcessActionStatus.Refused, 0, target.ProtectionReason ?? "受保护进程，已拒绝结束。");

        using var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate | Synchronize, false, target.ProcessId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidParameter)
                return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");
            return new(target, ProcessActionStatus.Failed, 0, ExplainWin32("无法打开进程以结束", error));
        }

        if (!VerifyProcessIdentity(handle, target, out var failureStatus, out var failureMessage))
            return new(target, failureStatus, 0, failureMessage);

        // Fail closed: if we cannot confirm the process is non-critical, refuse termination.
        if (!IsProcessCritical(handle, out var isCritical))
        {
            var error = Marshal.GetLastWin32Error();
            return new(target, ProcessActionStatus.Refused, 0, $"无法确认进程是否属于系统关键进程，已拒绝结束（Windows 错误 {error}）。");
        }
        if (isCritical)
            return new(target, ProcessActionStatus.Refused, 0, "检测到系统关键进程，已拒绝结束。");

        if (WaitForSingleObject(handle, 0) == WaitObject0)
            return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");

        if (!NativeTerminateProcess(handle, 1))
        {
            var error = Marshal.GetLastWin32Error();
            if (WaitForSingleObject(handle, 0) == WaitObject0)
                return new(target, ProcessActionStatus.AlreadyExited, 0, "进程已退出。");
            return new(target, ProcessActionStatus.Failed, 0, ExplainWin32("结束进程失败", error));
        }

        var wait = WaitForSingleObject(handle, 1500);
        return wait == WaitObject0
            ? new(target, ProcessActionStatus.Succeeded, target.PrivateWorkingSetBytes, "进程已结束。")
            : new(target, ProcessActionStatus.Succeeded, target.PrivateWorkingSetBytes, "已发送结束指令，进程正在退出。");
    }

    public StandbyPurgeResult PurgeStandbyList()
    {
        MemoryOverview before;
        try { before = ReadOverview(); }
        catch (Exception error) when (error is Win32Exception or IOException)
        { return new(StandbyPurgeStatus.Failed, null, null, 0, null, $"读取清理前内存状态失败：{error.Message}"); }

        using var privilegeLease = TryAcquirePrivilege(SeProfileSingleProcessName, out var privilegeError);
        if (privilegeLease is null)
            return new(StandbyPurgeStatus.NotAuthorized, before, before, 0, null, privilegeError!);

        // Re-read after enabling SeProfileSingleProcessPrivilege so before/after Standby delta is accurate.
        try { before = ReadOverviewWithStandby(); }
        catch { /* Keep previous snapshot if detailed standby read fails. */ }

        var command = MemoryPurgeStandbyListCommand;
        var status = NtSetSystemInformation(SystemMemoryListInformationClass, &command, sizeof(int));
        if (status < 0)
        {
            if (status is StatusAccessDenied or StatusPrivilegeNotHeld)
                return new(StandbyPurgeStatus.NotAuthorized, before, before, 0, null,
                    "需要管理员权限及系统分析特权（SeProfileSingleProcessPrivilege），请手动以管理员身份运行 WinKit。");
            var dosError = RtlNtStatusToDosError(status);
            return new(StandbyPurgeStatus.Failed, before, before, 0, null,
                $"清理系统备用缓存失败（NTSTATUS 0x{status:X8}，Windows 错误 {dosError}）。");
        }

        MemoryOverview after;
        try { after = ReadOverviewWithStandby(); }
        catch { after = ReadOverview(); }

        var availableDelta = after.AvailablePhysicalBytes - before.AvailablePhysicalBytes;
        long? standbyDelta = before.StandbyListBytes.HasValue && after.StandbyListBytes.HasValue
            ? before.StandbyListBytes.Value - after.StandbyListBytes.Value
            : null;
        return new(StandbyPurgeStatus.Succeeded, before, after, availableDelta, standbyDelta,
            "已执行系统备用缓存（Standby List）清理。");
    }

    private MemoryOverview ReadOverview()
    {
        using var privilegeLease = TryAcquirePrivilege(SeProfileSingleProcessName, out _);
        return ReadOverviewInternal(canQueryStandby: privilegeLease is not null);
    }

    private MemoryOverview ReadOverviewWithStandby() => ReadOverviewInternal(canQueryStandby: true);

    private static MemoryOverview ReadOverviewInternal(bool canQueryStandby)
    {
        var memoryStatus = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
        if (!GlobalMemoryStatusEx(ref memoryStatus))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取物理内存状态。");

        var perf = new PerformanceInformation { Cb = (uint)sizeof(PerformanceInformation) };
        if (!K32GetPerformanceInfo(ref perf, perf.Cb))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取系统性能计数信息。");

        var pageSize = (long)perf.PageSize;
        long? standbyBytes = null;
        long? modifiedBytes = null;
        if (canQueryStandby && TryReadMemoryListInformation(pageSize, out var standby, out var modified))
        {
            standbyBytes = standby;
            modifiedBytes = modified;
        }

        var commitTotal = checked((long)perf.CommitTotal * pageSize);
        var commitLimit = checked((long)perf.CommitLimit * pageSize);
        return new MemoryOverview(
            TotalPhysicalBytes: checked((long)memoryStatus.TotalPhys),
            AvailablePhysicalBytes: checked((long)memoryStatus.AvailPhys),
            MemoryLoadPercent: (int)Math.Clamp(memoryStatus.MemoryLoad, 0u, 100u),
            CommitTotalBytes: commitTotal,
            CommitLimitBytes: commitLimit,
            SystemCacheBytes: checked((long)perf.SystemCache * pageSize),
            KernelPagedBytes: checked((long)perf.KernelPaged * pageSize),
            KernelNonPagedBytes: checked((long)perf.KernelNonpaged * pageSize),
            StandbyListBytes: standbyBytes,
            ModifiedListBytes: modifiedBytes,
            ProcessCount: checked((int)perf.ProcessCount),
            HandleCount: checked((int)perf.HandleCount),
            ThreadCount: checked((int)perf.ThreadCount));
    }

    private static bool TryReadMemoryListInformation(long pageSize, out long standbyBytes, out long modifiedBytes)
    {
        standbyBytes = 0;
        modifiedBytes = 0;
        SystemMemoryListInformation listInfo;
        var status = NtQuerySystemInformation(SystemMemoryListInformationClass, &listInfo,
            (uint)sizeof(SystemMemoryListInformation), out _);
        if (status < 0) return false;

        ulong standbyPages = 0;
        for (var i = 0; i < 8; i++) standbyPages += listInfo.PageCountByPriority[i];
        var modifiedPages = (ulong)listInfo.ModifiedPageCount + (ulong)listInfo.ModifiedNoWritePageCount;
        standbyBytes = checked((long)standbyPages * pageSize);
        modifiedBytes = checked((long)modifiedPages * pageSize);
        return true;
    }

    private IReadOnlyList<ProcessMemoryInfo> EnumerateProcesses()
    {
        var bufferSize = 512 * 1024;
        byte[] buffer;
        while (true)
        {
            buffer = new byte[bufferSize];
            fixed (byte* pointer = buffer)
            {
                var status = NtQuerySystemInformation(SystemProcessInformationClass, pointer, (uint)buffer.Length, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    bufferSize = Math.Max(bufferSize * 2, checked((int)needed + 65536));
                    if (bufferSize > 64 * 1024 * 1024)
                        throw new IOException("系统进程列表缓冲区超过安全上限。");
                    continue;
                }
                if (status < 0)
                    throw new Win32Exception(unchecked((int)RtlNtStatusToDosError(status)), "无法枚举系统进程内存信息。");
                break;
            }
        }

        var results = new List<ProcessMemoryInfo>(256);
        fixed (byte* basePointer = buffer)
        {
            var offset = 0;
            while (true)
            {
                if (offset < 0 || offset > buffer.Length - sizeof(SystemProcessInformation))
                    throw new IOException("系统进程数据偏移无效。");
                var entry = (SystemProcessInformation*)(basePointer + offset);
                var pid = checked((int)entry->UniqueProcessId);
                var imageName = ReadImageName(entry->ImageName, pid);
                var sessionId = checked((int)entry->SessionId);
                var privateWorkingSet = Math.Max(0L, entry->WorkingSetPrivateSize);
                var workingSet = checked((long)entry->WorkingSetSize);
                var privateCommit = checked((long)entry->PrivatePageCount);

                var (isProtected, reason) = ProcessProtection.Evaluate(
                    pid, imageName, sessionId, _currentProcessId, _currentSessionId);

                string? executablePath = null;
                if (pid > 4)
                {
                    using var queryHandle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                    if (!queryHandle.IsInvalid)
                    {
                        executablePath = TryQueryImagePath(queryHandle);
                        if (!isProtected && IsProcessCritical(queryHandle, out var isCritical) && isCritical)
                        {
                            (isProtected, reason) = ProcessProtection.Evaluate(
                                pid, imageName, sessionId, _currentProcessId, _currentSessionId, isCriticalProcess: true);
                        }
                    }
                }

                results.Add(new ProcessMemoryInfo(
                    ProcessId: pid,
                    Name: ProcessProtection.NormalizeName(imageName),
                    ExecutablePath: executablePath,
                    SessionId: sessionId,
                    CreationTimeFileTime: entry->CreateTime,
                    PrivateWorkingSetBytes: privateWorkingSet,
                    WorkingSetBytes: workingSet,
                    PrivateCommitBytes: privateCommit,
                    HandleCount: checked((int)entry->HandleCount),
                    ThreadCount: checked((int)entry->NumberOfThreads),
                    IsProtected: isProtected,
                    ProtectionReason: reason));

                if (entry->NextEntryOffset == 0) break;
                if (entry->NextEntryOffset > (uint)(buffer.Length - offset))
                    throw new IOException("系统进程链表长度无效。");
                offset += (int)entry->NextEntryOffset;
            }
        }
        return results;
    }

    private static string ReadImageName(UnicodeString name, int pid)
    {
        if (name.Length == 0 || name.Buffer == IntPtr.Zero)
            return pid == 0 ? "Idle" : pid == 4 ? "System" : string.Empty;
        return Marshal.PtrToStringUni(name.Buffer, name.Length / 2) ?? string.Empty;
    }

    private static bool VerifyProcessIdentity(
        SafeProcessHandle handle,
        ProcessMemoryInfo target,
        out ProcessActionStatus failureStatus,
        out string failureMessage)
    {
        if (target.CreationTimeFileTime <= 0)
        {
            failureStatus = ProcessActionStatus.Refused;
            failureMessage = "进程缺少有效创建时间标识，已拒绝操作。";
            return false;
        }
        if (!GetProcessTimes(handle, out var creationTime, out _, out _, out _))
        {
            var error = Marshal.GetLastWin32Error();
            failureStatus = ProcessActionStatus.Refused;
            failureMessage = $"无法核验进程创建时间，已拒绝操作（Windows 错误 {error}）。";
            return false;
        }
        if (creationTime != target.CreationTimeFileTime)
        {
            failureStatus = ProcessActionStatus.Refused;
            failureMessage = "进程已变更或 PID 已被新进程复用，请刷新快照后再操作。";
            return false;
        }
        var currentPath = TryQueryImagePath(handle);
        if (!string.IsNullOrEmpty(target.ExecutablePath) && !string.IsNullOrEmpty(currentPath)
            && !string.Equals(target.ExecutablePath, currentPath, StringComparison.OrdinalIgnoreCase))
        {
            failureStatus = ProcessActionStatus.Refused;
            failureMessage = "进程可执行路径与快照不一致，已拒绝操作。";
            return false;
        }
        failureStatus = ProcessActionStatus.Succeeded;
        failureMessage = string.Empty;
        return true;
    }

    private static long? TryGetWorkingSetBytes(SafeProcessHandle handle)
    {
        var counters = new ProcessMemoryCountersEx { Cb = (uint)sizeof(ProcessMemoryCountersEx) };
        return K32GetProcessMemoryInfo(handle, ref counters, counters.Cb)
            ? checked((long)counters.WorkingSetSize)
            : null;
    }

    private static string? TryQueryImagePath(SafeProcessHandle handle)
    {
        Span<char> buffer = stackalloc char[1024];
        var length = (uint)buffer.Length;
        fixed (char* pointer = buffer)
        {
            if (QueryFullProcessImageNameW(handle, 0, pointer, ref length) && length > 0)
                return new string(pointer, 0, (int)length);
        }
        return null;
    }

    private static int GetCurrentSessionId() =>
        ProcessIdToSessionId((uint)Environment.ProcessId, out var sessionId) ? checked((int)sessionId) : -1;

    private static PrivilegeLease? TryAcquirePrivilege(string privilegeName, out string? errorMessage)
    {
        errorMessage = null;
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            errorMessage = ExplainWin32("无法打开当前进程令牌", Marshal.GetLastWin32Error());
            return null;
        }

        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
            {
                errorMessage = ExplainWin32($"无法查询系统特权 {privilegeName}", Marshal.GetLastWin32Error());
                token.Dispose();
                return null;
            }

            var requested = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privilege = new LuidAndAttributes { Luid = luid, Attributes = SePrivilegeEnabled }
            };
            TokenPrivileges previous;
            uint returnLength;
            if (!AdjustTokenPrivileges(token, false, ref requested, (uint)sizeof(TokenPrivileges), &previous, &returnLength))
            {
                errorMessage = ExplainWin32("无法启用系统清理特权", Marshal.GetLastWin32Error());
                token.Dispose();
                return null;
            }

            var adjustError = Marshal.GetLastWin32Error();
            if (adjustError == ErrorNotAllAssigned)
            {
                errorMessage = "当前权限不包含系统缓存清理特权（SeProfileSingleProcessPrivilege）。请关闭 WinKit，右键选择「以管理员身份运行」。";
                token.Dispose();
                return null;
            }
            if (adjustError != 0)
            {
                errorMessage = ExplainWin32("启用系统清理特权失败", adjustError);
                token.Dispose();
                return null;
            }

            return new PrivilegeLease(token, previous);
        }
        catch
        {
            token.Dispose();
            throw;
        }
    }

    private static string ExplainWin32(string operation, int errorCode) => errorCode == ErrorAccessDenied
        ? $"{operation}：访问被拒绝，该进程可能为更高权限或受系统保护（Windows 错误 {errorCode}）。"
        : $"{operation}（Windows 错误 {errorCode}）。";

    private sealed class PrivilegeLease(SafeAccessTokenHandle token, TokenPrivileges previousState) : IDisposable
    {
        private SafeAccessTokenHandle? _token = token;
        private TokenPrivileges _previousState = previousState;

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _token, null);
            if (handle is null) return;
            try
            {
                if (_previousState.PrivilegeCount > 0)
                    AdjustTokenPrivileges(handle, false, ref _previousState, 0, null, null);
            }
            finally { handle.Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length; public ushort MaximumLength; public nint Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [InlineArray(8)]
    private struct PriorityPageCounts { private nuint _element0; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemMemoryListInformation
    {
        public nuint ZeroPageCount;
        public nuint FreePageCount;
        public nuint ModifiedPageCount;
        public nuint ModifiedNoWritePageCount;
        public nuint BadPageCount;
        public PriorityPageCounts PageCountByPriority;
        public PriorityPageCounts RepurposedPagesByPriority;
        public nuint ModifiedPageCountPageFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemProcessInformation
    {
        public uint NextEntryOffset;
        public uint NumberOfThreads;
        public long WorkingSetPrivateSize;
        public uint HardFaultCount;
        public uint NumberOfThreadsHighWatermark;
        public ulong CycleTime;
        public long CreateTime;
        public long UserTime;
        public long KernelTime;
        public UnicodeString ImageName;
        public int BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
        public uint HandleCount;
        public uint SessionId;
        public nuint UniqueProcessKey;
        public nuint PeakVirtualSize;
        public nuint VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivatePageCount;
        public long ReadOperationCount;
        public long WriteOperationCount;
        public long OtherOperationCount;
        public long ReadTransferCount;
        public long WriteTransferCount;
        public long OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint Cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidAndAttributes { public Luid Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint PrivilegeCount; public LuidAndAttributes Privilege; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetPerformanceInfo(ref PerformanceInformation performanceInformation, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", EntryPoint = "TerminateProcess", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool NativeTerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState,
        uint bufferLength, TokenPrivileges* previousState, uint* returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, void* information, uint length, out uint returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int informationClass, void* information, int length);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
