using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using ZteToolbox.Services;

namespace ZteToolbox;

public partial class App : Application
{
    public static AppServices Services { get; private set; } = null!;

    /// <summary>
    /// Detaches an inherited console. This closes the console window when the
    /// app was started with "dotnet ZteToolbox.dll" instead of ZteToolbox.exe,
    /// and is a no-op for the normal GUI executable.
    /// </summary>
    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    protected override void OnStartup(StartupEventArgs e)
    {
        FreeConsole();
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => HandleUnobservedTaskException(args, Services?.Log);

        Services = new AppServices();
        try
        {
            Services.Initialize();
            Services.Localization.Apply(Services.Settings.Current.Language);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "ZTE Toolbox could not start.\n\n" + ex.Message +
                "\n\nKeep the 'payload' folder next to ZteToolbox.exe, or use the single-file build " +
                "that embeds the payload.",
                "ZTE Toolbox", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
    }

    internal static void HandleUnobservedTaskException(
        UnobservedTaskExceptionEventArgs args, LogService? log)
    {
        try
        {
            log?.Error("App",
                args.Exception?.ToString() ?? "Unobserved background task failed without an exception.");
        }
        catch
        {
            // A logging failure must not hide the observed marker.
        }

        args.SetObserved();
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Services?.Log.Error("App", e.Exception.ToString());
        }
        catch
        {
            // ignore logging failure
        }

        MessageBox.Show(e.Exception.Message, "ZTE Toolbox", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            try
            {
                Services?.Log.Error("App", ex.ToString());
            }
            catch
            {
                // ignore
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Services?.Theme?.Dispose();
        base.OnExit(e);
    }
}
