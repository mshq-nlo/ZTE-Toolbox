using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace ZteToolbox.Services;

public sealed record LanguageOption(string Code, string NativeName)
{
    public override string ToString() => NativeName;
}

public sealed class LocalizationService
{
    private readonly LogService _log;
    private ResourceDictionary? _current;
    private Dictionary<string, string> _strings = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new("zh-CN", "简体中文"),
        new("en", "English"),
        new("ru", "Русский")
    ];

    public string CurrentLanguage { get; private set; } = "zh-CN";
    public event EventHandler? LanguageChanged;

    public LocalizationService(LogService log) => _log = log;

    public string this[string key] =>
        _strings.TryGetValue(key, out var value) ? value : key;

    public string Format(string key, string fallback, params object[] args)
    {
        var template = _strings.TryGetValue(key, out var value) ? value : fallback;
        try { return string.Format(CultureInfo.CurrentCulture, template, args); }
        catch { return template; }
    }

    public void Apply(string language)
    {
        if (Languages.All(l => l.Code != language)) language = "zh-CN";
        var dict = Load(language);
        var app = Application.Current;
        if (app is null) return;

        if (_current is not null)
            app.Resources.MergedDictionaries.Remove(_current);

        _current = new ResourceDictionary();
        foreach (var (key, value) in dict)
            _current[key] = value;
        app.Resources.MergedDictionaries.Insert(0, _current);

        _strings = dict;
        CurrentLanguage = language;
        var culture = CultureInfo.GetCultureInfo(language);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;

        _log.Info("localization", $"Language set to {language} ({dict.Count} strings)");
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    private Dictionary<string, string> Load(string language)
    {
        var assembly = typeof(LocalizationService).Assembly;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // English is the base table so a missing translation falls back to a readable string.
        LoadInto(result, assembly, "en");
        if (language != "en")
        {
            var suffix = language switch
            {
                "ru" => "ru",
                "zh-CN" => "zh-CN",
                _ => ""
            };
            if (suffix.Length > 0) LoadInto(result, assembly, suffix);
        }
        return result;
    }

    private void LoadInto(Dictionary<string, string> target, System.Reflection.Assembly assembly, string suffix)
    {
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($"Localization.{suffix}.json", StringComparison.OrdinalIgnoreCase));
        if (resource is null)
        {
            _log.Warn("localization", "Embedded language file missing: " + suffix);
            return;
        }

        try
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                       ?? new Dictionary<string, string>();
            foreach (var (key, value) in dict) target[key] = value;
        }
        catch (Exception ex)
        {
            _log.Error("localization", ex.Message);
        }
    }

    public string LanguageName(string code) =>
        Languages.FirstOrDefault(l => l.Code == code)?.NativeName ?? code;
}
