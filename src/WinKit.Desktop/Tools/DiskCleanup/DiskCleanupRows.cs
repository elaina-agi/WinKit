using WinKit.Core.DiskCleanup;
using WinKit.Desktop.Infrastructure;

namespace WinKit.Desktop.Tools.DiskCleanup;

public sealed class DriveChipItem(DriveSpaceInfo drive, Action<string> onSelect)
{
    public DriveSpaceInfo Drive { get; } = drive;
    public string RootPath => Drive.RootPath;
    public string Title => $"{Drive.RootPath.TrimEnd('\\')} ({Drive.Label})";
    public string SpaceText => $"可用 {FileSizeFormatter.Format(Drive.FreeBytes)} / {FileSizeFormatter.Format(Drive.TotalBytes)} · {Drive.UsedPercent}%";
    public int UsedPercent => Drive.UsedPercent;
    public string TooltipText => $"{Drive.RootPath} {Drive.Label}\n已用 {FileSizeFormatter.Format(Drive.UsedBytes)} / 总计 {FileSizeFormatter.Format(Drive.TotalBytes)}（{Drive.UsedPercent}%）\n点击切换到空间占用分析并扫描此磁盘";
    public RelayCommand SelectCommand { get; } = new(() => onSelect(drive.RootPath));
}

public sealed class CacheCategoryRow : ObservableObject
{
    private bool _isSelected;
    private bool _canSelect;
    private string _status;
    private string _statusDetail;
    private string _statusTone;
    private long _totalBytes;
    private int _itemCount;

    public CacheCategoryRow(DiskCleanupCategoryScan scan, bool isAdministrator)
    {
        Scan = scan;
        _totalBytes = scan.TotalBytes;
        _itemCount = scan.ItemCount;
        var hasWork = scan.TotalBytes > 0 || scan.ItemCount > 0;
        var blockedByAdmin = scan.RequiresAdmin && !isAdministrator;
        _canSelect = !blockedByAdmin && hasWork;
        _status = blockedByAdmin
            ? "需管理员"
            : hasWork
                ? (scan.IsRecycleBin ? "可清空（不可撤销）" : "可清理")
                : "无可清理项";
        _statusDetail = blockedByAdmin
            ? "该分类需要管理员权限。请关闭 WinKit，右键选择「以管理员身份运行」。"
            : scan.Issues.Count > 0
                ? $"{scan.ImpactNote}\n扫描期间有 {scan.Issues.Count} 处路径无法访问。"
                : scan.ImpactNote;
        _statusTone = "Muted";

        var paths = string.Join("\n  ", scan.Locations);
        DetailTooltip = $"{scan.Title}（{scan.Group}）\n{scan.Description}\n影响：{scan.ImpactNote}\n位置：\n  {paths}" +
            (scan.SkippedReparsePoints > 0 ? $"\n已主动跳过 {scan.SkippedReparsePoints} 个重解析点。" : string.Empty);
    }

    public DiskCleanupCategoryScan Scan { get; }
    public DiskCleanupCategoryId Id => Scan.Id;
    public string Title => Scan.Title;
    public string Group => Scan.Group;
    public bool RequiresAdmin => Scan.RequiresAdmin;
    public bool IsRecycleBin => Scan.IsRecycleBin;
    public IReadOnlyList<string> Locations => Scan.Locations;
    public string DetailTooltip { get; }

    public long TotalBytes
    {
        get => _totalBytes;
        private set
        {
            if (SetProperty(ref _totalBytes, value)) OnPropertyChanged(nameof(SizeText));
        }
    }

    public int ItemCount
    {
        get => _itemCount;
        private set
        {
            if (SetProperty(ref _itemCount, value)) OnPropertyChanged(nameof(ItemCountText));
        }
    }

    public string SizeText => FileSizeFormatter.Format(TotalBytes);
    public string ItemCountText => $"{ItemCount:N0} 项";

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

    public void ApplyResult(DiskCategoryCleanupResult result)
    {
        IsSelected = false;
        switch (result.Status)
        {
            case DiskCleanupItemStatus.Cleaned:
                TotalBytes = Math.Max(0, TotalBytes - result.ReclaimedBytes);
                ItemCount = Math.Max(0, ItemCount - result.DeletedCount);
                Status = result.FailedCount > 0
                    ? $"已清理 (-{FileSizeFormatter.Format(result.ReclaimedBytes)}，有跳过)"
                    : $"已清理 (-{FileSizeFormatter.Format(result.ReclaimedBytes)})";
                StatusTone = "Success";
                StatusDetail = result.Message;
                CanSelect = false;
                break;
            case DiskCleanupItemStatus.Skipped:
                Status = "已跳过";
                StatusTone = "Muted";
                StatusDetail = result.Message;
                CanSelect = false;
                break;
            case DiskCleanupItemStatus.Refused:
                Status = "已拒绝";
                StatusTone = "Danger";
                StatusDetail = result.Message;
                CanSelect = false;
                break;
            default:
                Status = "清理失败";
                StatusTone = "Danger";
                StatusDetail = result.Message;
                CanSelect = false;
                break;
        }
    }
}

public sealed class FolderSpaceRow(FolderSpaceEntry entry)
{
    public FolderSpaceEntry Entry { get; } = entry;
    public string FullPath => Entry.FullPath;
    public string Name => Entry.Name;
    public long TotalBytes => Entry.TotalBytes;
    public string SizeText => FileSizeFormatter.Format(Entry.TotalBytes);
    public string ShareText => $"{Entry.SharePercent:0.0}%";
    public double SharePercent => Entry.SharePercent;
    public bool IsVirtualFilesBucket => Entry.IsVirtualFilesBucket;
    public bool CanDrillDown => !Entry.IsVirtualFilesBucket;
    public string DetailTooltip => Entry.IsVirtualFilesBucket
        ? $"当前目录直接存放的散落文件（{Entry.FileCount:N0} 个，共 {SizeText}）"
        : $"{Entry.FullPath}\n体积：{SizeText}（占比 {ShareText}）· 文件数：{Entry.FileCount:N0}\n双击或点击「深入分析」可继续下钻查看";
}

public sealed class LargeFileRow(LargeFileCandidate candidate) : ObservableObject
{
    private bool _isSelected;
    private bool _canSelect = true;
    private string _status = "可移入回收站";
    private string _statusDetail = "默认不勾选；确认后将移入 Windows 回收站，可还原。";
    private string _statusTone = "Muted";

    public LargeFileCandidate Candidate { get; } = candidate;
    public string FullPath => Candidate.FullPath;
    public string Name => Candidate.Name;
    public string ParentDirectory => Candidate.ParentDirectory;
    public long SizeBytes => Candidate.SizeBytes;
    public string SizeText => FileSizeFormatter.Format(Candidate.SizeBytes);
    public string ModifiedText => Candidate.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DetailTooltip => $"{Candidate.FullPath}\n大小：{SizeText} · 修改时间：{ModifiedText}";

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

    public void ApplyResult(RecycleFileResult result)
    {
        IsSelected = false;
        Status = result.Status switch
        {
            RecycleFileStatus.MovedToRecycleBin => "已移入回收站",
            RecycleFileStatus.AlreadyMissing => "已不存在",
            RecycleFileStatus.Refused => "已拒绝",
            _ => "失败"
        };
        StatusTone = result.Status switch
        {
            RecycleFileStatus.MovedToRecycleBin => "Success",
            RecycleFileStatus.AlreadyMissing => "Muted",
            _ => "Danger"
        };
        StatusDetail = result.Message;
        CanSelect = result.Status == RecycleFileStatus.Failed;
    }
}
