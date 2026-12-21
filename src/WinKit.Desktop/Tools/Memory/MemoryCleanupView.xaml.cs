using System.Windows;
using System.Windows.Controls;

namespace WinKit.Desktop.Tools.Memory;

public partial class MemoryCleanupView : UserControl
{
    public MemoryCleanupView() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        // Load once on first entry; subsequent navigation preserves the user's frozen snapshot and selection.
        if (DataContext is MemoryCleanupViewModel viewModel && !viewModel.HasSnapshot)
            viewModel.RefreshCommand.Execute(null);
    }
}
