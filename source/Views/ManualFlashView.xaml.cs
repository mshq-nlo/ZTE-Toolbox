using System.Windows;
using System.Windows.Controls;
using ZteToolbox.Services;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class ManualFlashView : UserControl
{
    public ManualFlashView()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private async void Load_Click(object sender, RoutedEventArgs e) => await Vm.LoadPartitionsAsync();
    private void BrowseManual_Click(object sender, RoutedEventArgs e) => Vm.BrowseManualPartitionImage();
    private async void Analyze_Click(object sender, RoutedEventArgs e) => await Vm.AnalyzePartitionImageAsync();
    private void UseCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PartitionCandidateDisplay candidate })
            Vm.UsePartitionCandidate(candidate.Label);
    }
    private async void WriteManual_Click(object sender, RoutedEventArgs e) => await Vm.WriteManualPartitionAsync();
    private void PartitionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PartitionPicker.SelectedItem is PartitionLocation partition)
            Vm.ManualPartitionName = partition.Name;
    }
}
