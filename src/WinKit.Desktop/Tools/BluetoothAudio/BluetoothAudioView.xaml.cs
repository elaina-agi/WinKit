using System.Windows;
using System.Windows.Controls;

namespace WinKit.Desktop.Tools.BluetoothAudio;

public partial class BluetoothAudioView : UserControl
{
    public BluetoothAudioView() => InitializeComponent();

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (DataContext is BluetoothAudioViewModel viewModel) viewModel.RefreshCommand.Execute(null);
    }
}
