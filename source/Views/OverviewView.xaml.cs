using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Vm.RefreshDeviceAsync(true);
    private async void Edl_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("edl");
    private async void Fastboot_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("bootloader");
    private async void Reboot_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("system");
    private async void Scrcpy_Click(object sender, RoutedEventArgs e) => await Vm.ScrcpyAsync();
    private async void Driver_Click(object sender, RoutedEventArgs e) => await Vm.InstallDriverAsync();
}
