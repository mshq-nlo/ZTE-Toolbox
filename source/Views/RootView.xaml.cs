using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class RootView : UserControl
{
    public RootView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void BrowseBoot_Click(object sender, RoutedEventArgs e) => Vm.BrowseBootImage();
    private void BrowseMagisk_Click(object sender, RoutedEventArgs e) => Vm.BrowseMagiskApk();
    private async void ReadAdb_Click(object sender, RoutedEventArgs e) => await Vm.ReadBootViaAdbAsync();
    private async void ReadEdl_Click(object sender, RoutedEventArgs e) => await Vm.ReadBootViaEdlAsync();
    private async void Patch_Click(object sender, RoutedEventArgs e) => await Vm.PatchBootAsync();
    private async void FlashFastboot_Click(object sender, RoutedEventArgs e) => await Vm.FlashPatchedBootAsync("fastboot");
    private async void FlashAdb_Click(object sender, RoutedEventArgs e) => await Vm.FlashPatchedBootAsync("adb");
    private async void FlashEdl_Click(object sender, RoutedEventArgs e) => await Vm.FlashPatchedBootAsync("edl");
    private async void InstallMagisk_Click(object sender, RoutedEventArgs e) => await Vm.InstallMagiskApkAsync();
}
