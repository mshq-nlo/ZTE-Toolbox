using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class DriversView : UserControl
{
    public DriversView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Install_Click(object sender, RoutedEventArgs e) => await Vm.InstallDriverAsync();
    private void Installer_Click(object sender, RoutedEventArgs e) => Vm.OpenDriverInstaller(true);
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Vm.RefreshDriverStatusAsync();
    private async void RemoveCert_Click(object sender, RoutedEventArgs e) => await Vm.RemoveDriverCertificateAsync();
    private async void EnableTestSigning_Click(object sender, RoutedEventArgs e) => await Vm.SetTestSigningAsync(true);
    private async void DisableTestSigning_Click(object sender, RoutedEventArgs e) => await Vm.SetTestSigningAsync(false);
    private async void Restart_Click(object sender, RoutedEventArgs e) => await Vm.RestartComputerAsync();
}
