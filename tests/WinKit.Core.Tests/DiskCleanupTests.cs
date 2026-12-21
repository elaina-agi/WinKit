using System.Runtime.Versioning;
using WinKit.Core.DiskCleanup;

namespace WinKit.Core.Tests;

[SupportedOSPlatform("windows")]
internal static class DiskCleanupTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> GetTests() =>
    [
        ("DiskCleanup: path validator rejects untrusted, relative, device and reserved names", PathValidation),
        ("DiskCleanup: cache scan and clean remove ordinary cache files while preserving roots, read-only and junctions", RealCacheScanAndClean),
        ("DiskCleanup: thumbnail pattern filter touches only matching cache db files", ThumbnailPatternFilter),
        ("DiskCleanup: admin-only categories are refused without elevation and allowed when elevated", AdminCategoryPolicy),
        ("DiskCleanup: space analysis computes exact subfolder totals, top large files and skips junctions", RealSpaceAnalysisAndJunctions),
        ("DiskCleanup: space analysis refuses forged, out-of-root, stale and modified candidates", RecycleAuthorizationAndGuards),
        ("DiskCleanup: overlong path fails closed on recycle move without downgrading to permanent delete", OverlongRecycleFailClosed),
        ("DiskCleanup: live Windows drive list and recycle bin query succeed read-only", LiveDrivesAndRecycleQuery),
    ];

    private static Task PathValidation()
    {
        Assert(DiskNativeFs.NormalizeLocalPath("c:") == @"C:\", "Drive shorthand should normalize to root.");
        Assert(DiskNativeFs.NormalizeLocalPath(@"d:\foo\bar\") == @"D:\foo\bar", "Trailing slash should trim.");

        var bad = new[]
        {
            "", "relative\\path", @"\\server\share", @"\\?\C:\Temp", @"\\.\C:", @"\??\C:\",
            "C:/forward", @"C:\foo\..\bar", @"C:\foo\.", @"C:\foo\\bar", @"C:\foo ", @"C:\foo.",
            @"C:\Temp\nul", @"C:\Temp\CON"
        };
        foreach (var input in bad)
        {
            var threw = false;
            try { _ = DiskNativeFs.NormalizeLocalPath(input); }
            catch (DiskSafetyException) { threw = true; }
            Assert(threw, $"Unsafe input was accepted: {input}");
        }
        return Task.CompletedTask;
    }

    private static async Task RealCacheScanAndClean()
    {
        using var fixture = new DiskFixture();
        var cacheRoot = fixture.Dir("cache-temp");
        var nested = fixture.Dir("cache-temp", "sub", "deep");
        var normalA = fixture.WriteBytes(cacheRoot, "a.tmp", 4096);
        var normalB = fixture.WriteBytes(nested, "b.log", 8192);
        var readOnly = fixture.WriteBytes(cacheRoot, "locked.ro", 2048);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        var outside = fixture.Dir("outside-data");
        var outsideFile = fixture.WriteBytes(outside, "precious.txt", 16384);
        var junction = Path.Combine(cacheRoot, "escape-link");
        TestNative.Junction(junction, outside);

        try
        {
            var backend = new WindowsDiskCleanupBackend(() =>
            [
                new WindowsDiskCleanupBackend.CategorySpec(
                    DiskCleanupCategoryId.UserTemp, "测试临时目录", "系统与常规",
                    "owned temp fixture", "test", RequiresAdmin: false, IsRecycleBin: false,
                    Locations: [cacheRoot])
            ]);
            var service = new DiskCleanupService(backend);

            var scan = await service.ScanCachesAsync();
            Assert(scan.Categories.Count == 1, "Expected 1 cache category.");
            var cat = scan.Categories[0];
            Assert(cat.ItemCount == 3, $"Expected 3 ordinary files (excluding junction target), got {cat.ItemCount}.");
            Assert(cat.TotalBytes == 4096 + 8192 + 2048, $"Unexpected scanned bytes: {cat.TotalBytes}.");
            Assert(cat.SkippedReparsePoints == 1, $"Expected 1 skipped junction, got {cat.SkippedReparsePoints}.");

            var cleaned = await service.CleanCategoriesAsync([DiskCleanupCategoryId.UserTemp], isAdministrator: false);
            Assert(cleaned.Count == 1, "Expected 1 cleanup result.");
            var res = cleaned[0];
            Assert(res.Status == DiskCleanupItemStatus.Cleaned, $"Expected Cleaned, got {res.Status}: {res.Message}");
            Assert(res.DeletedCount == 2 && res.FailedCount == 1, $"Expected 2 deleted and 1 read-only failed, got {res.DeletedCount}/{res.FailedCount}.");
            Assert(res.ReclaimedBytes == 4096 + 8192, $"Unexpected reclaimed bytes: {res.ReclaimedBytes}.");
            Assert(res.SkippedReparsePoints == 1, "Junction should remain skipped during clean.");

            Assert(Directory.Exists(cacheRoot), "Category root directory itself must never be deleted.");
            Assert(!File.Exists(normalA) && !File.Exists(normalB), "Ordinary cache files should be deleted.");
            Assert(!Directory.Exists(nested), "Empty nested cache directories should be removed.");
            Assert(File.Exists(readOnly), "Read-only file must be preserved.");
            Assert(File.Exists(outsideFile), "Junction target outside cache must never be touched.");
        }
        finally
        {
            if (File.Exists(readOnly)) File.SetAttributes(readOnly, FileAttributes.Normal);
        }
    }

    private static async Task ThumbnailPatternFilter()
    {
        using var fixture = new DiskFixture();
        var explorer = fixture.Dir("explorer");
        var thumb = fixture.WriteBytes(explorer, "thumbcache_256.db", 5000);
        var icon = fixture.WriteBytes(explorer, "iconcache_32.db", 3000);
        var keepOther = fixture.WriteBytes(explorer, "custom_settings.dat", 9000);
        var nested = fixture.Dir("explorer", "sub");
        var keepNested = fixture.WriteBytes(nested, "thumbcache_96.db", 4000);

        var backend = new WindowsDiskCleanupBackend(() =>
        [
            new WindowsDiskCleanupBackend.CategorySpec(
                DiskCleanupCategoryId.ThumbnailCache, "缩略图测试", "系统与常规",
                "desc", "impact", RequiresAdmin: false, IsRecycleBin: false,
                Locations: [explorer],
                FileFilter: static name =>
                    (name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase))
                    && name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        ]);
        var service = new DiskCleanupService(backend);
        var scan = await service.ScanCachesAsync();
        Assert(scan.Categories[0].ItemCount == 2 && scan.Categories[0].TotalBytes == 8000,
            $"Filter scan mismatch: {scan.Categories[0].ItemCount} items, {scan.Categories[0].TotalBytes} bytes.");

        var cleaned = await service.CleanCategoriesAsync([DiskCleanupCategoryId.ThumbnailCache], isAdministrator: false);
        Assert(cleaned[0].DeletedCount == 2, "Expected exactly 2 matching cache db files deleted.");
        Assert(!File.Exists(thumb) && !File.Exists(icon), "Matching db files should be removed.");
        Assert(File.Exists(keepOther) && File.Exists(keepNested), "Non-matching or nested files must be preserved.");
    }

    private static async Task AdminCategoryPolicy()
    {
        var adminCat = new DiskCleanupCategoryScan(
            DiskCleanupCategoryId.WindowsUpdateCache, "Windows 更新缓存", "管理员清理",
            "desc", "impact", RequiresAdmin: true, IsRecycleBin: false,
            [@"C:\Windows\SoftwareDistribution\Download"], 1_000_000, 10, 0, []);
        var backend = new FakeDiskBackend([adminCat]);
        var service = new DiskCleanupService(backend);

        var noScan = await service.CleanCategoriesAsync([DiskCleanupCategoryId.WindowsUpdateCache], isAdministrator: true);
        Assert(noScan[0].Status == DiskCleanupItemStatus.Refused, "Cleaning before scan must be refused.");

        await service.ScanCachesAsync();
        var nonAdmin = await service.CleanCategoriesAsync([DiskCleanupCategoryId.WindowsUpdateCache], isAdministrator: false);
        Assert(nonAdmin[0].Status == DiskCleanupItemStatus.Refused && backend.CleanCalls.Count == 0,
            "Admin category must be refused when not elevated.");

        var elevated = await service.CleanCategoriesAsync([DiskCleanupCategoryId.WindowsUpdateCache], isAdministrator: true);
        Assert(elevated[0].Status == DiskCleanupItemStatus.Cleaned && backend.CleanCalls.Count == 1,
            "Admin category should run when elevated.");
    }

    private static async Task RealSpaceAnalysisAndJunctions()
    {
        using var fixture = new DiskFixture();
        var root = fixture.Dir("space-root");
        var bigDir = fixture.Dir("space-root", "videos");
        var smallDir = fixture.Dir("space-root", "docs");
        var huge = fixture.WriteBytes(bigDir, "movie.bin", 300_000);
        var medium = fixture.WriteBytes(bigDir, "clip.bin", 100_000);
        var tiny = fixture.WriteBytes(smallDir, "note.txt", 25_000);
        var rootLoose = fixture.WriteBytes(root, "loose.iso", 75_000);

        var outside = fixture.Dir("outside-huge");
        fixture.WriteBytes(outside, "giant.bin", 900_000);
        var junction = Path.Combine(root, "linked-outside");
        TestNative.Junction(junction, outside);

        var service = DiskCleanupService.CreateForWindows();
        var analysis = await service.AnalyzeSpaceAsync(root);
        Assert(!analysis.WasCancelled && analysis.Issues.Count == 0, "Expected clean analysis.");
        Assert(analysis.TotalBytes == 500_000, $"Expected 500,000 bytes (excluding junction), got {analysis.TotalBytes}.");
        Assert(analysis.FileCount == 4, $"Expected 4 files, got {analysis.FileCount}.");
        Assert(analysis.SkippedReparsePoints == 1, $"Expected 1 skipped junction, got {analysis.SkippedReparsePoints}.");

        Assert(analysis.Subfolders.Count == 3, $"Expected 3 buckets (videos, loose, docs), got {analysis.Subfolders.Count}.");
        Assert(analysis.Subfolders[0].Name == "videos" && analysis.Subfolders[0].TotalBytes == 400_000 && analysis.Subfolders[0].SharePercent == 80.0,
            "Top subfolder size/percentage mismatch.");
        Assert(analysis.Subfolders[1].IsVirtualFilesBucket && analysis.Subfolders[1].TotalBytes == 75_000,
            "Loose root files bucket mismatch.");
        Assert(analysis.Subfolders[2].Name == "docs" && analysis.Subfolders[2].TotalBytes == 25_000,
            "Small subfolder mismatch.");

        Assert(analysis.LargeFiles.Count == 4, "Expected all 4 non-zero files ordered descending.");
        Assert(analysis.LargeFiles[0].FullPath == huge && analysis.LargeFiles[1].FullPath == medium
            && analysis.LargeFiles[2].FullPath == rootLoose && analysis.LargeFiles[3].FullPath == tiny,
            "Large files ordering mismatch.");

        // Pre-cancelled analysis must return partial/cancelled cleanly without throwing.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await service.AnalyzeSpaceAsync(root, cancellationToken: cts.Token);
        Assert(cancelled.WasCancelled && cancelled.FileCount == 0, "Cancelled analysis mismatch.");
    }

    private static async Task RecycleAuthorizationAndGuards()
    {
        using var fixture = new DiskFixture();
        var root = fixture.Dir("recycle-guard");
        var outside = fixture.Dir("recycle-outside");
        var fileA = fixture.WriteBytes(root, "big.bin", 64_000);
        var outsideFile = fixture.WriteBytes(outside, "other.bin", 64_000);

        var service = DiskCleanupService.CreateForWindows();
        var analysis = await service.AnalyzeSpaceAsync(root);
        Assert(analysis.LargeFiles.Count == 1, "Expected 1 analyzed file.");
        var candidate = analysis.LargeFiles[0];

        // Forged / out-of-root candidates must be refused before reaching Shell.
        var forged = await service.MoveLargeFilesToRecycleBinAsync(root,
        [
            candidate with { FullPath = outsideFile },
            candidate with { SizeBytes = 999 },
            candidate with { FullPath = Path.Combine(root, "does-not-exist.bin") }
        ]);
        Assert(forged.All(r => r.Status == RecycleFileStatus.Refused), "Forged candidates must be refused.");
        Assert(File.Exists(fileA) && File.Exists(outsideFile), "Refused calls must not modify disk.");

        // Modify the file after analysis -> backend must refuse due to size/mtime mismatch.
        File.WriteAllBytes(fileA, new byte[128_000]);
        var modified = await service.MoveLargeFilesToRecycleBinAsync(root, [candidate]);
        Assert(modified.Count == 1 && modified[0].Status == RecycleFileStatus.Refused,
            $"Modified file must be refused, got {modified[0].Status}: {modified[0].Message}");
        Assert(File.Exists(fileA), "Modified file must not be recycled.");

        // Read-only file must fail without clearing attributes.
        var fresh = await service.AnalyzeSpaceAsync(root);
        File.SetAttributes(fileA, FileAttributes.ReadOnly);
        try
        {
            var ro = await service.MoveLargeFilesToRecycleBinAsync(root, [fresh.LargeFiles[0]]);
            Assert(ro.Count == 1 && ro[0].Status == RecycleFileStatus.Failed,
                $"Read-only file should fail without stripping attributes, got {ro[0].Status}.");
            Assert(File.Exists(fileA), "Read-only file must remain untouched.");
        }
        finally
        {
            File.SetAttributes(fileA, FileAttributes.Normal);
        }
    }

    private static Task OverlongRecycleFailClosed()
    {
        var longPath = @"C:\" + new string('a', 260) + ".bin";
        var (ok, message) = DiskNativeFs.MoveToRecycleBin(longPath);
        Assert(!ok && message.Contains("已拒绝降级为永久删除", StringComparison.Ordinal),
            $"Expected fail-closed overlong recycle refusal, got ok={ok}, msg={message}");
        return Task.CompletedTask;
    }

    private static async Task LiveDrivesAndRecycleQuery()
    {
        var service = DiskCleanupService.CreateForWindows();
        var drives = await service.GetDrivesAsync();
        Assert(drives.Count >= 1 && drives.All(d => d.TotalBytes > 0 && d.FreeBytes >= 0 && d.UsedPercent is >= 0 and <= 100),
            "Live fixed drive enumeration failed.");
        var (bytes, items) = DiskNativeFs.QueryRecycleBin();
        Assert(bytes >= 0 && items >= 0, "Recycle bin query returned negative counts.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class DiskFixture : IDisposable
    {
        public string Root { get; }
        public DiskFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "WinKit-disk-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Dir(params string[] parts)
        {
            var path = Path.Combine([Root, .. parts]);
            Directory.CreateDirectory(path);
            return path;
        }

        public string WriteBytes(string dir, string name, int length)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllBytes(path, new byte[length]);
            return path;
        }

        public void Dispose()
        {
            TestNative.CleanTree(Root);
        }
    }

    private sealed class FakeDiskBackend(IReadOnlyList<DiskCleanupCategoryScan> categories) : IDiskCleanupBackend
    {
        public List<DiskCleanupCategoryId> CleanCalls { get; } = [];
        public IReadOnlyList<DriveSpaceInfo> GetDrives() => [new(@"C:\", "System", 500_000_000_000, 100_000_000_000)];
        public DiskCacheScanResult ScanCaches(CancellationToken cancellationToken) => new(DateTimeOffset.Now, GetDrives(), categories);
        public DiskCategoryCleanupResult CleanCategory(DiskCleanupCategoryScan category, bool isAdministrator, CancellationToken cancellationToken)
        {
            CleanCalls.Add(category.Id);
            return new(category.Id, category.Title, DiskCleanupItemStatus.Cleaned, category.TotalBytes, category.ItemCount, 0, 0, "ok", []);
        }
        public SpaceAnalysisResult AnalyzeSpace(string rootPath, IProgress<SpaceAnalysisProgress>? progress, CancellationToken cancellationToken) =>
            new(rootPath, DateTimeOffset.Now, 0, 1, 0, 0, false, [], [], []);
        public RecycleFileResult MoveFileToRecycleBin(string scannedRoot, LargeFileCandidate candidate) =>
            new(candidate, RecycleFileStatus.MovedToRecycleBin, "ok");
    }
}
