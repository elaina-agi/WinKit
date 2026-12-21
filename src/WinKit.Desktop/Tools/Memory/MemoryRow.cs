using WinKit.Core.Memory;
using WinKit.Desktop.Infrastructure;

namespace WinKit.Desktop.Tools.Memory;

public sealed class MemoryRow : ObservableObject
{
    private bool _isSelected;
    private bool _canSelect;
    private string _status;
    private string _statusDetail;
    private string _statusTone;

    public static MemoryRow FromGroup(ProcessGroupSummary group)
    {
        var actionable = group.Processes.Where(p => !p.IsProtected).ToArray();
        var topDetails = group.Processes
            .Take(6)
            .Select(p => $"  PID {p.ProcessId} · 工作集 {FileSizeFormatter.Format(p.PrivateWorkingSetBytes)} · 提交 {FileSizeFormatter.Format(p.PrivateCommitBytes)}{(p.IsProtected ? " [受保护]" : "")}");
        var more = group.ProcessCount > 6 ? $"\n  … 另有 {group.ProcessCount - 6} 个子进程" : string.Empty;
        var pathLine = string.IsNullOrEmpty(group.ExecutablePath) ? "路径：系统进程或当前权限不可读取" : $"路径：{group.ExecutablePath}";
        var summary = $"{group.DisplayName}（共 {group.ProcessCount} 个进程，{actionable.Length} 个可操作）\n{pathLine}\n子进程占用（按专用工作集排序）：\n{string.Join("\n", topDetails)}{more}";

        return new MemoryRow(
            displayName: group.DisplayName,
            scopeText: $"{group.ProcessCount} 个进程",
            processCount: group.ProcessCount,
            primaryProcessId: group.Processes[0].ProcessId,
            privateWorkingSetBytes: group.TotalPrivateWorkingSetBytes,
            privateCommitBytes: group.TotalPrivateCommitBytes,
            executablePath: group.ExecutablePath,
            allProcesses: group.Processes,
            actionableProcesses: actionable,
            isProtected: group.IsProtected,
            protectionReason: group.ProtectionReason,
            detailSummary: summary);
    }

    public static MemoryRow FromProcess(ProcessMemoryInfo process)
    {
        var name = string.IsNullOrWhiteSpace(process.Name) ? $"PID {process.ProcessId}" : process.Name;
        var pathLine = string.IsNullOrEmpty(process.ExecutablePath) ? "路径：系统进程或当前权限不可读取" : $"路径：{process.ExecutablePath}";
        var summary = $"{name}（PID {process.ProcessId} · 会话 {process.SessionId}）\n{pathLine}\n" +
            $"专用工作集：{FileSizeFormatter.Format(process.PrivateWorkingSetBytes)} · 总工作集：{FileSizeFormatter.Format(process.WorkingSetBytes)} · 已提交：{FileSizeFormatter.Format(process.PrivateCommitBytes)}\n" +
            $"线程：{process.ThreadCount:N0} · 句柄：{process.HandleCount:N0}" +
            (process.IsProtected ? $"\n保护原因：{process.ProtectionReason}" : string.Empty);

        return new MemoryRow(
            displayName: name,
            scopeText: $"PID {process.ProcessId}",
            processCount: 1,
            primaryProcessId: process.ProcessId,
            privateWorkingSetBytes: process.PrivateWorkingSetBytes,
            privateCommitBytes: process.PrivateCommitBytes,
            executablePath: process.ExecutablePath,
            allProcesses: [process],
            actionableProcesses: process.IsProtected ? [] : [process],
            isProtected: process.IsProtected,
            protectionReason: process.ProtectionReason,
            detailSummary: summary);
    }

    private MemoryRow(
        string displayName,
        string scopeText,
        int processCount,
        int primaryProcessId,
        long privateWorkingSetBytes,
        long privateCommitBytes,
        string? executablePath,
        IReadOnlyList<ProcessMemoryInfo> allProcesses,
        IReadOnlyList<ProcessMemoryInfo> actionableProcesses,
        bool isProtected,
        string? protectionReason,
        string detailSummary)
    {
        DisplayName = displayName;
        ScopeText = scopeText;
        ProcessCount = processCount;
        PrimaryProcessId = primaryProcessId;
        PrivateWorkingSetBytes = privateWorkingSetBytes;
        PrivateCommitBytes = privateCommitBytes;
        ExecutablePath = executablePath;
        AllProcesses = allProcesses;
        ActionableProcesses = actionableProcesses;
        IsProtected = isProtected;
        DetailSummary = detailSummary;
        _canSelect = actionableProcesses.Count > 0;
        _status = isProtected ? "受保护" : "可清理";
        _statusDetail = isProtected
            ? (protectionReason ?? "受保护进程，不会参与批量清理或结束。")
            : (allProcesses.Count > actionableProcesses.Count
                ? $"组内 {actionableProcesses.Count}/{allProcesses.Count} 个普通进程可操作，其余受保护进程会自动跳过。"
                : "普通用户会话进程；默认不勾选，操作前会二次确认。");
        _statusTone = "Muted";
    }

