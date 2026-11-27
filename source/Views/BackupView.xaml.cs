using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class BackupView : UserControl
{
    public BackupView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Backup_Click(object sender, RoutedEventArgs e) => await Vm.BackupAllAsync();
    private async void Restore_Click(object sender, RoutedEventArgs e) => await Vm.RestoreFullBackupAsync();
    private void Open_Click(object sender, RoutedEventArgs e) => Vm.OpenBackupFolder();
}
