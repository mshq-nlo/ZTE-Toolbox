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
    bool Cancelled)
{
    public bool Success => !TimedOut && !Cancelled && ExitCode == 0;
    public string Combined => string.Join(Environment.NewLine,
        new[] { Output, Error }.Where(s => !string.IsNullOrWhiteSpace(s)));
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
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new object();

        void Emit(string line, bool error)
        {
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

            var outTask = PumpAsync(process.StandardOutput, line => Emit(line, false), cancellationToken);
            var errTask = PumpAsync(process.StandardError, line => Emit(line, true), cancellationToken);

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
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            try { await Task.WhenAll(outTask, errTask).ConfigureAwait(false); } catch { }

            var result = new ProcessResult(
                process.HasExited ? process.ExitCode : -1,
                stdout.ToString().TrimEnd(),
                stderr.ToString().TrimEnd(),
                timedOut,
                cancelled);
            _log.Trace(source, $"< exit {result.ExitCode}{(result.TimedOut ? " (timeout)" : "")}");
            return result;
        }
        catch (Exception ex)
        {
            _log.Error(source, ex.Message);
            return new ProcessResult(-1, stdout.ToString(), ex.Message, false, false);
        }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                onLine(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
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
