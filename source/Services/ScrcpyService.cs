using System.Diagnostics;
using System.IO;

namespace ZteToolbox.Services;

public sealed class ScrcpyService
{
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public ScrcpyService(PayloadPaths paths, LogService log)
    {
        _paths = paths;
        _log = log;
    }

    public Task LaunchAsync(string serial, string title, CancellationToken ct = default)
    {
        var exe = _paths.Tool("scrcpy.exe");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            // scrcpy.exe is a console-subsystem binary. Without this flag Windows
            // opens a terminal next to the mirror window. The SDL mirror window
            // is still created normally.
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(serial))
        {
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
        }
        psi.ArgumentList.Add("--show-touches");
        psi.ArgumentList.Add("--stay-awake");
        psi.ArgumentList.Add("--no-audio");
        psi.ArgumentList.Add("--no-audio-playback");
        psi.ArgumentList.Add("--window-title=" + title);
        try
        {
            using var process = Process.Start(psi);
            _log.Success("scrcpy", "scrcpy launched.");
        }
        catch (Exception ex)
        {
            _log.Error("scrcpy", ex.Message);
            throw;
        }
        return Task.CompletedTask;
    }
}
