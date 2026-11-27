using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void BrowseBackup_Click(object sender, RoutedEventArgs e) => Vm.BrowseBackupFolder();
    private void BrowseMagisk_Click(object sender, RoutedEventArgs e) => Vm.BrowseMagiskApk();
    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Vm.OpenLogFolder();
    private void OpenBackup_Click(object sender, RoutedEventArgs e) => Vm.OpenBackupFolder();
    private void OpenPayload_Click(object sender, RoutedEventArgs e) => Vm.OpenPayloadFolder();
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => Vm.OpenSettingsFile();
    private void ClearLog_Click(object sender, RoutedEventArgs e) => Vm.ClearLog();
}
