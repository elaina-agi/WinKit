using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using WinKit.Core.DiskCleanup;
using WinKit.Desktop.Infrastructure;
using WinKit.Desktop.Services;

namespace WinKit.Desktop.Tools.DiskCleanup;

public sealed class DiskCleanupViewModel : ObservableObject, IBackgroundWork
{
    private readonly DiskCleanupService _service;
    private readonly IDesktopDialogs _dialogs;
    private readonly OperationJournal _journal;
    private CancellationTokenSource? _cancellation;
    private Task _activeWork = Task.CompletedTask;
    private DiskCacheScanResult? _lastCacheScan;
    private SpaceAnalysisResult? _lastSpaceAnalysis;
    private bool _isBusy;
    private bool _isCacheMode = true;
    private bool _suppressSelectionUpdates;
    private string _cacheNotice = string.Empty;
    private string _spaceRootPath = ResolveDefaultSpaceRoot();
    private string _spaceHeadline = "选择一个磁盘或目录进行空间分析";
    private string _spaceDetail = "按子目录汇总真实体积并列出 Top 大文件；不跟随符号链接或目录联接。";
    private string _currentScanDirectory = string.Empty;
    private string _spaceNotice = string.Empty;
    private CacheCategoryRow? _activeCategory;
    private FolderSpaceRow? _activeFolder;
    private LargeFileRow? _activeLargeFile;

    public DiskCleanupViewModel(
        DiskCleanupService service,
        IDesktopDialogs dialogs,
        OperationJournal journal,
        bool isAdministrator)
    {
        _service = service;
        _dialogs = dialogs;
        _journal = journal;
        IsAdministrator = isAdministrator;

        SwitchToCacheModeCommand = new RelayCommand(() => IsCacheMode = true);
        SwitchToSpaceModeCommand = new RelayCommand(() => IsCacheMode = false);

        ScanCachesCommand = new AsyncCommand(ScanCachesAsync, () => !IsBusy, ReportUnexpectedError);
        CleanSelectedCachesCommand = new AsyncCommand(CleanSelectedCachesAsync, () => !IsBusy && HasCacheScan && SelectedCacheCount > 0, ReportUnexpectedError);
        SelectAllCachesCommand = new RelayCommand(SelectAllCaches, () => !IsBusy && CacheCategories.Any(c => c.CanSelect && !c.IsSelected));
        ClearCacheSelectionCommand = new RelayCommand(ClearCacheSelection, () => !IsBusy && SelectedCacheCount > 0);
        OpenCategoryLocationCommand = new RelayCommand(OpenCategoryLocation, () => ActiveCategory is { IsRecycleBin: false });
        ShowCacheIssuesCommand = new RelayCommand(ShowCacheIssues, () => !IsBusy && HasCacheScan);

        BrowseSpaceRootCommand = new RelayCommand(BrowseSpaceRoot, () => !IsBusy);
        AnalyzeSpaceCommand = new AsyncCommand(() => AnalyzeSpaceAsync(SpaceRootPath), () => !IsBusy && !string.IsNullOrWhiteSpace(SpaceRootPath), ReportUnexpectedError);
        CancelCommand = new RelayCommand(RequestCancellation, () => IsBusy && _cancellation is { IsCancellationRequested: false });
        GoUpLevelCommand = new AsyncCommand(GoUpLevelAsync, () => !IsBusy && CanGoUpLevel(), ReportUnexpectedError);
        DrillDownFolderCommand = new AsyncCommand(DrillDownSelectedFolderAsync, () => !IsBusy && ActiveFolder is { CanDrillDown: true }, ReportUnexpectedError);
        OpenSelectedFolderCommand = new RelayCommand(OpenSelectedFolder, () => ActiveFolder is not null);
        ShowSpaceIssuesCommand = new RelayCommand(ShowSpaceIssues, () => !IsBusy && HasSpaceAnalysis);

        SelectAllLargeFilesCommand = new RelayCommand(SelectAllLargeFiles, () => !IsBusy && LargeFiles.Any(f => f.CanSelect && !f.IsSelected));
        ClearLargeFileSelectionCommand = new RelayCommand(ClearLargeFileSelection, () => !IsBusy && SelectedLargeFileCount > 0);
        RecycleSelectedFilesCommand = new AsyncCommand(RecycleSelectedFilesAsync, () => !IsBusy && HasSpaceAnalysis && SelectedLargeFileCount > 0, ReportUnexpectedError);
        OpenLargeFileFolderCommand = new RelayCommand(OpenLargeFileFolder, () => ActiveLargeFile is not null);
        CopyLargeFilePathCommand = new RelayCommand(CopyLargeFilePath, () => ActiveLargeFile is not null);
    }

