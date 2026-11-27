using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class SlotView : UserControl
{
    public SlotView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Detect_Click(object sender, RoutedEventArgs e) => await Vm.DetectSlotAsync();
    private async void Apply_Click(object sender, RoutedEventArgs e) => await Vm.ApplySlotAsync();
}
