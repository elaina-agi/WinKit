using System.ComponentModel;
using System.Runtime.Versioning;

namespace WinKit.Core.DiskCleanup;

[SupportedOSPlatform("windows")]
internal sealed class WindowsDiskCleanupBackend : IDiskCleanupBackend
{
    private const int TopLargeFilesLimit = 200;
    private const int MaxIssuesPerCategory = 200;
    private const int MaxIssuesPerAnalysis = 300;

    internal sealed record CategorySpec(
        DiskCleanupCategoryId Id,
        string Title,
        string Group,
        string Description,
        string ImpactNote,
        bool RequiresAdmin,
        bool IsRecycleBin,
        IReadOnlyList<string> Locations,
        Func<string, bool>? FileFilter = null);

    private readonly Func<IReadOnlyList<CategorySpec>> _categoryProvider;

    public WindowsDiskCleanupBackend() : this(BuildDefaultCategories) { }

    internal WindowsDiskCleanupBackend(Func<IReadOnlyList<CategorySpec>> categoryProvider) =>
        _categoryProvider = categoryProvider;

    public IReadOnlyList<DriveSpaceInfo> GetDrives()
    {
        var drives = new List<DriveSpaceInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                drives.Add(new DriveSpaceInfo(
                    RootPath: drive.Name,
                    Label: string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel,
                    TotalBytes: drive.TotalSize,
                    FreeBytes: drive.AvailableFreeSpace));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* Skip unreadable drives without breaking the toolbox. */ }
        }
        return drives;
    }

    public DiskCacheScanResult ScanCaches(CancellationToken cancellationToken)
    {
        var drives = GetDrives();
        var specs = _categoryProvider();
        var scans = new List<DiskCleanupCategoryScan>(specs.Count);

        foreach (var spec in specs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (spec.IsRecycleBin)
            {
                var issues = new List<DiskScanIssue>();
                long bytes = 0;
                int items = 0;
                try
                {
                    var (rbBytes, rbItems) = DiskNativeFs.QueryRecycleBin();
                    bytes = rbBytes;
                    items = (int)Math.Min(int.MaxValue, rbItems);
                }
                catch (Exception error) when (IsExpected(error))
                { issues.Add(new("回收站", error.Message)); }

                scans.Add(new DiskCleanupCategoryScan(
                    spec.Id, spec.Title, spec.Group, spec.Description, spec.ImpactNote,
                    spec.RequiresAdmin, IsRecycleBin: true, spec.Locations, bytes, items, 0, issues));
                continue;
            }

            long totalBytes = 0;
            int itemCount = 0;
            int skippedReparse = 0;
            var categoryIssues = new List<DiskScanIssue>();
            var activeLocations = new List<string>();

            foreach (var rawPath in spec.Locations.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string normalized;
                try { normalized = DiskNativeFs.NormalizeLocalPath(rawPath); }
                catch (DiskSafetyException error)
                {
                    AddIssue(categoryIssues, rawPath, error.Message, MaxIssuesPerCategory);
                    continue;
                }

                try
                {
                    DiskNativeFs.EnsureSafeDirectoryChain(normalized, allowMissingLeaf: true);
                    if (!DiskNativeFs.TryGetAttributes(normalized, out var attrs, out _)) continue;
                    if ((attrs & DiskNativeFs.FileAttributeDirectory) == 0) continue;
                    activeLocations.Add(normalized);
                    ScanDirectoryRecursive(normalized, depth: 0, spec.FileFilter,
                        ref totalBytes, ref itemCount, ref skippedReparse, categoryIssues, cancellationToken);
                }
                catch (Exception error) when (IsExpected(error))
                {
                    AddIssue(categoryIssues, normalized, Explain(error), MaxIssuesPerCategory);
                }
            }

            scans.Add(new DiskCleanupCategoryScan(
                spec.Id, spec.Title, spec.Group, spec.Description, spec.ImpactNote,
                spec.RequiresAdmin, IsRecycleBin: false,
                activeLocations.Count > 0 ? activeLocations : spec.Locations,
                totalBytes, itemCount, skippedReparse, categoryIssues));
        }

        return new DiskCacheScanResult(DateTimeOffset.Now, drives, scans);
    }

    public DiskCategoryCleanupResult CleanCategory(
        DiskCleanupCategoryScan category, bool isAdministrator, CancellationToken cancellationToken)
    {
        if (category.RequiresAdmin && !isAdministrator)
        {
            return new DiskCategoryCleanupResult(category.Id, category.Title, DiskCleanupItemStatus.Refused,
                0, 0, 0, 0, "该分类需要管理员权限，请手动以管理员身份运行 WinKit。", []);
        }

        var spec = _categoryProvider().FirstOrDefault(s => s.Id == category.Id);
        if (spec is null)
        {
            return new DiskCategoryCleanupResult(category.Id, category.Title, DiskCleanupItemStatus.Refused,
                0, 0, 0, 0, "未识别的清理分类，已拒绝执行。", []);
        }

        if (spec.IsRecycleBin)
        {
            try
            {
                var (beforeBytes, beforeItems) = DiskNativeFs.QueryRecycleBin();
                if (beforeItems == 0 && beforeBytes == 0)
                {
                    return new DiskCategoryCleanupResult(category.Id, category.Title, DiskCleanupItemStatus.Skipped,
                        0, 0, 0, 0, "回收站已是空的。", []);
                }
                DiskNativeFs.EmptyRecycleBin();
                var (afterBytes, afterItems) = DiskNativeFs.QueryRecycleBin();
                var reclaimed = Math.Max(0, beforeBytes - afterBytes);
                var deleted = (int)Math.Clamp(beforeItems - afterItems, 0, int.MaxValue);
                return new DiskCategoryCleanupResult(category.Id, category.Title, DiskCleanupItemStatus.Cleaned,
                    reclaimed, deleted, 0, 0, "已清空 Windows 回收站。", []);
            }
            catch (Exception error) when (IsExpected(error))
            {
                return new DiskCategoryCleanupResult(category.Id, category.Title, DiskCleanupItemStatus.Failed,
                    0, 0, 1, 0, error.Message, [new("回收站", error.Message)]);
            }
        }

        long reclaimedBytes = 0;
        int deletedCount = 0;
        int failedCount = 0;
        int skippedReparse = 0;
        var issues = new List<DiskScanIssue>();

        foreach (var rawPath in spec.Locations.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (cancellationToken.IsCancellationRequested) break;
            string normalized;
            try
            {
                normalized = DiskNativeFs.NormalizeLocalPath(rawPath);
                DiskNativeFs.EnsureSafeDirectoryChain(normalized, allowMissingLeaf: true);
                if (!DiskNativeFs.TryGetAttributes(normalized, out var attrs, out _)) continue;
                if ((attrs & DiskNativeFs.FileAttributeDirectory) == 0) continue;
            }
            catch (Exception error) when (IsExpected(error))
            {
                failedCount++;
                AddIssue(issues, rawPath, Explain(error), MaxIssuesPerCategory);
                continue;
            }

            CleanDirectoryContents(normalized, depth: 0, spec.FileFilter, removeSelfIfEmpty: false,
                ref reclaimedBytes, ref deletedCount, ref failedCount, ref skippedReparse, issues, cancellationToken);
        }

        var status = cancellationToken.IsCancellationRequested
            ? DiskCleanupItemStatus.Skipped
            : deletedCount == 0 && failedCount > 0
                ? DiskCleanupItemStatus.Failed
                : deletedCount == 0 && failedCount == 0
                    ? DiskCleanupItemStatus.Skipped
                    : DiskCleanupItemStatus.Cleaned;

        var message = cancellationToken.IsCancellationRequested
            ? $"已取消：取消前清理 {deletedCount:N0} 项。"
            : status == DiskCleanupItemStatus.Skipped
                ? "没有可清理的普通缓存文件。"
                : failedCount > 0
                    ? $"已清理 {deletedCount:N0} 项，另有 {failedCount:N0} 项因占用、只读或权限不足而跳过。"
                    : $"已清理 {deletedCount:N0} 项。";

        return new DiskCategoryCleanupResult(
            category.Id, category.Title, status, reclaimedBytes, deletedCount, failedCount, skippedReparse, message, issues);
    }

    public SpaceAnalysisResult AnalyzeSpace(
        string rootPath, IProgress<SpaceAnalysisProgress>? progress, CancellationToken cancellationToken)
    {
        var canonical = DiskNativeFs.NormalizeLocalPath(rootPath);
        DiskNativeFs.EnsureSafeDirectoryChain(canonical);

        long totalBytes = 0;
        int dirCount = 0;
        int fileCount = 0;
        int skippedReparse = 0;
        var issues = new List<DiskScanIssue>();
        var subfolderTotals = new List<(string Path, string Name, long Bytes, int Files)>();
        var largeFilesHeap = new PriorityQueue<LargeFileCandidate, long>();
        long rootDirectBytes = 0;
        int rootDirectFiles = 0;
        var lastReportTicks = Environment.TickCount64;

        void MaybeReport(string currentDir, bool force = false)
        {
            var now = Environment.TickCount64;
            if (!force && now - lastReportTicks < 90) return;
            lastReportTicks = now;
            try { progress?.Report(new SpaceAnalysisProgress(dirCount, fileCount, totalBytes, currentDir)); }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            { AddIssue(issues, currentDir, "进度通知失败：" + error.Message, MaxIssuesPerAnalysis); }
        }

        void ConsiderLargeFile(string fullPath, string name, string parentDir, long size, DateTime writeTime)
        {
            if (size <= 0) return;
            if (largeFilesHeap.Count < TopLargeFilesLimit)
            {
                largeFilesHeap.Enqueue(new LargeFileCandidate(fullPath, name, parentDir, size, writeTime), size);
            }
            else if (largeFilesHeap.TryPeek(out _, out var smallest) && size > smallest)
            {
                largeFilesHeap.DequeueEnqueue(new LargeFileCandidate(fullPath, name, parentDir, size, writeTime), size);
            }
        }

        void VisitSubtree(string directory, int depth, ref long bucketBytes, ref int bucketFiles)
        {
            if (cancellationToken.IsCancellationRequested) return;
            dirCount++;
            MaybeReport(directory);

            if (depth >= DiskNativeFs.MaxDepth)
            {
                AddIssue(issues, directory, "超过安全目录深度限制（256 层），未继续展开。", MaxIssuesPerAnalysis);
                return;
            }

            try
            {
                foreach (var entry in DiskNativeFs.EnumerateDirectory(directory))
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    if (entry.IsReparsePoint) { skippedReparse++; continue; }

                    var childPath = DiskNativeFs.Combine(directory, entry.Name);
                    if (childPath.Length > DiskNativeFs.MaxPathLength)
                    {
                        AddIssue(issues, childPath, "路径超过安全长度限制，已跳过。", MaxIssuesPerAnalysis);
                        continue;
                    }

                    if (entry.IsDirectory)
                    {
                        VisitSubtree(childPath, depth + 1, ref bucketBytes, ref bucketFiles);
                    }
                    else
                    {
                        fileCount++;
                        totalBytes += entry.SizeBytes;
                        bucketBytes += entry.SizeBytes;
                        bucketFiles++;
                        ConsiderLargeFile(childPath, entry.Name, directory, entry.SizeBytes, entry.LastWriteTimeUtc);
                    }
                }
            }
            catch (Exception error) when (IsExpected(error))
            {
                AddIssue(issues, directory, Explain(error), MaxIssuesPerAnalysis);
            }
        }

        dirCount++;
        MaybeReport(canonical, force: true);
        try
        {
            foreach (var entry in DiskNativeFs.EnumerateDirectory(canonical))
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (entry.IsReparsePoint) { skippedReparse++; continue; }

                var childPath = DiskNativeFs.Combine(canonical, entry.Name);
                if (childPath.Length > DiskNativeFs.MaxPathLength)
                {
                    AddIssue(issues, childPath, "路径超过安全长度限制，已跳过。", MaxIssuesPerAnalysis);
                    continue;
                }

                if (entry.IsDirectory)
                {
                    long subBytes = 0;
                    int subFiles = 0;
                    VisitSubtree(childPath, depth: 1, ref subBytes, ref subFiles);
                    subfolderTotals.Add((childPath, entry.Name, subBytes, subFiles));
                }
                else
                {
                    fileCount++;
                    totalBytes += entry.SizeBytes;
                    rootDirectBytes += entry.SizeBytes;
                    rootDirectFiles++;
                    ConsiderLargeFile(childPath, entry.Name, canonical, entry.SizeBytes, entry.LastWriteTimeUtc);
                }
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            AddIssue(issues, canonical, Explain(error), MaxIssuesPerAnalysis);
        }

        MaybeReport(canonical, force: true);

        var folders = subfolderTotals
            .OrderByDescending(f => f.Bytes)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new FolderSpaceEntry(
                f.Path, f.Name, f.Bytes, f.Files,
                totalBytes > 0 ? Math.Round(f.Bytes * 100.0 / totalBytes, 1) : 0))
            .ToList();

        if (rootDirectFiles > 0)
        {
            folders.Add(new FolderSpaceEntry(
                canonical, "（当前目录散落文件）", rootDirectBytes, rootDirectFiles,
                totalBytes > 0 ? Math.Round(rootDirectBytes * 100.0 / totalBytes, 1) : 0,
                IsVirtualFilesBucket: true));
            folders = folders.OrderByDescending(f => f.TotalBytes).ToList();
        }

        var topFiles = new List<LargeFileCandidate>(largeFilesHeap.Count);
        while (largeFilesHeap.Count > 0) topFiles.Add(largeFilesHeap.Dequeue());
        topFiles.Reverse();

        return new SpaceAnalysisResult(
            RootPath: canonical,
            CapturedAt: DateTimeOffset.Now,
            TotalBytes: totalBytes,
            DirectoryCount: dirCount,
            FileCount: fileCount,
            SkippedReparsePoints: skippedReparse,
            WasCancelled: cancellationToken.IsCancellationRequested,
            Subfolders: folders,
            LargeFiles: topFiles,
            Issues: issues);
    }

    public RecycleFileResult MoveFileToRecycleBin(string scannedRoot, LargeFileCandidate candidate)
    {
        try
        {
            var canonicalRoot = DiskNativeFs.NormalizeLocalPath(scannedRoot);
            var canonicalTarget = DiskNativeFs.NormalizeLocalPath(candidate.FullPath);
            if (!DiskNativeFs.IsPathInsideRoot(canonicalTarget, canonicalRoot))
                return new(candidate, RecycleFileStatus.Refused, "目标路径不在本次分析范围内，已拒绝。");

            var parentDir = Path.GetDirectoryName(canonicalTarget);
            if (string.IsNullOrWhiteSpace(parentDir))
                return new(candidate, RecycleFileStatus.Refused, "无法确认文件父目录，已拒绝。");

            DiskNativeFs.EnsureSafeDirectoryChain(canonicalRoot);
            DiskNativeFs.EnsureSafeDirectoryChain(parentDir);

            if (!DiskNativeFs.TryGetFileStat(canonicalTarget, out var attrs, out var size, out var writeTime, out var err))
            {
                return err is 2 or 3
                    ? new(candidate, RecycleFileStatus.AlreadyMissing, "文件已不存在。")
                    : new(candidate, RecycleFileStatus.Failed, $"无法核验文件状态（Windows 错误 {err}）。");
            }

            if ((attrs & DiskNativeFs.FileAttributeDirectory) != 0 || (attrs & DiskNativeFs.FileAttributeReparsePoint) != 0)
                return new(candidate, RecycleFileStatus.Refused, "目标已变为目录或重解析点，已拒绝处理。");
            if ((attrs & DiskNativeFs.FileAttributeReadOnly) != 0)
                return new(candidate, RecycleFileStatus.Failed, "文件为只读属性；WinKit 不会自动清除只读属性。");
            if (size != candidate.SizeBytes || writeTime != candidate.LastWriteTimeUtc)
                return new(candidate, RecycleFileStatus.Refused, "文件大小或修改时间与分析时不一致，请重新分析后再操作。");

            var (succeeded, message) = DiskNativeFs.MoveToRecycleBin(canonicalTarget);
            return new(candidate, succeeded ? RecycleFileStatus.MovedToRecycleBin : RecycleFileStatus.Failed, message);
        }
        catch (DiskSafetyException error)
        {
            return new(candidate, RecycleFileStatus.Refused, error.Message);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(candidate, RecycleFileStatus.Failed, Explain(error));
        }
    }

    private static void ScanDirectoryRecursive(
        string directory,
        int depth,
        Func<string, bool>? fileFilter,
        ref long totalBytes,
        ref int itemCount,
        ref int skippedReparse,
        List<DiskScanIssue> issues,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;
        if (depth >= DiskNativeFs.MaxDepth)
        {
            AddIssue(issues, directory, "超过安全目录深度限制（256 层），已跳过。", MaxIssuesPerCategory);
            return;
        }

        try
        {
            foreach (var entry in DiskNativeFs.EnumerateDirectory(directory))
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (entry.IsReparsePoint) { skippedReparse++; continue; }

                var childPath = DiskNativeFs.Combine(directory, entry.Name);
                if (childPath.Length > DiskNativeFs.MaxPathLength)
                {
                    AddIssue(issues, childPath, "路径超过安全长度限制，已跳过。", MaxIssuesPerCategory);
                    continue;
                }

                if (entry.IsDirectory)
                {
                    if (fileFilter is not null) continue; // Pattern-restricted folders (e.g. Explorer thumbcache) stay flat.
                    ScanDirectoryRecursive(childPath, depth + 1, null, ref totalBytes, ref itemCount, ref skippedReparse, issues, cancellationToken);
                }
                else
                {
                    if (fileFilter is not null && !fileFilter(entry.Name)) continue;
                    itemCount++;
                    totalBytes += entry.SizeBytes;
                }
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            AddIssue(issues, directory, Explain(error), MaxIssuesPerCategory);
        }
    }

    private static void CleanDirectoryContents(
        string directory,
        int depth,
        Func<string, bool>? fileFilter,
        bool removeSelfIfEmpty,
        ref long reclaimedBytes,
        ref int deletedCount,
        ref int failedCount,
        ref int skippedReparse,
        List<DiskScanIssue> issues,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;
        if (depth >= DiskNativeFs.MaxDepth)
        {
            AddIssue(issues, directory, "超过安全目录深度限制（256 层），已跳过。", MaxIssuesPerCategory);
            return;
        }

        try
        {
            foreach (var entry in DiskNativeFs.EnumerateDirectory(directory))
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (entry.IsReparsePoint) { skippedReparse++; continue; }

                var childPath = DiskNativeFs.Combine(directory, entry.Name);
                if (childPath.Length > DiskNativeFs.MaxPathLength)
                {
                    failedCount++;
                    AddIssue(issues, childPath, "路径超过安全长度限制，已跳过。", MaxIssuesPerCategory);
                    continue;
                }

                if (entry.IsDirectory)
                {
                    if (fileFilter is not null) continue;
                    // Re-verify attributes immediately before entering to guard against symlink race.
                    if (!DiskNativeFs.TryGetAttributes(childPath, out var childAttrs, out _)) continue;
                    if ((childAttrs & DiskNativeFs.FileAttributeReparsePoint) != 0) { skippedReparse++; continue; }
                    if ((childAttrs & DiskNativeFs.FileAttributeDirectory) == 0) continue;

                    CleanDirectoryContents(childPath, depth + 1, null, removeSelfIfEmpty: true,
                        ref reclaimedBytes, ref deletedCount, ref failedCount, ref skippedReparse, issues, cancellationToken);
                }
                else
                {
                    if (fileFilter is not null && !fileFilter(entry.Name)) continue;
                    if (!DiskNativeFs.TryGetAttributes(childPath, out var fileAttrs, out _)) continue;
                    if ((fileAttrs & DiskNativeFs.FileAttributeReparsePoint) != 0) { skippedReparse++; continue; }
                    if ((fileAttrs & DiskNativeFs.FileAttributeDirectory) != 0) continue;
                    if ((fileAttrs & DiskNativeFs.FileAttributeReadOnly) != 0)
                    {
                        failedCount++;
                        AddIssue(issues, childPath, "文件为只读属性，工具不会清除只读属性。", MaxIssuesPerCategory);
                        continue;
                    }

                    if (DiskNativeFs.TryDeleteOrdinaryFile(childPath, out var errorCode))
                    {
                        deletedCount++;
                        reclaimedBytes += entry.SizeBytes;
                    }
                    else if (errorCode is not 2 and not 3)
                    {
                        failedCount++;
                        AddIssue(issues, childPath, $"删除失败，可能正被其他程序占用或权限不足（Windows 错误 {errorCode}）。", MaxIssuesPerCategory);
                    }
                }
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            failedCount++;
            AddIssue(issues, directory, Explain(error), MaxIssuesPerCategory);
        }

        if (removeSelfIfEmpty && !cancellationToken.IsCancellationRequested)
        {
            if (DiskNativeFs.TryGetAttributes(directory, out var dirAttrs, out _)
                && (dirAttrs & DiskNativeFs.FileAttributeReparsePoint) == 0)
            {
                DiskNativeFs.TryRemoveEmptyDirectory(directory);
            }
        }
    }

    private static IReadOnlyList<CategorySpec> BuildDefaultCategories()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var userTemp = Path.GetTempPath().TrimEnd('\\');

        var explorerDir = Path.Combine(localAppData, "Microsoft", "Windows", "Explorer");
        var crashDirs = new[]
        {
            Path.Combine(localAppData, "CrashDumps"),
            Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive"),
            Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue"),
            Path.Combine(localAppData, "Microsoft", "Windows", "WER", "Temp")
        };
        var devDirs = new[]
        {
            Path.Combine(localAppData, "NuGet", "v3-cache"),
            Path.Combine(localAppData, "NuGet", "plugins-cache"),
            Path.Combine(localAppData, "npm-cache"),
            Path.Combine(roamingAppData, "npm-cache"),
            Path.Combine(localAppData, "pip", "Cache")
        };

        return
        [
            new CategorySpec(
                DiskCleanupCategoryId.UserTemp,
                "用户临时文件",
                "系统与常规",
                "当前用户的 %TEMP% 临时目录内容。",
                "正在被程序占用的临时文件会自动跳过；清理不经过回收站。",
                RequiresAdmin: false,
                IsRecycleBin: false,
                Locations: [userTemp]),
            new CategorySpec(
                DiskCleanupCategoryId.ThumbnailCache,
                "缩略图与图标缓存",
                "系统与常规",
                "资源管理器生成的 thumbcache_*.db 与 iconcache_*.db 缓存文件。",
                "清理后 Windows 会按需重建缩略图，正在锁定的缓存文件会自动跳过。",
                RequiresAdmin: false,
                IsRecycleBin: false,
                Locations: [explorerDir],
                FileFilter: static name =>
                    (name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase))
                    && name.EndsWith(".db", StringComparison.OrdinalIgnoreCase)),
            new CategorySpec(
                DiskCleanupCategoryId.CrashAndWer,
                "崩溃转储与错误报告",
                "系统与常规",
                "本地应用程序崩溃转储（CrashDumps）与 Windows 错误报告归档（WER）。",
                "仅清理诊断报告，不影响已安装程序和个人文档。",
                RequiresAdmin: false,
                IsRecycleBin: false,
                Locations: crashDirs),
            new CategorySpec(
                DiskCleanupCategoryId.DevCaches,
                "常见开发工具缓存",
                "开发缓存",
                "NuGet（v3-cache / plugins-cache）、npm-cache 与 pip 缓存目录。",
                "不影响项目源码与依赖锁定；下次还原或安装包时会重新下载。",
                RequiresAdmin: false,
                IsRecycleBin: false,
                Locations: devDirs),
            new CategorySpec(
                DiskCleanupCategoryId.RecycleBin,
                "系统回收站",
                "系统与常规",
                "所有本地磁盘的 Windows 回收站文件。",
                "清空回收站不可撤销，请确认里面没有需要恢复的文件。",
                RequiresAdmin: false,
                IsRecycleBin: true,
                Locations: ["Windows 回收站"]),
            new CategorySpec(
                DiskCleanupCategoryId.SystemTemp,
                "Windows 系统临时目录",
                "管理员清理",
                "系统级 C:\\Windows\\Temp 目录内的临时文件。",
                "需要管理员权限；被系统服务占用的文件会自动跳过。",
                RequiresAdmin: true,
                IsRecycleBin: false,
                Locations: [Path.Combine(windowsDir, "Temp")]),
            new CategorySpec(
                DiskCleanupCategoryId.WindowsUpdateCache,
                "Windows 更新下载缓存",
                "管理员清理",
                "C:\\Windows\\SoftwareDistribution\\Download 中的已下载更新包缓存。",
                "需要管理员权限；不会强制停止更新服务，正在使用的更新文件会自动跳过。",
                RequiresAdmin: true,
                IsRecycleBin: false,
                Locations: [Path.Combine(windowsDir, "SoftwareDistribution", "Download")])
        ];
    }

    private static void AddIssue(List<DiskScanIssue> issues, string path, string message, int limit)
    {
        if (issues.Count < limit) issues.Add(new DiskScanIssue(path, message));
    }

    private static bool IsExpected(Exception error) => error is DiskSafetyException or Win32Exception
        or UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException;

    private static string Explain(Exception error) => error is Win32Exception native
        ? $"{native.Message}（Windows 错误 {native.NativeErrorCode}）" : error.Message;
}
