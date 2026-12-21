using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using WinKit.Core.Memory;
using WinKit.Desktop.Infrastructure;
using WinKit.Desktop.Services;

namespace WinKit.Desktop.Tools.Memory;

public sealed class MemoryCleanupViewModel : ObservableObject, IBackgroundWork
{
    private readonly MemoryCleanupService _service;
    private readonly IDesktopDialogs _dialogs;
    private readonly OperationJournal _journal;
    private CancellationTokenSource? _cancellation;
    private Task _activeWork = Task.CompletedTask;
    private MemorySnapshot? _snapshot;
    private MemoryOverview? _overview;
    private bool _isBusy;
    private bool _suppressSelectionUpdates;
    private bool _groupByApplication = true;
    private bool _onlyActionable;
    private string _searchText = string.Empty;
    private string _notice = string.Empty;
    private MemoryRow? _activeRow;

    public MemoryCleanupViewModel(
        MemoryCleanupService service,
        IDesktopDialogs dialogs,
        OperationJournal journal,
        bool isAdministrator)
    {
        _service = service;
        _dialogs = dialogs;
        _journal = journal;
        IsAdministrator = isAdministrator;

        RefreshCommand = new AsyncCommand(RefreshAsync, () => !IsBusy, ReportUnexpectedError);
        CancelCommand = new RelayCommand(RequestCancellation, () => IsBusy && _cancellation is { IsCancellationRequested: false });
        PurgeStandbyCommand = new AsyncCommand(PurgeStandbyAsync, () => !IsBusy && IsAdministrator && HasSnapshot, ReportUnexpectedError);
        SelectAllCommand = new RelayCommand(SelectAll, () => !IsBusy && Rows.Any(row => row.CanSelect && !row.IsSelected));
        ClearSelectionCommand = new RelayCommand(ClearSelection, () => !IsBusy && SelectedRowCount > 0);
        TrimSelectedCommand = new AsyncCommand(TrimSelectedAsync, () => !IsBusy && HasSnapshot && SelectedProcessCount > 0, ReportUnexpectedError);
        TerminateSelectedCommand = new AsyncCommand(TerminateSelectedAsync, () => !IsBusy && HasSnapshot && SelectedProcessCount > 0, ReportUnexpectedError);
        OpenLocationCommand = new RelayCommand(OpenLocation, () => ActiveRow is { ExecutablePath.Length: > 0 });
        CopyDetailsCommand = new RelayCommand(CopyDetails, () => ActiveRow is not null);
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty, () => !string.IsNullOrEmpty(SearchText));
    }

    public ObservableCollection<MemoryRow> Rows { get; } = [];
    public bool IsAdministrator { get; }
    public bool HasSnapshot => _snapshot is not null;
    public Task ActiveWork => _activeWork;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            RefreshCommands();
        }
    }

    public bool IsIdle => !IsBusy;

    public bool GroupByApplication
    {
        get => _groupByApplication;
        set
        {
            if (!SetProperty(ref _groupByApplication, value)) return;
            RebuildRows();
        }
    }

    public bool OnlyActionable
    {
        get => _onlyActionable;
        set
        {
            if (!SetProperty(ref _onlyActionable, value)) return;
            RebuildRows();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty)) return;
            RebuildRows();
            ClearSearchCommand.RaiseCanExecuteChanged();
        }
    }

    public MemoryRow? ActiveRow
    {
        get => _activeRow;
        set
        {
            if (!SetProperty(ref _activeRow, value)) return;
            OpenLocationCommand.RaiseCanExecuteChanged();
            CopyDetailsCommand.RaiseCanExecuteChanged();
        }
    }

    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value)) OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => Notice.Length > 0;
    public bool IsEmpty => Rows.Count == 0;
    public int SelectedRowCount => Rows.Count(row => row.IsSelected);
    public int SelectedProcessCount => Rows.Where(row => row.IsSelected).Sum(row => row.ActionableProcesses.Count);
    public int MemoryLoadPercent => _overview?.MemoryLoadPercent ?? 0;

    public string HeadlineTitle => _overview is null
        ? "等待采集内存快照…"
        : $"物理内存已用 {_overview.MemoryLoadPercent}% · {FileSizeFormatter.Format(_overview.UsedPhysicalBytes)} / {FileSizeFormatter.Format(_overview.TotalPhysicalBytes)}";

    public string HeadlineDetail
    {
        get
        {
            if (_overview is null || _snapshot is null)
                return "点击「刷新快照」读取物理内存、系统缓存、提交压力与应用占用；不会自动跳转列表。";

            var diagnosis = _overview.CommitLoadPercent >= 85
                ? "提交内存接近上限，建议关闭或重启占用最高的应用"
                : _overview.MemoryLoadPercent >= 85
                    ? "物理内存偏紧，可裁剪后台大户工作集或关闭闲置应用"
                    : _overview.StandbyListBytes is >= 4L * 1024 * 1024 * 1024
                        ? "备用缓存较大，可在管理员模式下按需清理"
                        : "当前内存压力正常";
            return $"{diagnosis} · 快照 {_snapshot.CapturedAt.ToLocalTime():HH:mm:ss} · 手动刷新不乱跳";
        }
    }

    public string PhysicalUsedText => _overview is null ? "—" : FileSizeFormatter.Format(_overview.UsedPhysicalBytes);
    public string PhysicalUsedSubText => _overview is null ? "物理内存占用" : $"总计 {FileSizeFormatter.Format(_overview.TotalPhysicalBytes)}（{_overview.MemoryLoadPercent}%）";
    public string AvailablePhysicalText => _overview is null ? "—" : FileSizeFormatter.Format(_overview.AvailablePhysicalBytes);
    public string AvailablePhysicalSubText => _overview is null ? "随时可分配" : $"进程 {_overview.ProcessCount:N0} · 线程 {_overview.ThreadCount:N0}";
    public string CacheLabel => _overview?.StandbyListBytes.HasValue == true ? "系统备用缓存" : "系统缓存";
    public string CacheValueText => _overview is null
        ? "—"
        : FileSizeFormatter.Format(_overview.StandbyListBytes ?? _overview.SystemCacheBytes);
    public string CacheSubText => _overview is null
        ? "文件与待命缓存"
        : _overview.StandbyListBytes.HasValue
            ? $"修改页 {FileSizeFormatter.Format(_overview.ModifiedListBytes ?? 0)}"
            : "管理员可查精确备用列表";
    public string CommitValueText => _overview is null
        ? "—"
        : $"{FileSizeFormatter.Format(_overview.CommitTotalBytes)} / {FileSizeFormatter.Format(_overview.CommitLimitBytes)}";
    public string CommitSubText => _overview is null
        ? "提交与内核池"
        : $"{_overview.CommitLoadPercent}% · 内核池 {FileSizeFormatter.Format(_overview.KernelPagedBytes + _overview.KernelNonPagedBytes)}";

    public string PermissionHint => IsAdministrator
        ? "管理员模式已解锁「清理系统备用缓存」；所有清理前均需手动确认，不后台自动刷内存。"
        : "普通权限可诊断、裁剪工作集及结束普通进程；清理系统备用缓存需以管理员身份运行 WinKit。";

    public string SelectionSummary
    {
        get
        {
            var totalVisibleProcesses = Rows.Sum(row => row.ProcessCount);
            return SelectedRowCount > 0
                ? $"共 {Rows.Count:N0} 项 · 已选 {SelectedRowCount:N0} 项（{SelectedProcessCount:N0} 进程）"
                : $"共 {Rows.Count:N0} 项（{totalVisibleProcesses:N0} 进程）· 已选 0 项";
        }
    }

    public AsyncCommand RefreshCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncCommand PurgeStandbyCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncCommand TrimSelectedCommand { get; }
    public AsyncCommand TerminateSelectedCommand { get; }
    public RelayCommand OpenLocationCommand { get; }
    public RelayCommand CopyDetailsCommand { get; }
    public RelayCommand ClearSearchCommand { get; }

    public Task RefreshAsync()
    {
        if (IsBusy) return ActiveWork;
        _activeWork = RefreshCoreAsync();
        return _activeWork;
    }

    public void RequestCancellation()
    {
        if (_cancellation is not { IsCancellationRequested: false }) return;
        _cancellation.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public void SelectAll()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in Rows) if (row.CanSelect) row.IsSelected = true; }
        finally { _suppressSelectionUpdates = false; SelectionChanged(); }
    }

    public void ClearSelection()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in Rows) row.IsSelected = false; }
        finally { _suppressSelectionUpdates = false; SelectionChanged(); }
    }

    private async Task RefreshCoreAsync()
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var snapshot = await _service.CaptureSnapshotAsync(_cancellation.Token);
            _snapshot = snapshot;
            _overview = snapshot.Overview;
            RebuildRows();
            NotifyOverviewChanged();
        }
        catch (OperationCanceledException)
        {
            Notice = "已取消刷新内存快照。";
        }
        catch (Exception error)
        {
            Notice = $"读取内存快照失败：{error.Message}";
            await _journal.WriteAsync("内存诊断", error.Message, level: "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            IsBusy = false;
            RefreshCommands();
        }
    }

    private Task TrimSelectedAsync()
    {
        if (IsBusy || !HasSnapshot) return Task.CompletedTask;
        var selectedRows = Rows.Where(row => row.IsSelected && row.CanSelect && row.ActionableProcesses.Count > 0).ToArray();
        var targets = selectedRows.SelectMany(row => row.ActionableProcesses).ToArray();
        if (targets.Length == 0) return Task.CompletedTask;

        var previewNames = FormatPreviewNames(selectedRows);
        if (!_dialogs.ConfirmAction("确认释放所选工作集",
            $"即将对已勾选的 {selectedRows.Length} 项（共 {targets.Length} 个普通进程）裁剪工作集：\n{previewNames}\n\n" +
            "说明：此操作不会关闭程序，而是将不活跃的物理内存页移出工作集，让出可用内存；切回这些后台程序时可能会有短暂重新加载。\n" +
            "系统关键进程与 Session 0 会自动跳过。\n\n确定继续吗？"))
        {
            Notice = "已取消工作集裁剪，未做修改。";
            return Task.CompletedTask;
        }

        _activeWork = ExecuteProcessActionAsync(selectedRows, targets, terminate: false);
        return _activeWork;
    }

    private Task TerminateSelectedAsync()
    {
        if (IsBusy || !HasSnapshot) return Task.CompletedTask;
        var selectedRows = Rows.Where(row => row.IsSelected && row.CanSelect && row.ActionableProcesses.Count > 0).ToArray();
        var targets = selectedRows.SelectMany(row => row.ActionableProcesses).ToArray();
        if (targets.Length == 0) return Task.CompletedTask;

        var previewNames = FormatPreviewNames(selectedRows);
        if (!_dialogs.ConfirmAction("确认结束所选进程",
            $"即将强制结束已勾选的 {selectedRows.Length} 项（共 {targets.Length} 个普通进程）：\n{previewNames}\n\n" +
            "警告：强制结束进程会导致这些程序中未保存的数据丢失，且无法撤销。\n" +
            "结束前会再次校验进程创建时间与关键进程标记，系统关键进程与 Session 0 不会被结束。\n\n确定继续吗？"))
        {
            Notice = "已取消结束进程，未做修改。";
            return Task.CompletedTask;
        }

        _activeWork = ExecuteProcessActionAsync(selectedRows, targets, terminate: true);
        return _activeWork;
    }

    private async Task ExecuteProcessActionAsync(MemoryRow[] selectedRows, ProcessMemoryInfo[] targets, bool terminate)
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        _suppressSelectionUpdates = true;
        var actionLabel = terminate ? "结束进程" : "裁剪工作集";
        try
        {
            var results = terminate
                ? await _service.TerminateProcessesAsync(targets, _cancellation.Token)
                : await _service.TrimWorkingSetsAsync(targets, _cancellation.Token);

            var byKey = results.ToDictionary(r => (r.Process.ProcessId, r.Process.CreationTimeFileTime));
            foreach (var row in selectedRows)
            {
                var rowResults = row.ActionableProcesses
                    .Select(p => byKey.TryGetValue((p.ProcessId, p.CreationTimeFileTime), out var r) ? r : null)
                    .Where(r => r is not null)
                    .Cast<ProcessActionResult>()
                    .ToArray();
                row.ApplyActionResults(rowResults, terminate);
            }

            var succeeded = results.Count(r => r.Status == ProcessActionStatus.Succeeded);
            var exited = results.Count(r => r.Status == ProcessActionStatus.AlreadyExited);
            var failed = results.Count(r => r.Status == ProcessActionStatus.Failed);
            var refused = results.Count(r => r.Status == ProcessActionStatus.Refused);
            var reclaimed = results.Where(r => r.Status == ProcessActionStatus.Succeeded).Sum(r => r.ReclaimedBytes);

            Notice = terminate
                ? $"结束进程完成：已结束 {succeeded} 个 · 已退出 {exited} 个 · 失败/拒绝 {failed + refused} 个。点击「刷新快照」可更新最新内存总量。"
                : $"工作集裁剪完成：处理 {succeeded} 个进程，约移出 {FileSizeFormatter.Format(reclaimed)} 物理页" +
                  (failed + refused > 0 ? $"（另有 {failed + refused} 个失败或被拒绝，悬停状态查看原因）" : "。") +
                  "切回后台程序时可能有短暂重载，点击「刷新快照」可查看最新总量。";

            await _journal.WriteAsync(actionLabel, Notice,
                string.Join(", ", selectedRows.Take(5).Select(r => r.DisplayName)),
                failed + refused > 0 ? "警告" : "信息");
        }
        catch (Exception error)
        {
            foreach (var row in selectedRows) row.RequireRefresh($"操作未返回完整结果，请刷新快照确认：{error.Message}");
            Notice = $"{actionLabel}未完成：{error.Message}。请刷新快照确认当前状态。";
            await _journal.WriteAsync(actionLabel, error.Message, level: "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _suppressSelectionUpdates = false;
            SelectionChanged();
            IsBusy = false;
            RefreshCommands();
        }
    }

    private Task PurgeStandbyAsync()
    {
        if (IsBusy || !IsAdministrator || !HasSnapshot) return Task.CompletedTask;
        if (!_dialogs.ConfirmAction("确认清理系统备用缓存",
            "即将清理 Windows 系统备用列表（Standby List）。\n\n" +
            "说明：这只释放操作系统缓存的待命文件页，不会关闭任何正在运行的程序，也不会改动进程工作集。\n" +
            "之后再次读取刚被清空的缓存文件时，系统会重新从磁盘加载。\n\n确定继续吗？"))
        {
            Notice = "已取消清理系统备用缓存。";
            return Task.CompletedTask;
        }

        _activeWork = PurgeStandbyCoreAsync();
        return _activeWork;
    }

    private async Task PurgeStandbyCoreAsync()
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var result = await _service.PurgeStandbyListAsync(_cancellation.Token);
            if (result.After is not null)
            {
                _overview = result.After;
                NotifyOverviewChanged();
            }

            Notice = result.Status switch
            {
                StandbyPurgeStatus.Succeeded => BuildStandbySuccessMessage(result),
                StandbyPurgeStatus.NotAuthorized => result.Message,
                _ => result.Message
            };

            await _journal.WriteAsync("清理系统备用缓存", Notice,
                level: result.Status == StandbyPurgeStatus.Succeeded ? "信息" : "警告");
        }
        catch (OperationCanceledException)
        {
            Notice = "已取消清理系统备用缓存。";
        }
        catch (Exception error)
        {
            Notice = $"清理系统备用缓存失败：{error.Message}";
            await _journal.WriteAsync("清理系统备用缓存", error.Message, level: "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            IsBusy = false;
            RefreshCommands();
        }
    }

    private static string BuildStandbySuccessMessage(StandbyPurgeResult result)
    {
        var availText = result.AvailableDeltaBytes >= 0
            ? $"可用物理内存增加 {FileSizeFormatter.Format(result.AvailableDeltaBytes)}"
            : $"可用物理内存变化 -{FileSizeFormatter.Format(-result.AvailableDeltaBytes)}（期间其他程序有新分配）";
        var standbyText = result.StandbyDeltaBytes.HasValue
            ? $"，备用列表减少 {FileSizeFormatter.Format(Math.Max(0, result.StandbyDeltaBytes.Value))}"
            : string.Empty;
        return $"已清理系统备用缓存：{availText}{standbyText}。";
    }

    private void RebuildRows()
    {
        _suppressSelectionUpdates = true;
        try
        {
            foreach (var row in Rows) row.PropertyChanged -= RowChanged;
            Rows.Clear();
            ActiveRow = null;

            if (_snapshot is not null)
            {
                IEnumerable<MemoryRow> built = _groupByApplication
                    ? MemoryCleanupService.AggregateByApplication(_snapshot.Processes).Select(MemoryRow.FromGroup)
                    : _snapshot.Processes
                        .OrderByDescending(p => p.PrivateWorkingSetBytes)
                        .ThenByDescending(p => p.PrivateCommitBytes)
                        .ThenBy(p => p.ProcessId)
                        .Select(MemoryRow.FromProcess);

                if (_onlyActionable) built = built.Where(row => !row.IsProtected);

                var query = _searchText.Trim();
                if (query.Length > 0)
                {
                    built = built.Where(row =>
                        row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || (row.ExecutablePath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        || row.AllProcesses.Any(p => p.ProcessId.ToString().Contains(query, StringComparison.Ordinal)));
                }

                foreach (var row in built)
                {
                    row.PropertyChanged += RowChanged;
                    Rows.Add(row);
                }
            }
        }
        finally
        {
            _suppressSelectionUpdates = false;
            OnPropertyChanged(nameof(IsEmpty));
            SelectionChanged();
        }
    }

    private void OpenLocation()
    {
        var path = ActiveRow?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            _dialogs.ShowMessage("无法打开位置", $"找不到目录：{directory ?? path}");
            return;
        }
        _dialogs.OpenDirectory(directory);
    }

    private void CopyDetails()
    {
        if (ActiveRow is not null) _dialogs.CopyText(ActiveRow.DetailSummary);
    }

    private static string FormatPreviewNames(MemoryRow[] rows)
    {
        var list = rows.Take(6).Select(row => $"• {row.DisplayName}（{row.ScopeText}，工作集 {row.PrivateWorkingSetText}）");
        var suffix = rows.Length > 6 ? $"\n• … 等共 {rows.Length} 项" : string.Empty;
        return string.Join("\n", list) + suffix;
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionUpdates && (e.PropertyName is nameof(MemoryRow.IsSelected) or nameof(MemoryRow.CanSelect)))
            SelectionChanged();
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedRowCount));
        OnPropertyChanged(nameof(SelectedProcessCount));
        OnPropertyChanged(nameof(SelectionSummary));
        RefreshCommands();
    }

    private void NotifyOverviewChanged()
    {
        OnPropertyChanged(nameof(HasSnapshot));
        OnPropertyChanged(nameof(MemoryLoadPercent));
        OnPropertyChanged(nameof(HeadlineTitle));
        OnPropertyChanged(nameof(HeadlineDetail));
        OnPropertyChanged(nameof(PhysicalUsedText));
        OnPropertyChanged(nameof(PhysicalUsedSubText));
        OnPropertyChanged(nameof(AvailablePhysicalText));
        OnPropertyChanged(nameof(AvailablePhysicalSubText));
        OnPropertyChanged(nameof(CacheLabel));
        OnPropertyChanged(nameof(CacheValueText));
        OnPropertyChanged(nameof(CacheSubText));
        OnPropertyChanged(nameof(CommitValueText));
        OnPropertyChanged(nameof(CommitSubText));
        OnPropertyChanged(nameof(PermissionHint));
    }

    private void RefreshCommands()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        PurgeStandbyCommand.RaiseCanExecuteChanged();
        SelectAllCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        TrimSelectedCommand.RaiseCanExecuteChanged();
        TerminateSelectedCommand.RaiseCanExecuteChanged();
        OpenLocationCommand.RaiseCanExecuteChanged();
        CopyDetailsCommand.RaiseCanExecuteChanged();
        ClearSearchCommand.RaiseCanExecuteChanged();
    }

    private void ReportUnexpectedError(Exception error) => _dialogs.ShowMessage("操作未完成", error.Message);
}
