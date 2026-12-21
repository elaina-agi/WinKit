using WinKit.Core.DiskCleanup;

namespace WinKit.Desktop.Testing;

// UI fixtures never clean real system caches, empty the real Recycle Bin or move real user files.
internal sealed class TestDiskCleanupBackend : IDiskCleanupBackend
{
    private const long Gb = 1024L * 1024 * 1024;
    private const long Mb = 1024L * 1024;

    private long _cFreeBytes = 46 * Gb;
    private readonly Dictionary<DiskCleanupCategoryId, (long Bytes, int Items)> _cacheState = new()
    {
        [DiskCleanupCategoryId.UserTemp] = (620 * Mb, 412),
        [DiskCleanupCategoryId.ThumbnailCache] = (84 * Mb, 18),
        [DiskCleanupCategoryId.CrashAndWer] = (115 * Mb, 9),
        [DiskCleanupCategoryId.DevCaches] = (1450 * Mb, 2310),
        [DiskCleanupCategoryId.RecycleBin] = (340 * Mb, 27),
        [DiskCleanupCategoryId.SystemTemp] = (180 * Mb, 64),
        [DiskCleanupCategoryId.WindowsUpdateCache] = (2150 * Mb, 19)
    };

    private readonly List<LargeFileCandidate> _largeFiles =
    [
        new(@"C:\Users\Demo\Downloads\ubuntu-24.04-desktop.iso", "ubuntu-24.04-desktop.iso", @"C:\Users\Demo\Downloads", 4 * Gb + 200 * Mb, new DateTime(2026, 11, 10, 8, 30, 0, DateTimeKind.Utc)),
        new(@"C:\Users\Demo\Videos\project-demo-4k.mp4", "project-demo-4k.mp4", @"C:\Users\Demo\Videos", 1 * Gb + 850 * Mb, new DateTime(2026, 12, 1, 14, 15, 0, DateTimeKind.Utc)),
        new(@"C:\Users\Demo\Downloads\archive-backup.zip", "archive-backup.zip", @"C:\Users\Demo\Downloads", 960 * Mb, new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc)),
        new(@"C:\ProgramData\DockerDesktop\disk.vhdx", "disk.vhdx", @"C:\ProgramData\DockerDesktop", 6 * Gb + 400 * Mb, new DateTime(2026, 12, 18, 9, 20, 0, DateTimeKind.Utc))
    ];

    public IReadOnlyList<DriveSpaceInfo> GetDrives() =>
    [
        new(@"C:\", "系统盘", 238 * Gb, _cFreeBytes),
        new(@"D:\", "数据盘", 512 * Gb, 290 * Gb)
    ];

    public DiskCacheScanResult ScanCaches(CancellationToken cancellationToken)
    {
        DiskCleanupCategoryScan Make(DiskCleanupCategoryId id, string title, string group, string desc, string impact, bool admin, bool rb, string loc)
        {
            var (bytes, items) = _cacheState[id];
            return new DiskCleanupCategoryScan(id, title, group, desc, impact, admin, rb, [loc], bytes, items, 0, []);
        }

        return new DiskCacheScanResult(DateTimeOffset.Now, GetDrives(),
        [
            Make(DiskCleanupCategoryId.UserTemp, "用户临时文件", "系统与常规", "当前用户的 %TEMP% 临时目录内容。", "正在占用的临时文件会自动跳过。", false, false, @"C:\Users\Demo\AppData\Local\Temp"),
            Make(DiskCleanupCategoryId.ThumbnailCache, "缩略图与图标缓存", "系统与常规", "资源管理器缩略图与图标缓存。", "清理后按需自动重建。", false, false, @"C:\Users\Demo\AppData\Local\Microsoft\Windows\Explorer"),
            Make(DiskCleanupCategoryId.CrashAndWer, "崩溃转储与错误报告", "系统与常规", "本地崩溃转储与错误报告归档。", "仅清理诊断报告，不影响个人文件。", false, false, @"C:\Users\Demo\AppData\Local\CrashDumps"),
            Make(DiskCleanupCategoryId.DevCaches, "常见开发工具缓存", "开发缓存", "NuGet、npm-cache 与 pip 缓存目录。", "不影响项目代码；下次构建会重新下载。", false, false, @"C:\Users\Demo\AppData\Local\NuGet\v3-cache"),
            Make(DiskCleanupCategoryId.RecycleBin, "系统回收站", "系统与常规", "所有本地磁盘的 Windows 回收站文件。", "清空回收站不可撤销。", false, true, "Windows 回收站"),
            Make(DiskCleanupCategoryId.SystemTemp, "Windows 系统临时目录", "管理员清理", "C:\\Windows\\Temp 临时文件。", "需要管理员权限。", true, false, @"C:\Windows\Temp"),
            Make(DiskCleanupCategoryId.WindowsUpdateCache, "Windows 更新下载缓存", "管理员清理", "SoftwareDistribution\\Download 缓存。", "需要管理员权限，不强停服务。", true, false, @"C:\Windows\SoftwareDistribution\Download")
        ]);
    }

    public DiskCategoryCleanupResult CleanCategory(DiskCleanupCategoryScan category, bool isAdministrator, CancellationToken cancellationToken)
    {
        if (category.RequiresAdmin && !isAdministrator)
            return new(category.Id, category.Title, DiskCleanupItemStatus.Refused, 0, 0, 0, 0, "需要管理员权限。", []);
        var (bytes, items) = _cacheState[category.Id];
        if (bytes == 0 && items == 0)
            return new(category.Id, category.Title, DiskCleanupItemStatus.Skipped, 0, 0, 0, 0, "无可清理项。", []);

        _cacheState[category.Id] = (0, 0);
        _cFreeBytes = Math.Min(238 * Gb, _cFreeBytes + bytes);
        return new(category.Id, category.Title, DiskCleanupItemStatus.Cleaned, bytes, items, 0, 0,
            category.IsRecycleBin ? "已清空 Windows 回收站。" : $"已清理 {items:N0} 项。", []);
    }

    public SpaceAnalysisResult AnalyzeSpace(string rootPath, IProgress<SpaceAnalysisProgress>? progress, CancellationToken cancellationToken)
    {
        var normalized = rootPath.TrimEnd('\\');
        if (normalized.Length == 2 && normalized[1] == ':') normalized += @"\";
        var prefix = normalized.EndsWith('\\') ? normalized : normalized + @"\";
        var matching = _largeFiles
            .Where(f => f.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.SizeBytes)
            .ToArray();

        progress?.Report(new SpaceAnalysisProgress(42, matching.Length + 120, matching.Sum(f => f.SizeBytes), normalized));

        IReadOnlyList<FolderSpaceEntry> folders;
        long totalBytes;
        if (string.Equals(normalized, @"C:\", StringComparison.OrdinalIgnoreCase))
        {
            var usersBytes = matching.Where(f => f.FullPath.StartsWith(@"C:\Users\", StringComparison.OrdinalIgnoreCase)).Sum(f => f.SizeBytes) + 12 * Gb;
            var programDataBytes = matching.Where(f => f.FullPath.StartsWith(@"C:\ProgramData\", StringComparison.OrdinalIgnoreCase)).Sum(f => f.SizeBytes) + 5 * Gb;
            var windowsBytes = 24 * Gb;
            totalBytes = usersBytes + programDataBytes + windowsBytes;
            folders =
            [
                new(@"C:\Windows", "Windows", windowsBytes, 84200, Math.Round(windowsBytes * 100.0 / totalBytes, 1)),
                new(@"C:\Users", "Users", usersBytes, 14320, Math.Round(usersBytes * 100.0 / totalBytes, 1)),
                new(@"C:\ProgramData", "ProgramData", programDataBytes, 4120, Math.Round(programDataBytes * 100.0 / totalBytes, 1))
            ];
            folders = folders.OrderByDescending(f => f.TotalBytes).ToArray();
        }
        else if (string.Equals(normalized, @"C:\Users", StringComparison.OrdinalIgnoreCase))
        {
            var demoBytes = matching.Sum(f => f.SizeBytes) + 10 * Gb;
            var publicBytes = 2 * Gb;
            totalBytes = demoBytes + publicBytes;
            folders =
            [
                new(@"C:\Users\Demo", "Demo", demoBytes, 12800, Math.Round(demoBytes * 100.0 / totalBytes, 1)),
                new(@"C:\Users\Public", "Public", publicBytes, 1520, Math.Round(publicBytes * 100.0 / totalBytes, 1))
            ];
        }
        else
        {
            totalBytes = matching.Sum(f => f.SizeBytes);
            folders = matching.Length > 0
                ? [new(normalized, "（当前目录散落文件）", totalBytes, matching.Length, 100.0, IsVirtualFilesBucket: true)]
                : [];
        }

        return new SpaceAnalysisResult(
            RootPath: normalized,
            CapturedAt: DateTimeOffset.Now,
            TotalBytes: totalBytes,
            DirectoryCount: 42,
            FileCount: matching.Length + 120,
            SkippedReparsePoints: 2,
            WasCancelled: false,
            Subfolders: folders,
            LargeFiles: matching,
            Issues: []);
    }

    public RecycleFileResult MoveFileToRecycleBin(string scannedRoot, LargeFileCandidate candidate)
    {
        var index = _largeFiles.FindIndex(f => string.Equals(f.FullPath, candidate.FullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return new(candidate, RecycleFileStatus.AlreadyMissing, "文件已不存在。");
        var removed = _largeFiles[index];
        _largeFiles.RemoveAt(index);
        var (rbBytes, rbItems) = _cacheState[DiskCleanupCategoryId.RecycleBin];
        _cacheState[DiskCleanupCategoryId.RecycleBin] = (rbBytes + removed.SizeBytes, rbItems + 1);
        return new(candidate, RecycleFileStatus.MovedToRecycleBin, "已移入回收站，可在 Windows 回收站中还原。");
    }
}
