using System.IO;
using System.Text.Json;

namespace ZteToolbox.Services;

public sealed class AppSettings
{
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = ThemeService.Auto;
    public string? SelectedProduct { get; set; }
    public string BackupFolder { get; set; } = "";
    public string? LastFlashFolder { get; set; }
    public string? LastImageFolder { get; set; }
    public string? MagiskApk { get; set; }
    public int? LastEdlPort { get; set; }
    public bool ShowLogPanel { get; set; }
    public string? LastRecoveryImage { get; set; }
    public string? LastQcnFolder { get; set; }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _file;
    public AppSettings Current { get; private set; } = new();
    public string SettingsDirectory { get; }
    public string SettingsFile => _file;

    public SettingsService()
    {
        SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZteToolbox");
        Directory.CreateDirectory(SettingsDirectory);
        _file = Path.Combine(SettingsDirectory, "settings.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_file))
            {
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), JsonOptions) ?? new AppSettings();
            }
        }
        catch
        {
            Current = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(Current.BackupFolder))
        {
            Current.BackupFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ZTE Family Toolbox", "Backups");
        }
        if (string.IsNullOrWhiteSpace(Current.Language))
            Current.Language = "zh-CN";
        Current.Theme = ThemeService.Normalize(Current.Theme);
    }

    public void Save()
    {
        try
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
            File.Move(tmp, _file, overwrite: true);
        }
        catch
        {
            // Settings persistence is best effort.
        }
    }
}
