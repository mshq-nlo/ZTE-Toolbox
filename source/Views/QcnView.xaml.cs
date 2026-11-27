using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class QcnView : UserControl
{
    public QcnView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void EnableDiag_Click(object sender, RoutedEventArgs e) => await Vm.EnableDiagAsync();
    private async void Backup_Click(object sender, RoutedEventArgs e) => await Vm.QcnBackupAsync();
    private async void Restore_Click(object sender, RoutedEventArgs e) => await Vm.QcnRestoreAsync();
}
