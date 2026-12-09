using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZteToolbox.Views;

public partial class LockConfirmDialog : Window
{
    private readonly string? _requiredWord;

    private LockConfirmDialog(string title, string message, string checkText, string inputLabel,
        string confirmText, string cancelText, string? requiredWord)
    {
        InitializeComponent();
        _requiredWord = string.IsNullOrWhiteSpace(requiredWord) ? null : requiredWord;
        TitleText.Text = title;
        MessageText.Text = message;
        StockCheck.Content = checkText;
        InputLabel.Text = inputLabel;
        ConfirmButton.Content = confirmText;
        CancelButton.Content = cancelText;
        if (_requiredWord is null)
        {
            InputLabel.Visibility = Visibility.Collapsed;
            ConfirmInput.Visibility = Visibility.Collapsed;
        }
        Loaded += OnLoaded;
    }

    public static bool Show(Window? owner, string title, string message, string checkText,
        string inputLabel, string confirmText, string cancelText, string requiredWord)
    {
        var dialog = new LockConfirmDialog(title, message, checkText, inputLabel, confirmText,
            cancelText, requiredWord);
        if (owner is not null && !ReferenceEquals(owner, dialog) && owner.IsVisible)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    public static bool Show(Window? owner, string title, string message, string checkText,
        string confirmText, string cancelText)
    {
        var dialog = new LockConfirmDialog(title, message, checkText, "", confirmText,
            cancelText, null);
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

        UpdateState();
        if (ConfirmInput.Visibility == Visibility.Visible) ConfirmInput.Focus();
        else StockCheck.Focus();
    }

    private void ConfirmationStateChanged(object sender, RoutedEventArgs e) => UpdateState();

    private void ConfirmInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        UpdateState();

    private void UpdateState()
    {
        ConfirmButton.IsEnabled = StockCheck.IsChecked == true
                                  && (_requiredWord is null
                                      || string.Equals(ConfirmInput.Text.Trim(), _requiredWord,
                                          StringComparison.Ordinal));
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmButton.IsEnabled) return;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ConfirmInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (ConfirmButton.IsEnabled) DialogResult = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        DialogResult = false;
        e.Handled = true;
    }
}
