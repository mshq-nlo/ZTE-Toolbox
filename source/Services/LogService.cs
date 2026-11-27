using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed class LogService
{
    private readonly object _fileGate = new();
    private readonly string _logDirectory;
    private readonly string _logFile;
    private int _pending;

    public ObservableCollection<LogEntry> Entries { get; } = [];
    public event EventHandler<LogEntry>? EntryAdded;
    public string LogDirectory => _logDirectory;

    public LogService()
    {
        _logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZteToolbox", "logs");
        Directory.CreateDirectory(_logDirectory);
        _logFile = Path.Combine(_logDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");
    }

    public void Trace(string source, string message) => Write(LogLevel.Trace, source, message);
    public void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public void Success(string source, string message) => Write(LogLevel.Success, source, message);
    public void Warn(string source, string message) => Write(LogLevel.Warning, source, message);
    public void Error(string source, string message) => Write(LogLevel.Error, source, message);

    public void Write(LogLevel level, string source, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var entry = new LogEntry { Level = level, Source = source, Message = message.Trim() };
        AppendToFile(entry);

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            AddEntry(entry);
        }
        else
        {
            Interlocked.Increment(ref _pending);
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Decrement(ref _pending);
                AddEntry(entry);
            }));
        }
    }

    private void AddEntry(LogEntry entry)
    {
        Entries.Add(entry);
        while (Entries.Count > 4000) Entries.RemoveAt(0);
        EntryAdded?.Invoke(this, entry);
    }

    private void AppendToFile(LogEntry entry)
    {
        try
        {
            lock (_fileGate)
            {
                File.AppendAllText(_logFile, entry + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break an operation.
        }
    }

    public void Clear()
    {
        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            d.BeginInvoke(new Action(() => Entries.Clear()));
            return;
        }
        Entries.Clear();
    }
}
