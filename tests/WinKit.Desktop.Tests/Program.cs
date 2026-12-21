using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace WinKit.Desktop.Tests;

internal static class Program
{
    private static string _fixture = "";
    private static Process? _app;
    private static AutomationElement? _window;
    private static int _assertions;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: WinKit.Desktop.Tests <absolute WinKit.exe>");
            return 2;
        }

        _fixture = Path.Combine(Path.GetTempPath(), "WinKit-Desktop-Test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = Path.Combine(_fixture, "待检查项目");
            var nested = Path.Combine(folder, "子目录");
            Directory.CreateDirectory(nested);
            Directory.CreateDirectory(Extended(Path.Combine(folder, "nul")));
            var first = Path.Combine(nested, "nul");
            var secondFolder = Path.Combine(folder, "another");
            Directory.CreateDirectory(secondFolder);
            var second = Path.Combine(secondFolder, "NUL");
            CreateNativeFile(first);
            if (!CreateHardLinkW(Extended(second), Extended(first), IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not create hard-link UI fixture.");
            File.WriteAllText(Path.Combine(folder, "null"), "keep null");
            File.WriteAllText(Extended(Path.Combine(folder, "nul.txt")), "keep nul.txt");
            File.WriteAllText(Path.Combine(folder, "normal.txt"), "keep normal");

            var dataDirectory = Path.Combine(_fixture, "app-data");
            Directory.CreateDirectory(dataDirectory);
            // Previous versions had no theme field; upgrading must keep existing settings usable.
            File.WriteAllText(Path.Combine(dataDirectory, "settings.json"), "{\"RememberLastFolder\":true,\"LastFolder\":\"\"}");
            var start = new ProcessStartInfo(Path.GetFullPath(args[0])) { UseShellExecute = false };
            start.ArgumentList.Add("--test-data-directory");
            start.ArgumentList.Add(Path.Combine(_fixture, "app-data"));
            _app = Process.Start(start) ?? throw new Exception("Could not start app.");
            _window = WaitForWindow(_app.Id, "WinKit", TimeSpan.FromSeconds(40));
            Console.WriteLine("App window found.");
            var expectedVersion = FileVersionInfo.GetVersionInfo(Path.GetFullPath(args[0])).ProductVersion?.Split('+')[0];
            Assert(!string.IsNullOrWhiteSpace(expectedVersion) && Control("AppFooterVersion").Current.Name.Contains("v" + expectedVersion, StringComparison.Ordinal),
                "Sidebar footer version matches executable assembly version");
            Assert(Control("ToggleTheme").Current.Name == "切换夜间", "First launch defaults to light");
            Invoke("ToggleTheme");
            WaitUntil(() => Control("ToggleTheme").Current.Name == "切换浅色", "header switches to dark immediately");
            Invoke("NavSettings");
            Assert(((TogglePattern)Control("DarkTheme").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On, "Settings reflect header dark-theme selection");
            ((TogglePattern)Control("DarkTheme").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            WaitUntil(() => Control("ToggleTheme").Current.Name == "切换夜间", "settings switch updates header");
            Invoke("ToggleTheme");
            WaitUntil(() => ((TogglePattern)Control("DarkTheme").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On, "header and settings stay synchronized");
            Invoke("NavNulCleanup");

            SetText("FolderPath", Path.Combine(_fixture, "does-not-exist"));
            Invoke("Scan");
            WaitUntil(() => Control("Scan").Current.IsEnabled, "invalid-path scan completes without crashing");
            Assert(!Control("DeleteSelected").Current.IsEnabled, "Invalid path cannot enable deletion");
            Assert(GetToggles(Control("Results")).Length == 0, "Invalid path produces no actionable rows");
            SetText("FolderPath", folder);
            var browseInvoke = (InvokePattern)Control("BrowseFolder").GetCurrentPattern(InvokePattern.Pattern);
            var browseTask = Task.Run(() => browseInvoke.Invoke());
            var folderDialog = WaitForWindow(_app.Id, "选择扫描文件夹", TimeSpan.FromSeconds(15));
            Assert(folderDialog.Current.ControlType == ControlType.Window, "Native folder picker opens");
            ((WindowPattern)folderDialog.GetCurrentPattern(WindowPattern.Pattern)).Close();
            Assert(browseTask.Wait(10000), "Folder picker cancel returns");
            Assert(((ValuePattern)Control("FolderPath").GetCurrentPattern(ValuePattern.Pattern)).Current.Value == folder, "Cancelling folder picker preserves typed path");
            Assert(!Control("DeleteSelected").Current.IsEnabled, "Delete initially disabled");
            Invoke("Scan");
            WaitUntil(() => Control("Scan").Current.IsEnabled, "scan completes");
            var grid = Control("Results");
            WaitUntil(() => GetToggles(grid).Length == 2, "exactly two NUL rows");
            Assert(GetToggles(grid).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off), "Rows initially unchecked");
            Assert(!Control("DeleteSelected").Current.IsEnabled, "Scan results not auto-selected");

            Invoke("SelectAll");
            WaitUntil(() => Control("DeleteSelected").Current.IsEnabled, "select all enables deletion");
            Assert(GetToggles(grid).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On), "Select all checks rows");
            Invoke("ToggleTheme");
            WaitUntil(() => Control("ToggleTheme").Current.Name == "切换夜间", "switch back to light without recreating results");
            Assert(GetToggles(grid).Length == 2 && GetToggles(grid).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On), "Theme switching preserves results and selection");
            Invoke("ToggleTheme");
            WaitUntil(() => Control("ToggleTheme").Current.Name == "切换浅色", "restore dark theme for deletion tests");
            Invoke("DeselectAll");
            WaitUntil(() => !Control("DeleteSelected").Current.IsEnabled, "deselect disables deletion");
            Invoke("SelectAll");
            WaitUntil(() => Control("DeleteSelected").Current.IsEnabled, "selection restored before confirmation");

            // Exercise the actual confirmation UI. Cancel must not alter files.
            ConfirmDelete(false);
            Assert(NativeExists(first) && NativeExists(second), "No confirmation keeps both files");
            Invoke("DeselectAll");
            var toggles = GetToggles(grid);
            ((TogglePattern)toggles[0].GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            WaitUntil(() => Control("DeleteSelected").Current.IsEnabled, "single selection enables deletion");
            ConfirmDelete(true);
            Assert(NativeExists(first) ^ NativeExists(second), "Only the selected NUL file is deleted");
            Assert(File.Exists(Path.Combine(folder, "null")), "Normal null file is preserved");
            Assert(NativeExists(Path.Combine(folder, "nul.txt")), "nul.txt is preserved");
            Assert(Directory.Exists(Extended(Path.Combine(folder, "nul"))), "nul directory is preserved");
            Assert(File.Exists(Path.Combine(folder, "normal.txt")), "Normal file is preserved");

            Invoke("SelectAll");
            WaitUntil(() => Control("DeleteSelected").Current.IsEnabled, "remaining file can be selected");
            ConfirmDelete(true);
            Assert(!NativeExists(first) && !NativeExists(second), "Remaining selected NUL is deleted");
            Assert(!Control("DeleteSelected").Current.IsEnabled, "Deleted rows cannot be selected again");
            Invoke("NavActivity");
            Invoke("NavSettings");
            Invoke("NavNulCleanup");
            Assert(!Control("DeleteSelected").Current.IsEnabled, "Tool state survives navigation");
            CheckBluetoothAudio();
            CheckMemoryCleanup();
            CheckDiskCleanup();

            ((WindowPattern)_window.GetCurrentPattern(WindowPattern.Pattern)).Close();
            Assert(_app.WaitForExit(10000), "Window closes cleanly");
            Assert(_app.ExitCode == 0, "Application exits successfully");
            Assert(Directory.Exists(Path.Combine(_fixture, "app-data")), "Test settings/logs isolated to fixture");
            _app.Dispose();
            _app = Process.Start(start) ?? throw new Exception("Could not restart app.");
            _window = WaitForWindow(_app.Id, "WinKit", TimeSpan.FromSeconds(40));
            Assert(Control("ToggleTheme").Current.Name == "切换浅色", "Dark theme survives application restart");
            Invoke("NavSettings");
            Assert(((TogglePattern)Control("DarkTheme").GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On, "Persisted dark theme is reflected in settings");
            Invoke("NavNulCleanup");
            Assert(GetToggles(Control("Results")).Length == 0 && !Control("DeleteSelected").Current.IsEnabled, "Restart restores theme only, not scan or selection");
            ((WindowPattern)_window.GetCurrentPattern(WindowPattern.Pattern)).Close();
            Assert(_app.WaitForExit(10000) && _app.ExitCode == 0, "Restarted application closes cleanly");
            Console.WriteLine($"PASS: {_assertions} desktop assertions; real NUL deletion, isolated Bluetooth, Memory and Disk Cleanup flows.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Console.Error.WriteLine("Owned test fixture retained on failure: " + _fixture);
            return 1;
        }
        finally
        {
            if (_app is { HasExited: false })
            {
                // Kill only the application process started by this test.
                _app.Kill(entireProcessTree: true);
                _app.WaitForExit(10000);
            }
            _app?.Dispose();
            // Keep the small uniquely named fixture as auditable evidence. Never delete user folders.
        }
    }

    private static AutomationElement[] GetToggles(AutomationElement grid) =>
        grid.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox))
            .Cast<AutomationElement>().Where(x => x.Current.IsEnabled).ToArray();

    private static void CheckBluetoothAudio()
    {
        Invoke("NavBluetoothAudio");
        WaitUntil(() => BluetoothStatusIs("使用 Windows 默认设置") && Control("BluetoothDisable").Current.IsEnabled, "Bluetooth read-only detection completes");
        Assert(!Control("BluetoothRestore").Current.IsEnabled, "No Bluetooth restore before a WinKit change");
        Invoke("BluetoothRefresh");
        WaitUntil(() => Control("BluetoothRefresh").Current.IsEnabled, "Bluetooth manual refresh completes");
        Assert(BluetoothStatusIs("使用 Windows 默认设置"), "Refresh preserves the simulated unset Bluetooth value");

        ConfirmAction("BluetoothDisable", "确认禁用蓝牙绝对音量", yes: false);
        WaitUntil(() => BluetoothOperationContains("未修改设置"), "Bluetooth fix cancellation is shown");
        Assert(BluetoothStatusIs("使用 Windows 默认设置"), "Cancelling Bluetooth fix does not change the setting");
        ConfirmAction("BluetoothDisable", "确认禁用蓝牙绝对音量", yes: true);
        WaitUntil(() => BluetoothStatusIs("蓝牙绝对音量已禁用") && Control("BluetoothRestore").Current.IsEnabled, "confirmed Bluetooth fix completes");
        Assert(!Control("BluetoothDisable").Current.IsEnabled && BluetoothOperationContains("重启 Windows"), "Applied Bluetooth fix shows restart guidance and cannot be repeated");
        Invoke("NavSettings");
        Invoke("NavBluetoothAudio");
        WaitUntil(() => BluetoothStatusIs("蓝牙绝对音量已禁用") && Control("BluetoothRestore").Current.IsEnabled, "Bluetooth state survives navigation");

        ConfirmAction("BluetoothRestore", "确认恢复蓝牙设置", yes: false);
        WaitUntil(() => BluetoothOperationContains("未修改设置"), "Bluetooth restore cancellation is shown");
        Assert(BluetoothStatusIs("蓝牙绝对音量已禁用"), "Cancelling Bluetooth restore keeps the change");
        ConfirmAction("BluetoothRestore", "确认恢复蓝牙设置", yes: true);
        WaitUntil(() => BluetoothStatusIs("使用 Windows 默认设置") && Control("BluetoothDisable").Current.IsEnabled, "confirmed Bluetooth restore completes");
        Assert(!Control("BluetoothRestore").Current.IsEnabled && BluetoothOperationContains("已恢复原设置"), "Restore returns to the missing value and removes the backup");
    }

    private static bool BluetoothStatusIs(string status) => FindControl("BluetoothStatus")?.Current.Name == status;
    private static bool BluetoothOperationContains(string text) =>
        FindControl("BluetoothOperation")?.Current.Name.Contains(text, StringComparison.Ordinal) == true;

    private static void CheckMemoryCleanup()
    {
        Invoke("NavMemoryCleanup");
        WaitUntil(() => FindControl("MemoryHeadline")?.Current.Name.Contains("物理内存已用", StringComparison.Ordinal) == true,
            "Memory snapshot loads on first entry");
        var grid = Control("MemoryItems");
        WaitUntil(() => GetToggles(grid).Length == 2, "Memory default grouped view exposes only 2 actionable app groups");
        Assert(GetToggles(grid).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off),
            "Memory rows are initially unchecked");
        Assert(!Control("MemoryTrimSelected").Current.IsEnabled && !Control("MemoryTerminateSelected").Current.IsEnabled,
            "Memory actions remain disabled before selection");
        Assert(Control("MemoryPurgeStandby").Current.IsEnabled, "Simulated admin mode enables standby purge");

        // Switch between per-process and grouped views, plus actionable-only filter and search.
        ((TogglePattern)Control("MemoryGroupMode").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => FindControl("MemorySelectionSummary")?.Current.Name.Contains("共 8 项", StringComparison.Ordinal) == true,
            "Per-process view displays all 8 processes");
        ((TogglePattern)Control("MemoryOnlyActionable").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => GetToggles(Control("MemoryItems")).Length == 5, "Actionable-only filter shows 5 user processes");
        ((TogglePattern)Control("MemoryOnlyActionable").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        ((TogglePattern)Control("MemoryGroupMode").GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => GetToggles(Control("MemoryItems")).Length == 2, "Grouped view restores 2 actionable app groups");

        SetText("MemorySearch", "Code");
        WaitUntil(() => GetToggles(Control("MemoryItems")).Length == 1, "Search narrows actionable groups to Code");
        Invoke("MemoryClearSearch");
        WaitUntil(() => GetToggles(Control("MemoryItems")).Length == 2, "Clearing search restores actionable groups");

        Invoke("MemorySelectAll");
        WaitUntil(() => Control("MemoryTrimSelected").Current.IsEnabled && Control("MemoryTerminateSelected").Current.IsEnabled,
            "Selecting actionable apps enables trim and terminate");

        ConfirmAction("MemoryTrimSelected", "确认释放所选工作集", yes: false);
        WaitUntil(() => MemoryNoticeContains("已取消工作集裁剪"), "Cancelling working set trim preserves selection");
        ConfirmAction("MemoryTrimSelected", "确认释放所选工作集", yes: true);
        WaitUntil(() => MemoryNoticeContains("工作集裁剪完成") && !Control("MemoryTrimSelected").Current.IsEnabled,
            "Confirmed working set trim completes and clears selection");

        ConfirmAction("MemoryPurgeStandby", "确认清理系统备用缓存", yes: false);
        WaitUntil(() => MemoryNoticeContains("已取消清理系统备用缓存"), "Cancelling standby purge leaves cache untouched");
        ConfirmAction("MemoryPurgeStandby", "确认清理系统备用缓存", yes: true);
        WaitUntil(() => MemoryNoticeContains("已清理系统备用缓存"), "Confirmed standby purge reports real available memory delta");

        var toggles = GetToggles(Control("MemoryItems"));
        ((TogglePattern)toggles[0].GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => Control("MemoryTerminateSelected").Current.IsEnabled, "Single app selection enables terminate");
        ConfirmAction("MemoryTerminateSelected", "确认结束所选进程", yes: false);
        WaitUntil(() => MemoryNoticeContains("已取消结束进程"), "Cancelling process termination makes no change");
        ConfirmAction("MemoryTerminateSelected", "确认结束所选进程", yes: true);
        WaitUntil(() => MemoryNoticeContains("结束进程完成") && !Control("MemoryTerminateSelected").Current.IsEnabled,
            "Confirmed process termination completes and disables terminated row");

        Invoke("NavSettings");
        Invoke("NavMemoryCleanup");
        WaitUntil(() => MemoryNoticeContains("结束进程完成"), "Memory snapshot and result notice survive navigation");
    }

    private static bool MemoryNoticeContains(string text) =>
        FindControl("MemoryNotice")?.Current.Name.Contains(text, StringComparison.Ordinal) == true;

    private static void CheckDiskCleanup()
    {
        Invoke("NavDiskCleanup");
        WaitUntil(() => FindControl("DiskCacheHeadline")?.Current.Name.Contains("已扫描 7 个安全分类", StringComparison.Ordinal) == true,
            "Disk cache scan loads on first entry");
        Assert(!Control("DiskCleanSelectedCaches").Current.IsEnabled, "Disk cache cleanup initially disabled");
        Assert(GetToggles(Control("DiskCacheItems")).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off),
            "Disk cache rows are initially unchecked");

        Invoke("DiskSelectAllCaches");
        WaitUntil(() => FindControl("DiskCacheSelectionSummary")?.Current.Name.Contains("已选 7 项", StringComparison.Ordinal) == true
            && Control("DiskCleanSelectedCaches").Current.IsEnabled, "Select all enables disk cache cleanup");
        ConfirmAction("DiskCleanSelectedCaches", "确认清理所选磁盘缓存", yes: false);
        WaitUntil(() => FindControl("DiskCacheNotice")?.Current.Name.Contains("已取消磁盘缓存清理", StringComparison.Ordinal) == true,
            "Cancelling cache cleanup leaves categories intact");

        Invoke("DiskClearCaches");
        WaitUntil(() => !Control("DiskCleanSelectedCaches").Current.IsEnabled, "Clearing cache selection disables cleanup");
        var cacheToggles = GetToggles(Control("DiskCacheItems"));
        ((TogglePattern)cacheToggles[0].GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => Control("DiskCleanSelectedCaches").Current.IsEnabled, "Single cache category selection enables cleanup");
        ConfirmAction("DiskCleanSelectedCaches", "确认清理所选磁盘缓存", yes: true);
        WaitUntil(() => FindControl("DiskCacheNotice")?.Current.Name.Contains("缓存清理完成", StringComparison.Ordinal) == true
            && !Control("DiskCleanSelectedCaches").Current.IsEnabled, "Confirmed cache cleanup completes");

        Invoke("DiskTabSpace");
        Invoke("DiskAnalyze");
        WaitUntil(() => FindControl("DiskSpaceHeadline")?.Current.Name.Contains("分析完成", StringComparison.Ordinal) == true,
            "Disk space analysis completes");
        var largeGrid = Control("DiskLargeFileItems");
        WaitUntil(() => GetToggles(largeGrid).Length == 4, "Space analysis exposes 4 large files");
        Assert(GetToggles(largeGrid).All(x => ((TogglePattern)x.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.Off),
            "Large files are initially unchecked");
        Assert(!Control("DiskRecycleSelected").Current.IsEnabled, "Recycle action disabled before selection");

        Invoke("DiskSelectAllLargeFiles");
        WaitUntil(() => Control("DiskRecycleSelected").Current.IsEnabled, "Selecting large files enables recycle action");
        ConfirmAction("DiskRecycleSelected", "确认移入回收站", yes: false);
        WaitUntil(() => FindControl("DiskSpaceNotice")?.Current.Name.Contains("已取消移入回收站", StringComparison.Ordinal) == true,
            "Cancelling recycle leaves large files untouched");

        Invoke("DiskClearLargeFiles");
        WaitUntil(() => !Control("DiskRecycleSelected").Current.IsEnabled, "Clearing large file selection disables recycle");
        var fileToggles = GetToggles(Control("DiskLargeFileItems"));
        ((TogglePattern)fileToggles[0].GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        WaitUntil(() => Control("DiskRecycleSelected").Current.IsEnabled, "Single large file selection enables recycle");
        ConfirmAction("DiskRecycleSelected", "确认移入回收站", yes: true);
        WaitUntil(() => FindControl("DiskSpaceNotice")?.Current.Name.Contains("移入回收站", StringComparison.Ordinal) == true
            && !Control("DiskRecycleSelected").Current.IsEnabled, "Confirmed recycle move completes");

        Invoke("NavSettings");
        Invoke("NavDiskCleanup");
        WaitUntil(() => FindControl("DiskSpaceNotice")?.Current.Name.Contains("移入回收站", StringComparison.Ordinal) == true,
            "Disk cleanup mode and analysis results survive navigation");
    }

    private static void ConfirmDelete(bool yes)
    {
        ConfirmAction("DeleteSelected", "确认永久删除", yes);
        WaitUntil(() => Control("Scan").Current.IsEnabled, "delete completes");
    }

    private static void ConfirmAction(string controlId, string title, bool yes)
    {
        var control = Control(controlId);
        var invoke = (InvokePattern)control.GetCurrentPattern(InvokePattern.Pattern);
        var task = Task.Run(() => invoke.Invoke());
        AutomationElement dialog;
        try { dialog = WaitForWindow(_app!.Id, title, TimeSpan.FromSeconds(15)); }
        catch
        {
            Console.Error.WriteLine($"{controlId} Invoke task status: {task.Status}");
            if (task.IsFaulted) Console.Error.WriteLine(task.Exception);
            foreach (var top in AutomationElement.RootElement.FindAll(TreeScope.Children,
                new PropertyCondition(AutomationElement.ProcessIdProperty, _app!.Id)).Cast<AutomationElement>())
                Console.Error.WriteLine("Process window: " + top.Current.Name);
            throw;
        }
        var buttons = dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        var desiredId = yes ? "6" : "7"; // Standard Win32 IDYES / IDNO.
        var button = buttons.Cast<AutomationElement>().FirstOrDefault(x => x.Current.AutomationId == desiredId)
            ?? buttons.Cast<AutomationElement>().FirstOrDefault(x => yes ? x.Current.Name.StartsWith("是") || x.Current.Name.StartsWith("Yes") : x.Current.Name.StartsWith("否") || x.Current.Name.StartsWith("No"))
            ?? throw new Exception("Standard confirmation button missing.");
        if (!yes)
        {
            var focused = AutomationElement.FocusedElement;
            Assert(focused.Current.AutomationId == "7", $"{title} defaults to No");
        }
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        if (!task.Wait(10000)) throw new Exception($"{controlId} invocation did not return.");
    }

    private static void SetText(string id, string value) =>
        ((ValuePattern)Control(id).GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);

    private static void Invoke(string id)
    {
        var control = Control(id);
        if (control.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            ((InvokePattern)pattern).Invoke();
        else if (control.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            ((SelectionItemPattern)selection).Select();
        else throw new Exception($"Control {id} is not invokable.");
    }

    private static AutomationElement? FindControl(string id) => _window!.FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, id));

    private static AutomationElement Control(string id) => FindControl(id) ?? throw new Exception("Control missing: " + id);

    private static AutomationElement WaitForWindow(int processId, string nameContains, TimeSpan timeout)
    {
        AutomationElement? found = null;
        WaitUntil(() =>
        {
            if (_app is { HasExited: true }) throw new Exception("App exited before expected window; code=" + _app.ExitCode);
            var matches = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, processId));
            var windows = matches.Cast<AutomationElement>().ToList();
            foreach (var parent in matches.Cast<AutomationElement>())
                windows.AddRange(parent.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)).Cast<AutomationElement>());
            found = windows.FirstOrDefault(x => x.Current.Name.Contains(nameContains, StringComparison.Ordinal));
            return found is not null;
        }, "window " + nameContains, timeout);
        return found!;
    }

    private static void WaitUntil(Func<bool> condition, string description, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < (timeout ?? TimeSpan.FromSeconds(20)))
        {
            if (condition()) return;
            Thread.Sleep(100);
        }
        throw new TimeoutException("Timed out: " + description);
    }

    private static void Assert(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL: " + description);
        _assertions++;
        Console.WriteLine("PASS: " + description);
    }

    private static string Extended(string path)
    {
        // Test paths already originate from our absolute unique fixture. GetFullPath on a
        // reserved leaf can normalize it to a device path before the prefix is applied.
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Expected an absolute local test-fixture path.");
        return @"\\?\" + path;
    }
    private static bool NativeExists(string path) => GetFileAttributesW(Extended(path)) != uint.MaxValue;
    private static void CreateNativeFile(string path)
    {
        var handle = CreateFileW(Extended(path), 0x40000000, 7, IntPtr.Zero, 1, 0x80, IntPtr.Zero);
        if (handle == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(handle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint attributes, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);
}