    public ObservableCollection<DriveChipItem> Drives { get; } = [];
    public ObservableCollection<CacheCategoryRow> CacheCategories { get; } = [];
    public ObservableCollection<FolderSpaceRow> Subfolders { get; } = [];
    public ObservableCollection<LargeFileRow> LargeFiles { get; } = [];

    public bool IsAdministrator { get; }
    public bool HasCacheScan => _lastCacheScan is not null;
    public bool HasSpaceAnalysis => _lastSpaceAnalysis is not null;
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

    public bool IsCacheMode
    {
        get => _isCacheMode;
        set
        {
            if (!SetProperty(ref _isCacheMode, value)) return;
            OnPropertyChanged(nameof(IsSpaceMode));
        }
    }

    public bool IsSpaceMode => !IsCacheMode;

    public string CacheHeadline => _lastCacheScan is null
        ? "等待扫描安全缓存…"
        : $"已扫描 {CacheCategories.Count} 个安全分类 · 共发现 {FileSizeFormatter.Format(CacheCategories.Sum(c => c.TotalBytes))} 可释放";

    public string CacheDetail => _lastCacheScan is null
        ? "仅检查白名单可重建缓存与回收站，绝不触碰用户文档、浏览器账号或注册表。"
        : $"其中当前权限可清理 {FileSizeFormatter.Format(CacheCategories.Where(c => !c.RequiresAdmin || IsAdministrator).Sum(c => c.TotalBytes))} · 跳过 {_lastCacheScan.Categories.Sum(c => c.SkippedReparsePoints)} 个重解析点 · 快照 {_lastCacheScan.CapturedAt.ToLocalTime():HH:mm:ss}";

    public string CachePermissionHint => IsAdministrator
        ? "管理员模式已解锁系统临时目录与 Windows 更新缓存；所有清理默认不勾选，确认后执行。"
        : "普通权限可清理用户临时文件、缩略图、崩溃报告、开发缓存与回收站；系统级缓存需以管理员身份运行 WinKit。";

    public string CacheNotice
    {
        get => _cacheNotice;
        private set { if (SetProperty(ref _cacheNotice, value)) OnPropertyChanged(nameof(HasCacheNotice)); }
    }

    public bool HasCacheNotice => CacheNotice.Length > 0;
    public int SelectedCacheCount => CacheCategories.Count(c => c.IsSelected);
    public long SelectedCacheBytes => CacheCategories.Where(c => c.IsSelected).Sum(c => c.TotalBytes);

    public string CacheSelectionSummary => SelectedCacheCount > 0
        ? $"共 {CacheCategories.Count} 项 · 已选 {SelectedCacheCount} 项（约 {FileSizeFormatter.Format(SelectedCacheBytes)}）"
        : $"共 {CacheCategories.Count} 项 · 已选 0 项";

    public CacheCategoryRow? ActiveCategory
    {
        get => _activeCategory;
        set { if (SetProperty(ref _activeCategory, value)) OpenCategoryLocationCommand.RaiseCanExecuteChanged(); }
    }

    public string SpaceRootPath
    {
        get => _spaceRootPath;
        set
        {
            if (IsBusy || !SetProperty(ref _spaceRootPath, value ?? string.Empty)) return;
            RefreshCommands();
        }
    }

