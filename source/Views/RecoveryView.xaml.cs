using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class RecoveryView : UserControl
{
    public RecoveryView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Flash_Click(object sender, RoutedEventArgs e) => await Vm.FlashRecoveryAsync(false);
    private async void Boot_Click(object sender, RoutedEventArgs e) => await Vm.BootRecoveryFastbootAsync();
    private async void Inject_Click(object sender, RoutedEventArgs e) => await Vm.FlashRecoveryAsync(true);
}
