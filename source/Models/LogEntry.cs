namespace ZteToolbox.Models;

public enum LogLevel
{
    Trace,
    Info,
    Success,
    Warning,
    Error
}

public sealed class LogEntry
{
    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
    public LogLevel Level { get; init; }
    public string Source { get; init; } = "";
    public string Message { get; init; } = "";

    public string TimeText => Time.ToString("HH:mm:ss");
    public string LevelText => Level.ToString().ToUpperInvariant();
    public override string ToString() => $"[{TimeText}] [{LevelText}] [{Source}] {Message}";
}
