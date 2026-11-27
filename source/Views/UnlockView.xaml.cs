using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class UnlockView : UserControl
{
    public UnlockView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Unlock_Click(object sender, RoutedEventArgs e) => await Vm.UnlockBootloaderAsync();
    private async void Lock_Click(object sender, RoutedEventArgs e) => await Vm.LockBootloaderAsync();
    private async void Restore_Click(object sender, RoutedEventArgs e) => await Vm.RestoreUnlockFolderAsync();
    private void OpenBackup_Click(object sender, RoutedEventArgs e) => Vm.OpenBackupFolder();
}
