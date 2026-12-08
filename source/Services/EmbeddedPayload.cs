using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace ZteToolbox.Services;

/// <summary>
/// Extracts the payload bundled into the all-in-one executable. The archive is
/// embedded as a managed resource named <c>ZteToolbox.payload.zip</c>; external
/// payload folders still take priority so portable installs keep working.
/// </summary>
internal static class EmbeddedPayload
{
    private const string ResourceName = "ZteToolbox.payload.zip";
    private const string ReadyMarker = ".ready";

    public static string? TryExtract()
    {
        var assembly = typeof(EmbeddedPayload).Assembly;
        using var resource = assembly.GetManifestResourceStream(ResourceName);
        if (resource is null) return null;

        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                          ?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "0.0.0.0";
        var tag = SafeName(version);
        var baseDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZteToolbox", "payload");
        var target = Path.Combine(baseDirectory, tag);
        if (IsReady(target)) return target;

        Directory.CreateDirectory(baseDirectory);
        using var mutex = new Mutex(false, "Local\\ZteToolboxPayloadExtract");
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromMinutes(10)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new IOException("Timed out waiting for another instance to extract the payload.");

            if (IsReady(target)) return target;

            var temporary = Path.Combine(baseDirectory, tag + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporary);
                using (var archive = new ZipArchive(resource, ZipArchiveMode.Read, leaveOpen: true))
                    archive.ExtractToDirectory(temporary, overwriteFiles: true);
                File.WriteAllText(Path.Combine(temporary, ReadyMarker), tag);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(temporary, target);
            }
            finally
            {
                try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
                catch { }
            }
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }

        if (!IsReady(target))
            throw new InvalidDataException(
                "The embedded payload was extracted, but its expected files are missing.");
        return target;
    }

    private static bool IsReady(string path) =>
        File.Exists(Path.Combine(path, ReadyMarker))
        && File.Exists(Path.Combine(path, "tools", "adb.exe"))
        && Directory.Exists(Path.Combine(path, "res"))
        && File.Exists(Path.Combine(path, "db", "dev.csv"));

    private static string SafeName(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        var name = builder.ToString().Trim('.', ' ');
        return name.Length == 0 ? "payload" : name[..Math.Min(name.Length, 96)];
    }
}
