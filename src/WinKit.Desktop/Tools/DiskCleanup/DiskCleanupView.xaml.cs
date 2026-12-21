using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WinKit.Desktop.Tools.DiskCleanup;

public partial class DiskCleanupView : UserControl
{
    public DiskCleanupView() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is DiskCleanupViewModel viewModel && !viewModel.HasCacheScan)
            viewModel.ScanCachesCommand.Execute(null);
    }

    private void OnFolderDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (DataContext is DiskCleanupViewModel viewModel && viewModel.DrillDownFolderCommand.CanExecute(null))
            viewModel.DrillDownFolderCommand.Execute(null);
    }
}
