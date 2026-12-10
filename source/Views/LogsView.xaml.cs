using System.Windows;
using System.Windows.Controls;
using ZteToolbox.ViewModels;

namespace ZteToolbox.Views;

public partial class LogsView : UserControl
{
    private MainViewModel? _vm;

    public LogsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private MainViewModel Vm => (MainViewModel)DataContext;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.Logs.CollectionChanged += Logs_CollectionChanged;
        ScrollToEnd();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.Logs.CollectionChanged -= Logs_CollectionChanged;
        _vm = null;
    }

    private void Logs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ScrollToEnd();

    private void ScrollToEnd()
    {
        if (LogList.Items.Count > 0)
            LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e) => Vm.ExportEdlDiagnostics();
    private void Copy_Click(object sender, RoutedEventArgs e) => Vm.CopyLogToClipboard();
    private void Clear_Click(object sender, RoutedEventArgs e) => Vm.ClearLog();
    private void Open_Click(object sender, RoutedEventArgs e) => Vm.OpenLogFolder();
}
