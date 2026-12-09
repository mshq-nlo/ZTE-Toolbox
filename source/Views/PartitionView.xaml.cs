using System.Windows;
using System.Windows.Controls;
using ZteToolbox.Services;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class PartitionView : UserControl
{
    public PartitionView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Load_Click(object sender, RoutedEventArgs e) => await Vm.LoadPartitionsAsync();
    private async void Read_Click(object sender, RoutedEventArgs e) => await Vm.ReadSelectedPartitionAsync();
    private async void Write_Click(object sender, RoutedEventArgs e) => await Vm.WriteSelectedPartitionAsync();
}
