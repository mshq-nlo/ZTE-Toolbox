using System.IO;
using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class FlashView : UserControl
{
    public FlashView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void Browse_Click(object sender, RoutedEventArgs e) => Vm.BrowseFlashSource();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = Vm.FlashSource;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? path;
        Vm.OpenFolder(path);
    }

    private async void Flash_Click(object sender, RoutedEventArgs e) => await Vm.FlashFullPackageAsync();
}
