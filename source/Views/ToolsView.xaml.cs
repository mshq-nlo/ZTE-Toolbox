using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class ToolsView : UserControl
{
    public ToolsView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void System_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("system");
    private async void Recovery_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("recovery");
    private async void Bootloader_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("bootloader");
    private async void Fastbootd_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("fastbootd");
    private async void Edl_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("edl");
    private async void PowerOff_Click(object sender, RoutedEventArgs e) => await Vm.RebootDeviceAsync("poweroff");
    private async void Scrcpy_Click(object sender, RoutedEventArgs e) => await Vm.ScrcpyAsync();
    private async void ClearFrp_Click(object sender, RoutedEventArgs e) => await Vm.ClearFrpAsync();
    private async void ClearEfisp_Click(object sender, RoutedEventArgs e) => await Vm.ClearEfispAsync();
    private async void Wipe_Click(object sender, RoutedEventArgs e) => await Vm.WipeDataFlagAsync();
    private async void Firehose_Click(object sender, RoutedEventArgs e) => await Vm.SendFirehoseAsync();
}
