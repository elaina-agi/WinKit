using System.Windows.Controls;
using WinKit.Desktop.Infrastructure;
using WinKit.Desktop.Tools.BluetoothAudio;
using WinKit.Desktop.Tools.DiskCleanup;
using WinKit.Desktop.Tools.Memory;
using WinKit.Desktop.Tools.NulCleanup;

namespace WinKit.Desktop.Shell;

// The registry describes real tools only. Each module owns its view and workflow.
public sealed record ToolDescriptor(string Id, string Title, string Category, string Description, string IconGeometry, ObservableObject ViewModel, Func<UserControl> CreateView);

public sealed class ToolRegistry
{
    public IReadOnlyList<ToolDescriptor> Tools { get; }
    public ToolRegistry(
        NulCleanupViewModel nulCleanup,
        DiskCleanupViewModel diskCleanup,
        BluetoothAudioViewModel bluetoothAudio,
        MemoryCleanupViewModel memoryCleanup)
    {
        Tools = [
            new ToolDescriptor("nul-cleanup", "NUL 文件清理", "文件工具", "安全查找并清理 Windows 保留名称文件。",
                "M 5,2 L 15,2 L 20,7 L 20,22 L 5,22 Z M 15,2 L 15,7 L 20,7 M 9,12 L 16,12 M 9,16 L 16,16", nulCleanup,
                () => new NulCleanupView { DataContext = nulCleanup }),
            new ToolDescriptor("disk-cleanup", "磁盘空间清理", "文件工具", "安全清理可重建缓存，或按目录占比与大文件分析定位磁盘空间占用。",
                "M 4,6 L 20,6 L 21,15 L 21,19 L 3,19 L 3,15 Z M 3,15 L 21,15 M 16,17 L 18,17 M 12,17 L 13,17", diskCleanup,
                () => new DiskCleanupView { DataContext = diskCleanup }),
            new ToolDescriptor("bluetooth-audio", "蓝牙音量修复", "音频工具", "检测蓝牙绝对音量设置，并可禁用音量同步或恢复原设置。",
                "M 3,14 L 3,12 A 9,9 0 0 1 21,12 L 21,14 M 3,14 L 6,14 L 6,21 L 3,21 Z M 18,14 L 21,14 L 21,21 L 18,21 Z", bluetoothAudio,
                () => new BluetoothAudioView { DataContext = bluetoothAudio }),
            new ToolDescriptor("memory-cleanup", "内存诊断与清理", "系统工具", "按应用汇总真实内存占用，可裁剪后台工作集、安全结束普通进程或清理系统备用缓存。",
                "M 4,6 L 20,6 L 20,18 L 4,18 Z M 7,3 L 7,6 M 12,3 L 12,6 M 17,3 L 17,6 M 7,18 L 7,21 M 12,18 L 12,21 M 17,18 L 17,21 M 8,10 L 16,10 L 16,14 L 8,14 Z", memoryCleanup,
                () => new MemoryCleanupView { DataContext = memoryCleanup })
        ];
    }
}
