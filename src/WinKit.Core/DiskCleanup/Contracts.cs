namespace WinKit.Core.DiskCleanup;

public enum DiskCleanupCategoryId
{
    UserTemp,
    ThumbnailCache,
    CrashAndWer,
    DevCaches,
    RecycleBin,
    SystemTemp,
    WindowsUpdateCache
}

public sealed record DriveSpaceInfo(
    string RootPath,
    string Label,
    long TotalBytes,
    long FreeBytes)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public int UsedPercent => TotalBytes > 0
        ? (int)Math.Clamp(Math.Round(UsedBytes * 100.0 / TotalBytes), 0, 100)
        : 0;
}

public sealed record DiskCleanupCategoryScan(
    DiskCleanupCategoryId Id,
    string Title,
    string Group,
    string Description,
    string ImpactNote,
    bool RequiresAdmin,
    bool IsRecycleBin,
    IReadOnlyList<string> Locations,
    long TotalBytes,
    int ItemCount,
    int SkippedReparsePoints,
    IReadOnlyList<DiskScanIssue> Issues);

public sealed record DiskCacheScanResult(
    DateTimeOffset CapturedAt,
    IReadOnlyList<DriveSpaceInfo> Drives,
    IReadOnlyList<DiskCleanupCategoryScan> Categories);

public enum DiskCleanupItemStatus { Cleaned, Skipped, Refused, Failed }

public sealed record DiskCategoryCleanupResult(
    DiskCleanupCategoryId Id,
    string Title,
    DiskCleanupItemStatus Status,
    long ReclaimedBytes,
    int DeletedCount,
    int FailedCount,
    int SkippedReparsePoints,
    string Message,
    IReadOnlyList<DiskScanIssue> Issues);

public sealed record FolderSpaceEntry(
    string FullPath,
    string Name,
    long TotalBytes,
    int FileCount,
    double SharePercent,
    bool IsVirtualFilesBucket = false);

public sealed record LargeFileCandidate(
    string FullPath,
    string Name,
    string ParentDirectory,
    long SizeBytes,
    DateTime LastWriteTimeUtc);

public sealed record DiskScanIssue(string Path, string Message);

public sealed record SpaceAnalysisProgress(
    int DirectoriesVisited,
    int FilesScanned,
    long TotalBytes,
    string CurrentDirectory);

public sealed record SpaceAnalysisResult(
    string RootPath,
    DateTimeOffset CapturedAt,
    long TotalBytes,
    int DirectoryCount,
    int FileCount,
    int SkippedReparsePoints,
    bool WasCancelled,
    IReadOnlyList<FolderSpaceEntry> Subfolders,
    IReadOnlyList<LargeFileCandidate> LargeFiles,
    IReadOnlyList<DiskScanIssue> Issues);

public enum RecycleFileStatus { MovedToRecycleBin, AlreadyMissing, Refused, Failed }

public sealed record RecycleFileResult(
    LargeFileCandidate File,
    RecycleFileStatus Status,
    string Message);

public interface IDiskCleanupBackend
{
    IReadOnlyList<DriveSpaceInfo> GetDrives();
    DiskCacheScanResult ScanCaches(CancellationToken cancellationToken);
    DiskCategoryCleanupResult CleanCategory(DiskCleanupCategoryScan category, bool isAdministrator, CancellationToken cancellationToken);
    SpaceAnalysisResult AnalyzeSpace(string rootPath, IProgress<SpaceAnalysisProgress>? progress, CancellationToken cancellationToken);
    RecycleFileResult MoveFileToRecycleBin(string scannedRoot, LargeFileCandidate candidate);
}
