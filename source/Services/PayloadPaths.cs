using System.IO;

namespace ZteToolbox.Services;

public sealed class PayloadPaths
{
    public string Root { get; }
    public string ToolsDirectory { get; }
    public string ResDirectory { get; }
    public string AndroidDirectory { get; }
    public string OtherDirectory { get; }
    public string PicturesDirectory { get; }
    public string DriversDirectory { get; }
    public string ModelsFile { get; }
    public string MagiskApk { get; }
    public string WorkDirectory { get; }
    public string BackupRoot { get; set; }

    public PayloadPaths(SettingsService settings)
    {
        Root = FindPayloadRoot()
            ?? EmbeddedPayload.TryExtract()
            ?? throw new DirectoryNotFoundException(
                "The bundled payload folder was not found. Keep the 'payload' folder next to " +
                "ZteToolbox.exe, or use the single-file build that embeds the payload.");

        ToolsDirectory = Path.Combine(Root, "tools");
        ResDirectory = Path.Combine(Root, "res");
        AndroidDirectory = Path.Combine(Root, "android");
        OtherDirectory = Path.Combine(Root, "other");
        PicturesDirectory = Path.Combine(Root, "pic");
        DriversDirectory = Path.Combine(Root, "drivers");
        ModelsFile = Path.Combine(Root, "db", "dev.csv");
        MagiskApk = Path.Combine(Root, "Magisk29.0.apk");
        WorkDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZteToolbox", "work");
        Directory.CreateDirectory(WorkDirectory);
        BackupRoot = settings.Current.BackupFolder;
        Directory.CreateDirectory(BackupRoot);
    }

    private static string? FindPayloadRoot()
    {
        var candidates = new List<string>();
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        candidates.Add(Path.Combine(baseDir, "payload"));
        candidates.Add(baseDir);

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "payload"));
            candidates.Add(Path.Combine(dir.FullName, "ZteToolbox", "payload"));
        }

        candidates.Add(Path.Combine(Environment.CurrentDirectory, "payload"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "ZteToolbox", "payload"));

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(candidate, "tools", "adb.exe"))
                && Directory.Exists(Path.Combine(candidate, "res")))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    public string Tool(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(ToolsDirectory, fileName),
            Path.Combine(ToolsDirectory, "scrcpy", fileName),
            Path.Combine(AndroidDirectory, fileName),
            Path.Combine(OtherDirectory, fileName)
        };
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        throw new FileNotFoundException($"Bundled tool not found: {fileName}", fileName);
    }

    public string ModelDirectory(string product) => Path.Combine(ResDirectory, product);

    public string? ProgrammerPath(string product)
    {
        var path = Path.Combine(ModelDirectory(product), "devprg");
        if (File.Exists(path) || Directory.Exists(path)) return path;
        return null;
    }

    public string NewWorkDirectory(string prefix)
    {
        var safePrefix = string.Concat(prefix.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        var path = Path.Combine(WorkDirectory,
            $"{safePrefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public string CreateBackupFolder(string product)
    {
        Directory.CreateDirectory(BackupRoot);
        var path = Path.Combine(BackupRoot, $"{product}_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(path);
        return path;
    }
}
