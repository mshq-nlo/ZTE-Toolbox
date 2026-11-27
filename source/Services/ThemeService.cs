using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ZteToolbox.Services;

/// <summary>
/// Swaps the palette dictionary at runtime. Styles and views reference the
/// palette with DynamicResource, so every cached page updates immediately.
/// </summary>
public sealed class ThemeService : IDisposable
{
    public const string Auto = "auto";
    public const string Light = "light";
    public const string Dark = "dark";

    private readonly SettingsService _settings;
    private readonly LogService _log;
    private readonly DispatcherTimer _systemWatcher;
    private ResourceDictionary? _palette;
    private string _mode = Auto;
    private bool _lastDark;

    public ThemeService(SettingsService settings, LogService log)
    {
        _settings = settings;
        _log = log;
        _systemWatcher = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _systemWatcher.Tick += (_, _) => WatchSystemTheme();
    }

    public string Mode => _mode;
    public bool IsDark { get; private set; }
    public event EventHandler? Changed;

    public void Initialize()
    {
        _mode = Normalize(_settings.Current.Theme);
        ApplyTheme(force: true);
        if (_mode == Auto) _systemWatcher.Start();
    }

    public void SetMode(string mode)
    {
        _mode = Normalize(mode);
        _settings.Current.Theme = _mode;
        _settings.Save();

        if (_mode == Auto) _systemWatcher.Start();
        else _systemWatcher.Stop();

        ApplyTheme(force: true);
    }

    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        Dark => Dark,
        Light => Light,
        _ => Auto
    };

    /// <summary>Windows stores the app theme in AppsUseLightTheme (0 = dark).</summary>
    public static bool SystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") switch
            {
                int value => value == 0,
                long value => value == 0,
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private void WatchSystemTheme()
    {
        if (_mode != Auto) return;
        if (SystemUsesDarkTheme() != IsDark) ApplyTheme(force: false);
    }

    private void ApplyTheme(bool force)
    {
        var dark = _mode == Dark || (_mode == Auto && SystemUsesDarkTheme());
        if (!force && dark == _lastDark && _palette is not null) return;

        var app = Application.Current;
        if (app is null) return;

        var name = dark ? "ThemeDark" : "ThemeLight";
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Resources/{name}.xaml", UriKind.Absolute)
        };

        // Add the new palette last so its keys win, then drop the old one.
        app.Resources.MergedDictionaries.Add(palette);
        if (_palette is not null)
            app.Resources.MergedDictionaries.Remove(_palette);

        _palette = palette;
        _lastDark = dark;
        IsDark = dark;

        foreach (Window window in app.Windows)
            ApplyWindowChrome(window, dark);

        _log.Trace("theme", dark ? "Dark theme applied." : "Light theme applied.");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Opts native window chrome (shadow/border) into dark mode on Windows 10/11.</summary>
    public void ApplyWindowChrome(Window window, bool? dark = null)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var value = (dark ?? IsDark) ? 1 : 0;
            // DWMWA_USE_IMMERSIVE_DARK_MODE is 20 on current builds and 19 on older Windows 10.
            if (DwmSetWindowAttribute(handle, 20, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref value, sizeof(int));
        }
        catch
        {
            // DWM theming is cosmetic and optional.
        }
    }

    public void Dispose() => _systemWatcher.Stop();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