    public string SpaceHeadline { get => _spaceHeadline; private set => SetProperty(ref _spaceHeadline, value); }
    public string SpaceDetail { get => _spaceDetail; private set => SetProperty(ref _spaceDetail, value); }
    public string CurrentScanDirectory { get => _currentScanDirectory; private set => SetProperty(ref _currentScanDirectory, value); }

    public string SpaceNotice
    {
        get => _spaceNotice;
        private set { if (SetProperty(ref _spaceNotice, value)) OnPropertyChanged(nameof(HasSpaceNotice)); }
    }

    public bool HasSpaceNotice => SpaceNotice.Length > 0;
    public bool IsFoldersEmpty => Subfolders.Count == 0;
    public bool IsLargeFilesEmpty => LargeFiles.Count == 0;
    public int SelectedLargeFileCount => LargeFiles.Count(f => f.IsSelected);
    public long SelectedLargeFileBytes => LargeFiles.Where(f => f.IsSelected).Sum(f => f.SizeBytes);

    public string SpaceSelectionSummary => SelectedLargeFileCount > 0
        ? $"大文件 {LargeFiles.Count} 项 · 已选 {SelectedLargeFileCount} 项（{FileSizeFormatter.Format(SelectedLargeFileBytes)}）"
        : $"大文件 {LargeFiles.Count} 项 · 已选 0 项";

    public FolderSpaceRow? ActiveFolder
    {
        get => _activeFolder;
        set
        {
            if (!SetProperty(ref _activeFolder, value)) return;
            DrillDownFolderCommand.RaiseCanExecuteChanged();
            OpenSelectedFolderCommand.RaiseCanExecuteChanged();
        }
    }

    public LargeFileRow? ActiveLargeFile
    {
        get => _activeLargeFile;
        set
        {
            if (!SetProperty(ref _activeLargeFile, value)) return;
            OpenLargeFileFolderCommand.RaiseCanExecuteChanged();
            CopyLargeFilePathCommand.RaiseCanExecuteChanged();
        }
    }

    public RelayCommand SwitchToCacheModeCommand { get; }
    public RelayCommand SwitchToSpaceModeCommand { get; }
    public AsyncCommand ScanCachesCommand { get; }
    public AsyncCommand CleanSelectedCachesCommand { get; }
    public RelayCommand SelectAllCachesCommand { get; }
    public RelayCommand ClearCacheSelectionCommand { get; }
    public RelayCommand OpenCategoryLocationCommand { get; }
    public RelayCommand ShowCacheIssuesCommand { get; }
    public RelayCommand BrowseSpaceRootCommand { get; }
    public AsyncCommand AnalyzeSpaceCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncCommand GoUpLevelCommand { get; }
    public AsyncCommand DrillDownFolderCommand { get; }
    public RelayCommand OpenSelectedFolderCommand { get; }
    public RelayCommand ShowSpaceIssuesCommand { get; }
    public RelayCommand SelectAllLargeFilesCommand { get; }
    public RelayCommand ClearLargeFileSelectionCommand { get; }
    public AsyncCommand RecycleSelectedFilesCommand { get; }
    public RelayCommand OpenLargeFileFolderCommand { get; }
    public RelayCommand CopyLargeFilePathCommand { get; }

    public Task ScanCachesAsync()
    {
        if (IsBusy) return ActiveWork;
        _activeWork = ScanCachesCoreAsync();
        return _activeWork;
    }

