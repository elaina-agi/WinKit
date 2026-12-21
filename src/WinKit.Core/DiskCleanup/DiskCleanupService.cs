namespace WinKit.Core.DiskCleanup;

/// <summary>
/// Serialized, fail-closed disk cache cleanup and space analysis service.
/// Cache cleanups and Recycle Bin moves are only authorized against the latest scan/analysis snapshot.
/// </summary>
public sealed class DiskCleanupService(IDiskCleanupBackend backend)
{
    private readonly IDiskCleanupBackend _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private IReadOnlyDictionary<DiskCleanupCategoryId, DiskCleanupCategoryScan>? _latestCacheScan;
    private AnalysisSnapshot? _latestAnalysis;

    private sealed record AnalysisSnapshot(string RootPath, IReadOnlyDictionary<string, LargeFileCandidate> FilesByPath);

    public static DiskCleanupService CreateForWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("磁盘空间清理工具仅支持 Windows。");
        return new DiskCleanupService(new WindowsDiskCleanupBackend());
    }

    public async Task<IReadOnlyList<DriveSpaceInfo>> GetDrivesAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(_backend.GetDrives, cancellationToken).ConfigureAwait(false); }
        finally { _operationGate.Release(); }
    }

    public async Task<DiskCacheScanResult> ScanCachesAsync(CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = _backend.ScanCaches(cancellationToken);
                _latestCacheScan = result.Categories.ToDictionary(c => c.Id);
                return result;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    public async Task<IReadOnlyList<DiskCategoryCleanupResult>> CleanCategoriesAsync(
        IReadOnlyList<DiskCleanupCategoryId> categoryIds,
        bool isAdministrator,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        var requested = categoryIds.Distinct().ToArray();
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var snapshot = _latestCacheScan;
                var results = new List<DiskCategoryCleanupResult>(requested.Length);
                foreach (var id in requested)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        var title = snapshot is not null && snapshot.TryGetValue(id, out var c) ? c.Title : id.ToString();
                        results.Add(new DiskCategoryCleanupResult(id, title, DiskCleanupItemStatus.Refused,
                            0, 0, 0, 0, "操作已取消，未执行清理。", []));
                        continue;
                    }

                    if (snapshot is null || !snapshot.TryGetValue(id, out var category))
                    {
                        results.Add(new DiskCategoryCleanupResult(id, id.ToString(), DiskCleanupItemStatus.Refused,
                            0, 0, 0, 0, "没有该分类的有效扫描记录，请先扫描。", []));
                        continue;
                    }

                    if (category.RequiresAdmin && !isAdministrator)
                    {
                        results.Add(new DiskCategoryCleanupResult(id, category.Title, DiskCleanupItemStatus.Refused,
                            0, 0, 0, 0, "该分类需要管理员权限，请手动以管理员身份运行 WinKit。", []));
                        continue;
                    }

                    try
                    {
                        results.Add(_backend.CleanCategory(category, isAdministrator, cancellationToken));
                    }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                    {
                        results.Add(new DiskCategoryCleanupResult(id, category.Title, DiskCleanupItemStatus.Failed,
                            0, 0, 1, 0, error.Message, [new(category.Title, error.Message)]));
                    }
                }
                return (IReadOnlyList<DiskCategoryCleanupResult>)results.AsReadOnly();
            }).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    public async Task<SpaceAnalysisResult> AnalyzeSpaceAsync(
        string rootPath,
        IProgress<SpaceAnalysisProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                _latestAnalysis = null;
                if (cancellationToken.IsCancellationRequested)
                {
                    return new SpaceAnalysisResult(rootPath ?? string.Empty, DateTimeOffset.Now,
                        0, 0, 0, 0, true, [], [], []);
                }

                try
                {
                    var result = _backend.AnalyzeSpace(rootPath, progress, cancellationToken);
                    _latestAnalysis = new AnalysisSnapshot(
                        result.RootPath,
                        result.LargeFiles.ToDictionary(f => f.FullPath, StringComparer.OrdinalIgnoreCase));
                    return result;
                }
                catch (Exception error) when (error is DiskSafetyException or UnauthorizedAccessException or IOException or ArgumentException or System.ComponentModel.Win32Exception)
                {
                    return new SpaceAnalysisResult(rootPath ?? string.Empty, DateTimeOffset.Now,
                        0, 0, 0, 0, cancellationToken.IsCancellationRequested, [], [],
                        [new DiskScanIssue(rootPath ?? string.Empty, error.Message)]);
                }
            }).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }

    public async Task<IReadOnlyList<RecycleFileResult>> MoveLargeFilesToRecycleBinAsync(
        string scannedRoot,
        IReadOnlyList<LargeFileCandidate> selected,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var items = selected.ToArray();
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var snapshot = _latestAnalysis;
                if (snapshot is null || !string.Equals(snapshot.RootPath, scannedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return (IReadOnlyList<RecycleFileResult>)items
                        .Select(file => new RecycleFileResult(file, RecycleFileStatus.Refused, "没有该目录的有效空间分析记录，请重新分析。"))
                        .ToArray();
                }

                var results = new List<RecycleFileResult>(items.Length);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var candidate in items)
                {
                    if (!seen.Add(candidate.FullPath)) continue;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        results.Add(new RecycleFileResult(candidate, RecycleFileStatus.Refused, "操作已取消，未移动该文件。"));
                        continue;
                    }

                    if (!snapshot.FilesByPath.TryGetValue(candidate.FullPath, out var verified) || verified != candidate)
                    {
                        results.Add(new RecycleFileResult(candidate, RecycleFileStatus.Refused, "目标不是最新空间分析产生的原始文件项，已拒绝。"));
                        continue;
                    }

                    try
                    {
                        results.Add(_backend.MoveFileToRecycleBin(snapshot.RootPath, verified));
                    }
                    catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                    {
                        results.Add(new RecycleFileResult(verified, RecycleFileStatus.Failed, error.Message));
                    }
                }
                return results.AsReadOnly();
            }).ConfigureAwait(false);
        }
        finally { _operationGate.Release(); }
    }
}
