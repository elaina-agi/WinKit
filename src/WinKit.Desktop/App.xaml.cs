using System.IO;
using System.Security.Principal;
using System.Windows;
using WinKit.Core.BluetoothAudio;
using WinKit.Core.DiskCleanup;
using WinKit.Core.Memory;
using WinKit.Core.NulCleanup;
using WinKit.Desktop.Pages;
using WinKit.Desktop.Services;
using WinKit.Desktop.Shell;
using WinKit.Desktop.Testing;
using WinKit.Desktop.Tools.BluetoothAudio;
using WinKit.Desktop.Tools.DiskCleanup;
using WinKit.Desktop.Tools.Memory;
using WinKit.Desktop.Tools.NulCleanup;

namespace WinKit.Desktop;

public partial class App : Application
{
    public ThemeService? Theme { get; private set; }
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var smoke = e.Args is ["--ui-smoke", ..];
        var desktopTest = e.Args is ["--test-data-directory", _];
        string? smokeOutput = null;
        try
        {
            string dataDirectory;
            if (smoke)
            {
                if (e.Args.Length != 3) throw new ArgumentException("用法：WinKit.exe --ui-smoke <测试文件夹> <输出文件夹>。只扫描，不执行删除。");
                smokeOutput = Path.GetFullPath(e.Args[2]);
                dataDirectory = Path.Combine(smokeOutput, "isolated-app-data");
            }
            else if (desktopTest)
            {
                // Override persistence and the Bluetooth registry store; NUL deletion still requires confirmation.
                dataDirectory = Path.GetFullPath(e.Args[1]);
            }
            else if (e.Args.Length > 0)
                throw new ArgumentException("支持参数：--test-data-directory <隔离数据目录>，或 --ui-smoke <测试文件夹> <输出文件夹>。");
            else dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit");

            var settings = new SettingsStore(dataDirectory);
            var theme = new ThemeService(settings);
            Theme = theme;
            var journal = new OperationJournal(dataDirectory);
            IDesktopDialogs dialogs = smoke ? new ScanOnlyTestDialogs() : new DesktopDialogs();
            var cleanup = new NulCleanupViewModel(new NulCleanupService(), dialogs, settings, journal);
            var isAdmin = desktopTest || (!smoke && IsRunningAsAdministrator());
            var audioService = smoke || desktopTest
                ? new AbsoluteVolumeService(new TestAbsoluteVolumeStore(smoke ? AbsoluteVolumeSetting.Disabled : AbsoluteVolumeSetting.NotConfigured))
                : AbsoluteVolumeService.CreateForWindows();
            var bluetoothAudio = new BluetoothAudioViewModel(audioService, dialogs, journal, isAdministrator: isAdmin);
            var memoryService = smoke || desktopTest
                ? new MemoryCleanupService(new TestMemoryBackend(allowStandbyPurge: desktopTest))
                : MemoryCleanupService.CreateForWindows();
            var memoryCleanup = new MemoryCleanupViewModel(memoryService, dialogs, journal, isAdministrator: isAdmin);
            var diskService = smoke || desktopTest
                ? new DiskCleanupService(new TestDiskCleanupBackend())
                : DiskCleanupService.CreateForWindows();
            var diskCleanup = new DiskCleanupViewModel(diskService, dialogs, journal, isAdministrator: isAdmin);
            var registry = new ToolRegistry(cleanup, diskCleanup, bluetoothAudio, memoryCleanup);
            var shell = new ShellViewModel(registry, cleanup, new ActivityViewModel(journal, dialogs), new SettingsViewModel(settings, dialogs, journal, theme), theme);
            var window = new MainWindow { DataContext = shell };
            MainWindow = window;
            theme.AttachWindow(window);
            window.Show();
            await journal.LoadAsync();
            if (smoke)
            {
                var exitCode = await UiSmokeRunner.RunAsync(window, shell, e.Args[1], smokeOutput!);
                Shutdown(exitCode);
            }
        }
        catch (Exception exception)
        {
            if (smoke)
            {
                try
                {
                    if (smokeOutput is not null)
                    {
                        Directory.CreateDirectory(smokeOutput);
                        await File.WriteAllTextAsync(Path.Combine(smokeOutput, "smoke-error.txt"), exception.ToString());
                    }
                }
                catch { /* Report failure via process exit even when output cannot be saved. */ }
            }
            else MessageBox.Show($"WinKit 启动失败：\n{exception.Message}", "WinKit", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
