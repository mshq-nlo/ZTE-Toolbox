using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ZteToolbox.Views;

public partial class SafetyConfirmDialog : Window
{
    private readonly string _confirmText;
    private readonly int _delaySeconds;
    private readonly DispatcherTimer _timer;
    private DateTime _deadline;

    private SafetyConfirmDialog(string title, string message, string confirmText, string cancelText,
        int delaySeconds)
    {
        InitializeComponent();
        _confirmText = confirmText;
        _delaySeconds = Math.Max(0, delaySeconds);
        TitleText.Text = title;
        MessageText.Text = message;
        CancelButton.Content = cancelText;
        ConfirmButton.Content = _confirmText;
        ConfirmButton.IsEnabled = _delaySeconds == 0;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => UpdateCountdown();
        Loaded += OnLoaded;
        Closed += (_, _) => _timer.Stop();
    }

    public static bool Show(Window? owner, string title, string message, string confirmText,
        string cancelText, int delaySeconds = 3)
    {
        var dialog = new SafetyConfirmDialog(title, message, confirmText, cancelText, delaySeconds);
        if (owner is not null && !ReferenceEquals(owner, dialog) && owner.IsVisible)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DialogCard.Opacity = 0;
        DialogCard.RenderTransform = new TranslateTransform(0, 9);
        DialogCard.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        ((TranslateTransform)DialogCard.RenderTransform).BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        if (_delaySeconds == 0)
        {
            ConfirmButton.Content = _confirmText;
            return;
        }

        _deadline = DateTime.UtcNow.AddSeconds(_delaySeconds);
        UpdateCountdown();
        _timer.Start();
    }

    private void UpdateCountdown()
    {
        var remaining = _deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _timer.Stop();
            ConfirmButton.Content = _confirmText;
            ConfirmButton.IsEnabled = true;
            return;
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        ConfirmButton.Content = $"{_confirmText} ({seconds})";
        ConfirmButton.IsEnabled = false;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmButton.IsEnabled) return;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        DialogResult = false;
        e.Handled = true;
    }
}