    public Task AnalyzeSpaceAsync(string targetPath)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(targetPath)) return Task.CompletedTask;
        var root = targetPath.Trim();
        _spaceRootPath = root;
        OnPropertyChanged(nameof(SpaceRootPath));
        _activeWork = AnalyzeSpaceCoreAsync(root);
        return _activeWork;
    }

    public void RequestCancellation()
    {
        if (_cancellation is not { IsCancellationRequested: false }) return;
        _cancellation.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
    }

    public void SelectAllCaches()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in CacheCategories) if (row.CanSelect) row.IsSelected = true; }
        finally { _suppressSelectionUpdates = false; CacheSelectionChanged(); }
    }

    public void ClearCacheSelection()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in CacheCategories) row.IsSelected = false; }
        finally { _suppressSelectionUpdates = false; CacheSelectionChanged(); }
    }

    public void SelectAllLargeFiles()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in LargeFiles) if (row.CanSelect) row.IsSelected = true; }
        finally { _suppressSelectionUpdates = false; SpaceSelectionChanged(); }
    }

    public void ClearLargeFileSelection()
    {
        if (IsBusy) return;
        _suppressSelectionUpdates = true;
        try { foreach (var row in LargeFiles) row.IsSelected = false; }
        finally { _suppressSelectionUpdates = false; SpaceSelectionChanged(); }
    }

    private async Task ScanCachesCoreAsync()
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var result = await _service.ScanCachesAsync(_cancellation.Token);
            _lastCacheScan = result;
            UpdateDrives(result.Drives);
            ReplaceCacheCategories(result.Categories);
            OnPropertyChanged(nameof(HasCacheScan));
            OnPropertyChanged(nameof(CacheHeadline));
            OnPropertyChanged(nameof(CacheDetail));
        }
        catch (OperationCanceledException)
        {
            CacheNotice = "已取消扫描安全缓存。";
        }
        catch (Exception error)
        {
            CacheNotice = $"扫描安全缓存失败：{error.Message}";
            await _journal.WriteAsync("磁盘缓存扫描", error.Message, level: "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            IsBusy = false;
            RefreshCommands();
        }
    }

    private Task CleanSelectedCachesAsync()
    {
        if (IsBusy || !HasCacheScan) return Task.CompletedTask;
        var selected = CacheCategories.Where(c => c.IsSelected && c.CanSelect).ToArray();
        if (selected.Length == 0) return Task.CompletedTask;

        var lines = selected.Select(c => $"• {c.Title}（{c.ItemCountText}，约 {c.SizeText}）");
        var includesRb = selected.Any(c => c.IsRecycleBin);
        if (!_dialogs.ConfirmAction("确认清理所选磁盘缓存",
            $"即将清理以下 {selected.Length} 个安全分类（预计约 {FileSizeFormatter.Format(selected.Sum(c => c.TotalBytes))}）：\n" +
            string.Join("\n", lines) + "\n\n" +
            (includesRb ? "注意：包含「系统回收站」，清空回收站无法撤销。\n" : string.Empty) +
            "说明：缓存清理不经过回收站，被占用或只读文件会自动跳过；绝不跟随符号链接或目录联接。\n\n确定继续吗？"))
        {
            CacheNotice = "已取消磁盘缓存清理，未删除任何文件。";
            return Task.CompletedTask;
        }

        _activeWork = CleanSelectedCachesCoreAsync(selected);
        return _activeWork;
    }

    private async Task CleanSelectedCachesCoreAsync(CacheCategoryRow[] selected)
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        _suppressSelectionUpdates = true;
        try
        {
            var ids = selected.Select(c => c.Id).ToArray();
            var results = await _service.CleanCategoriesAsync(ids, IsAdministrator, _cancellation.Token);
            var byId = selected.ToDictionary(c => c.Id);
            foreach (var res in results)
            {
                if (byId.TryGetValue(res.Id, out var row)) row.ApplyResult(res);
                await _journal.WriteAsync("磁盘缓存清理", $"{res.Title}：{res.Message}（释放 {FileSizeFormatter.Format(res.ReclaimedBytes)}）",
                    level: res.Status is DiskCleanupItemStatus.Failed or DiskCleanupItemStatus.Refused ? "警告" : "信息");
            }

            var totalReclaimed = results.Sum(r => r.ReclaimedBytes);
            var totalDeleted = results.Sum(r => r.DeletedCount);
            var totalFailed = results.Sum(r => r.FailedCount);
            CacheNotice = $"缓存清理完成：共清理 {totalDeleted:N0} 项，释放约 {FileSizeFormatter.Format(totalReclaimed)}" +
                (totalFailed > 0 ? $"（另有 {totalFailed:N0} 项因占用、只读或权限跳过）" : "。") +
                "点击「重新扫描」可刷新最新可清理量。";

            var drives = await _service.GetDrivesAsync();
            UpdateDrives(drives);
            OnPropertyChanged(nameof(CacheHeadline));
            OnPropertyChanged(nameof(CacheDetail));
        }
        catch (Exception error)
        {
            CacheNotice = $"清理缓存过程中出错：{error.Message}";
            await _journal.WriteAsync("磁盘缓存清理", error.Message, level: "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _suppressSelectionUpdates = false;
            CacheSelectionChanged();
            IsBusy = false;
            RefreshCommands();
        }
    }

    private async Task AnalyzeSpaceCoreAsync(string rootPath)
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        _lastSpaceAnalysis = null;
        ReplaceSpaceResults([], []);
        SpaceHeadline = "正在分析目录占用…";
        SpaceDetail = "后台扫描中，可随时取消；不跟随符号链接或目录联接。";
        CurrentScanDirectory = rootPath;
        SpaceNotice = string.Empty;
        OnPropertyChanged(nameof(HasSpaceAnalysis));
        try
        {
            var progress = new Progress<SpaceAnalysisProgress>(update =>
            {
                if (!IsBusy || _cancellation is null || _cancellation.IsCancellationRequested) return;
                SpaceDetail = $"已扫描 {update.DirectoriesVisited:N0} 个目录 · {update.FilesScanned:N0} 个文件 · 累计 {FileSizeFormatter.Format(update.TotalBytes)}";
                CurrentScanDirectory = update.CurrentDirectory;
            });

            var result = await _service.AnalyzeSpaceAsync(rootPath, progress, _cancellation.Token);
            _lastSpaceAnalysis = result;
            if (!string.IsNullOrWhiteSpace(result.RootPath))
            {
                _spaceRootPath = result.RootPath;
                OnPropertyChanged(nameof(SpaceRootPath));
            }
            ReplaceSpaceResults(result.Subfolders, result.LargeFiles);

            SpaceHeadline = result.WasCancelled
                ? $"分析已取消 · 累计 {FileSizeFormatter.Format(result.TotalBytes)}"
                : result.Issues.Count > 0
                    ? $"分析完成（部分受限）· 合计 {FileSizeFormatter.Format(result.TotalBytes)}"
                    : $"分析完成 · 合计 {FileSizeFormatter.Format(result.TotalBytes)}";
            SpaceDetail = $"{result.DirectoryCount:N0} 个目录 · {result.FileCount:N0} 个文件 · 跳过 {result.SkippedReparsePoints:N0} 个重解析点 · {result.Issues.Count:N0} 个受限项";
            SpaceNotice = result.WasCancelled
                ? "分析已取消，列表仅展示取消前已统计的目录与大文件。"
                : result.Issues.Count > 0
                    ? "部分系统目录因权限不足未能展开，总量仅反映可访问部分；可点击「查看受限项」了解详情。"
                    : string.Empty;

            await _journal.WriteAsync("磁盘空间分析", $"{SpaceHeadline}；{SpaceDetail}", result.RootPath,
                result.WasCancelled || result.Issues.Count > 0 ? "警告" : "信息");
        }
        catch (Exception error)
        {
            SpaceHeadline = "空间分析失败";
            SpaceDetail = error.Message;
            SpaceNotice = "未能完成空间分析，请检查路径有效性或访问权限。";
            await _journal.WriteAsync("磁盘空间分析", error.Message, rootPath, "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            CurrentScanDirectory = string.Empty;
            IsBusy = false;
            OnPropertyChanged(nameof(HasSpaceAnalysis));
            RefreshCommands();
        }
    }

    private Task RecycleSelectedFilesAsync()
    {
        if (IsBusy || _lastSpaceAnalysis is null) return Task.CompletedTask;
        var selected = LargeFiles.Where(f => f.IsSelected && f.CanSelect).ToArray();
        if (selected.Length == 0) return Task.CompletedTask;

        var preview = string.Join("\n", selected.Take(5).Select(f => $"• {f.Name}（{f.SizeText}）"));
        if (selected.Length > 5) preview += $"\n• … 等共 {selected.Length} 个文件";
        if (!_dialogs.ConfirmAction("确认移入回收站",
            $"即将把以下 {selected.Length} 个大文件（共 {FileSizeFormatter.Format(selected.Sum(f => f.SizeBytes))}）移入 Windows 回收站：\n" +
            preview + "\n\n" +
            "说明：文件会移入回收站而非永久删除，可在回收站中还原；若文件路径过长或超出回收站容量，WinKit 会拒绝操作而不会降级为永久删除。\n\n确定继续吗？"))
        {
            SpaceNotice = "已取消移入回收站，未修改任何文件。";
            return Task.CompletedTask;
        }

        _activeWork = RecycleSelectedFilesCoreAsync(_lastSpaceAnalysis.RootPath, selected);
        return _activeWork;
    }

    private async Task RecycleSelectedFilesCoreAsync(string scannedRoot, LargeFileRow[] selected)
    {
        _cancellation = new CancellationTokenSource();
        IsBusy = true;
        _suppressSelectionUpdates = true;
        try
        {
            var results = await _service.MoveLargeFilesToRecycleBinAsync(
                scannedRoot, selected.Select(r => r.Candidate).ToArray(), _cancellation.Token);
            var byPath = selected.ToDictionary(r => r.FullPath, StringComparer.OrdinalIgnoreCase);
            foreach (var res in results)
            {
                if (byPath.TryGetValue(res.File.FullPath, out var row)) row.ApplyResult(res);
                await _journal.WriteAsync("大文件移入回收站", $"{res.Status}：{res.Message}", res.File.FullPath,
                    res.Status is RecycleFileStatus.Failed or RecycleFileStatus.Refused ? "警告" : "信息");
            }

            var moved = results.Count(r => r.Status == RecycleFileStatus.MovedToRecycleBin);
            var movedBytes = results.Where(r => r.Status == RecycleFileStatus.MovedToRecycleBin).Sum(r => r.File.SizeBytes);
            var failed = results.Count(r => r.Status is RecycleFileStatus.Failed or RecycleFileStatus.Refused);
            SpaceNotice = $"操作完成：已将 {moved} 个文件（{FileSizeFormatter.Format(movedBytes)}）移入回收站" +
                (failed > 0 ? $"，另有 {failed} 个失败或被拒绝（悬停状态查看原因）。" : "，可在回收站还原，或在「安全缓存清理」中清空回收站以彻底释放空间。");

            var drives = await _service.GetDrivesAsync();
            UpdateDrives(drives);
        }
        catch (Exception error)
        {
            SpaceNotice = $"移入回收站失败：{error.Message}";
            await _journal.WriteAsync("大文件移入回收站", error.Message, scannedRoot, "错误");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _suppressSelectionUpdates = false;
            SpaceSelectionChanged();
            IsBusy = false;
            RefreshCommands();
        }
    }

    private void OnDriveChipSelected(string driveRoot)
    {
        if (IsBusy) return;
        IsCacheMode = false;
        _ = AnalyzeSpaceAsync(driveRoot);
    }

    private void BrowseSpaceRoot()
    {
        try
        {
            var selected = _dialogs.BrowseFolder(SpaceRootPath);
            if (selected is not null) SpaceRootPath = selected;
        }
        catch (Exception error) { _dialogs.ShowMessage("无法选择文件夹", error.Message); }
    }

    private bool CanGoUpLevel()
    {
        var current = SpaceRootPath.Trim().TrimEnd('\\');
        return current.Length > 2 && Path.GetDirectoryName(current) is { Length: > 0 };
    }

    private Task GoUpLevelAsync()
    {
        var current = SpaceRootPath.Trim().TrimEnd('\\');
        var parent = Path.GetDirectoryName(current);
        return string.IsNullOrWhiteSpace(parent) ? Task.CompletedTask : AnalyzeSpaceAsync(parent);
    }

    private Task DrillDownSelectedFolderAsync() =>
        ActiveFolder is { CanDrillDown: true } folder ? AnalyzeSpaceAsync(folder.FullPath) : Task.CompletedTask;

    private void OpenSelectedFolder()
    {
        if (ActiveFolder is null) return;
        if (!Directory.Exists(ActiveFolder.FullPath))
        {
            _dialogs.ShowMessage("无法打开目录", $"目录不存在：{ActiveFolder.FullPath}");
            return;
        }
        _dialogs.OpenDirectory(ActiveFolder.FullPath);
    }

    private void OpenLargeFileFolder()
    {
        if (ActiveLargeFile is null) return;
        var dir = ActiveLargeFile.ParentDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _dialogs.ShowMessage("无法打开位置", $"找不到目录：{dir}");
            return;
        }
        _dialogs.OpenDirectory(dir);
    }

    private void CopyLargeFilePath()
    {
        if (ActiveLargeFile is not null) _dialogs.CopyText(ActiveLargeFile.FullPath);
    }

    private void OpenCategoryLocation()
    {
        if (ActiveCategory is null || ActiveCategory.IsRecycleBin) return;
        var existing = ActiveCategory.Locations.FirstOrDefault(Directory.Exists);
        if (existing is null)
        {
            _dialogs.ShowMessage("目录不存在", $"该分类下暂无可打开的本地目录：\n{string.Join("\n", ActiveCategory.Locations)}");
            return;
        }
        _dialogs.OpenDirectory(existing);
    }

    private void ShowCacheIssues()
    {
        if (_lastCacheScan is null) return;
        var issues = _lastCacheScan.Categories.SelectMany(c => c.Issues.Select(i => $"[{c.Title}] {i.Path}\n原因：{i.Message}")).ToArray();
        var locations = _lastCacheScan.Categories.Select(c => $"• {c.Title}：{string.Join("；", c.Locations)}");
        var text = "安全缓存扫描路径：\n" + string.Join("\n", locations) + "\n\n" +
            (issues.Length == 0 ? "没有报告扫描受限项。" : "受限与跳过记录：\n" + string.Join("\n\n", issues));
        _dialogs.ShowTextReport("安全缓存路径与受限项", text);
    }

    private void ShowSpaceIssues()
    {
        if (_lastSpaceAnalysis is null) return;
        var text = $"分析根目录：{_lastSpaceAnalysis.RootPath}\n" +
            $"状态：{(_lastSpaceAnalysis.WasCancelled ? "已取消（部分结果）" : _lastSpaceAnalysis.Issues.Count > 0 ? "部分路径受限" : "完成")}\n" +
            $"主动跳过的重解析点：{_lastSpaceAnalysis.SkippedReparsePoints} 个。\n\n" +
            (_lastSpaceAnalysis.Issues.Count == 0
                ? "没有报告访问受限路径。"
                : string.Join("\n\n", _lastSpaceAnalysis.Issues.Select(i => $"路径：{i.Path}\n原因：{i.Message}")));
        _dialogs.ShowTextReport("空间分析受限项", text);
    }

    private void UpdateDrives(IReadOnlyList<DriveSpaceInfo> drives)
    {
        Drives.Clear();
        foreach (var drive in drives) Drives.Add(new DriveChipItem(drive, OnDriveChipSelected));
        if (drives.Count == 0) return;
        var needsDefault = string.IsNullOrWhiteSpace(_spaceRootPath)
            || (_spaceRootPath.Length <= 3 && !drives.Any(d => string.Equals(d.RootPath, _spaceRootPath, StringComparison.OrdinalIgnoreCase)));
        if (needsDefault)
        {
            _spaceRootPath = drives[0].RootPath;
            OnPropertyChanged(nameof(SpaceRootPath));
        }
    }

    private static string ResolveDefaultSpaceRoot()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrWhiteSpace(root) && root.Length >= 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\')
                return char.ToUpperInvariant(root[0]) + @":\";
        }
        catch { /* Fall back to C:\ when system directory cannot be queried. */ }
        return @"C:\";
    }

    private void ReplaceCacheCategories(IReadOnlyList<DiskCleanupCategoryScan> categories)
    {
        _suppressSelectionUpdates = true;
        try
        {
            foreach (var row in CacheCategories) row.PropertyChanged -= CacheRowChanged;
            CacheCategories.Clear();
            ActiveCategory = null;
            foreach (var scan in categories)
            {
                var row = new CacheCategoryRow(scan, IsAdministrator);
                row.PropertyChanged += CacheRowChanged;
                CacheCategories.Add(row);
            }
        }
        finally
        {
            _suppressSelectionUpdates = false;
            CacheSelectionChanged();
        }
    }

    private void ReplaceSpaceResults(IReadOnlyList<FolderSpaceEntry> folders, IReadOnlyList<LargeFileCandidate> largeFiles)
    {
        _suppressSelectionUpdates = true;
        try
        {
            Subfolders.Clear();
            ActiveFolder = null;
            foreach (var folder in folders) Subfolders.Add(new FolderSpaceRow(folder));

            foreach (var row in LargeFiles) row.PropertyChanged -= LargeFileRowChanged;
            LargeFiles.Clear();
            ActiveLargeFile = null;
            foreach (var file in largeFiles)
            {
                var row = new LargeFileRow(file);
                row.PropertyChanged += LargeFileRowChanged;
                LargeFiles.Add(row);
            }
        }
        finally
        {
            _suppressSelectionUpdates = false;
            OnPropertyChanged(nameof(IsFoldersEmpty));
            OnPropertyChanged(nameof(IsLargeFilesEmpty));
            SpaceSelectionChanged();
        }
    }

    private void CacheRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionUpdates && (e.PropertyName is nameof(CacheCategoryRow.IsSelected) or nameof(CacheCategoryRow.CanSelect)))
            CacheSelectionChanged();
    }

    private void LargeFileRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressSelectionUpdates && (e.PropertyName is nameof(LargeFileRow.IsSelected) or nameof(LargeFileRow.CanSelect)))
            SpaceSelectionChanged();
    }

    private void CacheSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCacheCount));
        OnPropertyChanged(nameof(SelectedCacheBytes));
        OnPropertyChanged(nameof(CacheSelectionSummary));
        RefreshCommands();
    }

    private void SpaceSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedLargeFileCount));
        OnPropertyChanged(nameof(SelectedLargeFileBytes));
        OnPropertyChanged(nameof(SpaceSelectionSummary));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        ScanCachesCommand.RaiseCanExecuteChanged();
        CleanSelectedCachesCommand.RaiseCanExecuteChanged();
        SelectAllCachesCommand.RaiseCanExecuteChanged();
        ClearCacheSelectionCommand.RaiseCanExecuteChanged();
        OpenCategoryLocationCommand.RaiseCanExecuteChanged();
        ShowCacheIssuesCommand.RaiseCanExecuteChanged();
        BrowseSpaceRootCommand.RaiseCanExecuteChanged();
        AnalyzeSpaceCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        GoUpLevelCommand.RaiseCanExecuteChanged();
        DrillDownFolderCommand.RaiseCanExecuteChanged();
        OpenSelectedFolderCommand.RaiseCanExecuteChanged();
        ShowSpaceIssuesCommand.RaiseCanExecuteChanged();
        SelectAllLargeFilesCommand.RaiseCanExecuteChanged();
        ClearLargeFileSelectionCommand.RaiseCanExecuteChanged();
        RecycleSelectedFilesCommand.RaiseCanExecuteChanged();
        OpenLargeFileFolderCommand.RaiseCanExecuteChanged();
        CopyLargeFilePathCommand.RaiseCanExecuteChanged();
    }

    private void ReportUnexpectedError(Exception error) => _dialogs.ShowMessage("操作未完成", error.Message);
}