    public string DisplayName { get; }
    public string ScopeText { get; }
    public int ProcessCount { get; }
    public int PrimaryProcessId { get; }
    public long PrivateWorkingSetBytes { get; }
    public long PrivateCommitBytes { get; }
    public string PrivateWorkingSetText => FileSizeFormatter.Format(PrivateWorkingSetBytes);
    public string PrivateCommitText => FileSizeFormatter.Format(PrivateCommitBytes);
    public string? ExecutablePath { get; }
    public IReadOnlyList<ProcessMemoryInfo> AllProcesses { get; }
    public IReadOnlyList<ProcessMemoryInfo> ActionableProcesses { get; }
    public bool IsProtected { get; }
    public string DetailSummary { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value && CanSelect);
    }

    public bool CanSelect
    {
        get => _canSelect;
        private set
        {
            if (SetProperty(ref _canSelect, value) && !value) IsSelected = false;
        }
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string StatusDetail { get => _statusDetail; private set => SetProperty(ref _statusDetail, value); }
    public string StatusTone { get => _statusTone; private set => SetProperty(ref _statusTone, value); }

    public void ApplyActionResults(IReadOnlyList<ProcessActionResult> results, bool terminate)
    {
        IsSelected = false;
        if (results.Count == 0) return;

        var succeeded = results.Count(r => r.Status == ProcessActionStatus.Succeeded);
        var exited = results.Count(r => r.Status == ProcessActionStatus.AlreadyExited);
        var failed = results.Count(r => r.Status == ProcessActionStatus.Failed);
        var refused = results.Count(r => r.Status == ProcessActionStatus.Refused);
        var reclaimed = results.Where(r => r.Status == ProcessActionStatus.Succeeded).Sum(r => r.ReclaimedBytes);

        if (terminate)
        {
            if (succeeded > 0 && failed == 0 && refused == 0)
            {
                Status = "已结束";
                StatusTone = "Success";
                StatusDetail = $"已结束 {succeeded} 个进程" + (exited > 0 ? $"（另有 {exited} 个已提前退出）" : "。") + "请点击「刷新快照」更新总量。";
                CanSelect = false;
            }
            else if (exited == results.Count)
            {
                Status = "已退出";
                StatusTone = "Muted";
                StatusDetail = "目标进程已提前退出。";
                CanSelect = false;
            }
            else if (refused == results.Count)
            {
                Status = "已拒绝";
                StatusTone = "Danger";
                StatusDetail = results[0].Message;
                CanSelect = false;
            }
            else
            {
                Status = succeeded > 0 ? "部分结束" : "结束失败";
                StatusTone = "Danger";
                StatusDetail = BuildDetail(results, succeeded, exited, failed, refused, 0, terminate: true);
                CanSelect = failed > 0 && refused == 0;
            }
        }
        else
        {
            if (succeeded > 0 && failed == 0 && refused == 0)
            {
                Status = reclaimed > 0 ? $"已裁剪 (-{FileSizeFormatter.Format(reclaimed)})" : "已裁剪";
                StatusTone = "Success";
                StatusDetail = $"已裁剪 {succeeded} 个进程工作集，约移出 {FileSizeFormatter.Format(reclaimed)} 物理页。" +
                    (exited > 0 ? $"另有 {exited} 个已退出。" : string.Empty);
                CanSelect = true;
            }
            else if (exited == results.Count)
            {
                Status = "已退出";
                StatusTone = "Muted";
                StatusDetail = "目标进程已提前退出。";
                CanSelect = false;
            }
            else if (refused == results.Count)
            {
                Status = "已拒绝";
                StatusTone = "Danger";
                StatusDetail = results[0].Message;
                CanSelect = false;
            }
            else
            {
                Status = succeeded > 0 ? "部分裁剪" : "裁剪失败";
                StatusTone = "Danger";
                StatusDetail = BuildDetail(results, succeeded, exited, failed, refused, reclaimed, terminate: false);
                CanSelect = failed > 0 && refused == 0;
            }
        }
    }

    public void RequireRefresh(string message)
    {
        Status = "需刷新";
        StatusTone = "Danger";
        StatusDetail = message;
        CanSelect = false;
        IsSelected = false;
    }

    private static string BuildDetail(
        IReadOnlyList<ProcessActionResult> results, int succeeded, int exited, int failed, int refused, long reclaimed, bool terminate)
    {
        var head = terminate
            ? $"成功 {succeeded} · 已退出 {exited} · 失败 {failed} · 拒绝 {refused}"
            : $"成功 {succeeded}（约 {FileSizeFormatter.Format(reclaimed)}）· 已退出 {exited} · 失败 {failed} · 拒绝 {refused}";
        var errors = results
            .Where(r => r.Status is ProcessActionStatus.Failed or ProcessActionStatus.Refused)
            .Take(3)
            .Select(r => $"PID {r.Process.ProcessId}：{r.Message}");
        return errors.Any() ? head + "\n" + string.Join("\n", errors) : head;
    }
}
