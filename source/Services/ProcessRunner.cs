using System.Diagnostics;
using System.IO;
using System.Text;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed record ProcessResult(
    int ExitCode,
    string Output,
    string Error,
    bool TimedOut,
    bool Cancelled,
    byte[]? RawOutput = null,
    byte[]? RawError = null)
{
    public bool Success => !TimedOut && !Cancelled && ExitCode == 0;
    public string Combined => string.Join(Environment.NewLine,
        new[] { Output, Error }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>Checks the bytes as well as decoded text, so OEM/ANSI output cannot hide a marker.</summary>
    public bool ContainsAsciiMarker(string marker) =>
        NativeText.ContainsAsciiMarker(RawOutput, marker)
        || NativeText.ContainsAsciiMarker(RawError, marker)
        || NativeText.ContainsAsciiMarker(Output, marker)
        || NativeText.ContainsAsciiMarker(Error, marker);
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        string source = "process",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool mirrorOutput = true);
}

/// <summary>
/// Runs the bundled command line tools without ever showing a console window.
/// All arguments are passed through ArgumentList, so spaces and non-ASCII paths are safe.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private readonly LogService _log;

    public ProcessRunner(LogService log) => _log = log;

    public async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        string source = "process",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool mirrorOutput = true)
    {
        var args = arguments?.ToList() ?? [];
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory
                : workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new object();

        void Emit(byte[] bytes, bool error)
        {
            var line = NativeText.Decode(bytes).TrimEnd('\r', '\0');
            if (line.Length == 0) return;
            lock (gate)
            {
                (error ? stderr : stdout).AppendLine(line);
            }
            if (mirrorOutput) _log.Write(error ? LogLevel.Warning : LogLevel.Trace, source, line);
        }

        _log.Trace(source, "> " + Path.GetFileName(fileName) + " " + string.Join(' ', args.Select(QuoteForLog)));

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                return new ProcessResult(-1, "", "Unable to start process.", false, false);

            var outTask = PumpAsync(process.StandardOutput.BaseStream, bytes => Emit(bytes, false));
            var errTask = PumpAsync(process.StandardError.BaseStream, bytes => Emit(bytes, true));

            using var timeoutCts = timeout is { } t ? new CancellationTokenSource(t) : null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutCts?.Token ?? CancellationToken.None);
            var timedOut = false;
            var cancelled = false;
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutCts?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested;
                cancelled = cancellationToken.IsCancellationRequested;
                TryKill(process);
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch { }
            }

            byte[] rawOut = [];
            byte[] rawErr = [];
            try { rawOut = await outTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
            try { rawErr = await errTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }

            var result = new ProcessResult(
                process.HasExited ? process.ExitCode : -1,
                stdout.ToString().TrimEnd(),
                stderr.ToString().TrimEnd(),
                timedOut,
                cancelled,
                rawOut,
                rawErr);
            _log.Trace(source, $"< exit {result.ExitCode}{(result.TimedOut ? " (timeout)" : "")}");
            return result;
        }
        catch (Exception ex)
        {
            _log.Error(source, ex.Message);
            return new ProcessResult(-1, stdout.ToString(), ex.Message, false, false);
        }
    }

    private static async Task<byte[]> PumpAsync(Stream stream, Action<byte[]> onLine)
    {
        using var raw = new MemoryStream();
        var pending = new List<byte>();
        var buffer = new byte[8192];

        void FlushLine()
        {
            if (pending.Count == 0) return;
            var line = pending.ToArray();
            pending.Clear();
            if (line.Length > 0 && line[^1] == (byte)'\r')
                Array.Resize(ref line, line.Length - 1);
            onLine(line);
        }

        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                raw.Write(buffer, 0, read);
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] == (byte)'\n') FlushLine();
                    else pending.Add(buffer[i]);
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        finally
        {
            try { FlushLine(); } catch { }
        }

        return raw.ToArray();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // best effort
        }
    }

    private static string QuoteForLog(string arg) =>
        arg.Contains(' ') ? '"' + arg + '"' : arg;
}
