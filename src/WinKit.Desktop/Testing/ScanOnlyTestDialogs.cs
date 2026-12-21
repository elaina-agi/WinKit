using WinKit.Core.NulCleanup;
using WinKit.Desktop.Services;

namespace WinKit.Desktop.Testing;

// Smoke mode never confirms file deletion or registry changes.
internal sealed class ScanOnlyTestDialogs : IDesktopDialogs
{
    public string? BrowseFolder(string currentPath) => null;
    public bool ConfirmPermanentDelete(int count, string rootPath) => false;
    public bool ConfirmRegistryChange(string title, string message) => false;
    public bool ConfirmAction(string title, string message) => false;
    public void ShowMessage(string title, string message) { }
    public void ShowTextReport(string title, string text) { }
    public void ShowScanIssues(IReadOnlyList<ScanIssue> issues, int skippedReparsePoints, bool cancelled) { }
    public bool CopyText(string text) => false;
    public void OpenDirectory(string directory) { }
}
