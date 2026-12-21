namespace WinKit.Core.Memory;

/// <summary>
/// Fail-closed process protection policy: kernel, Session 0 services, critical desktop/security
/// components, virtualization hosts, other user sessions and WinKit itself are never eligible
/// for bulk working-set trimming or termination.
/// </summary>
public static class ProcessProtection
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows kernel, session, login and core runtime hosts
        "System", "Idle", "Registry", "Memory Compression", "Secure System",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso",
        "svchost", "dwm", "fontdrvhost", "sihost", "ctfmon", "conhost", "dllhost",
        "WmiPrvSE", "audiodg", "spoolsv", "WUDFHost", "dasHost", "LsaIso",
        // Windows shell and input infrastructure
        "explorer", "StartMenuExperienceHost", "ShellExperienceHost", "SearchHost",
        "TextInputHost", "RuntimeBroker", "ApplicationFrameHost", "Taskmgr",
        "SystemSettings", "LockApp", "LogonUI", "ShellHost", "Widgets",
        // Windows Defender / Security components
        "MsMpEng", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
        "MpDefenderCoreService", "SmartScreen",
        // Virtualization / WSL hosts (abrupt termination risks VM/filesystem corruption)
        "vmmem", "vmmemWSL", "vmwp", "vmcompute", "wslservice"
    };

    public static string NormalizeName(string? imageName)
    {
        if (string.IsNullOrWhiteSpace(imageName)) return string.Empty;
        var trimmed = imageName.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    public static (bool IsProtected, string? Reason) Evaluate(
        int processId,
        string? imageName,
        int sessionId,
        int currentProcessId,
        int currentSessionId,
        bool isCriticalProcess = false)
    {
        if (processId <= 4)
            return (true, "Windows 内核与系统核心进程");
        if (processId == currentProcessId)
            return (true, "WinKit 自身进程");
        if (isCriticalProcess)
            return (true, "系统关键进程（结束会导致系统崩溃）");
        if (sessionId <= 0)
            return (true, "系统服务会话（Session 0）");
        if (currentSessionId > 0 && sessionId != currentSessionId)
            return (true, "其他用户会话的进程");

        var normalized = NormalizeName(imageName);
        if (string.IsNullOrEmpty(normalized))
            return (true, "无法识别进程名称，已默认保护");
        if (ProtectedNames.Contains(normalized))
            return (true, "系统桌面、安全或虚拟化核心进程");

        return (false, null);
    }
}
