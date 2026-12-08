using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ZteToolbox.Tests")]

namespace ZteToolbox.Services;

internal sealed class PayloadManifestFile
{
    public PayloadManifestFile(string path, long length, string sha256)
    {
        Path = path;
        Length = length;
        Sha256 = sha256;
    }

    public string Path { get; }
    public long Length { get; }
    public string Sha256 { get; }
}

internal sealed class PayloadManifest
{
    public const int CurrentSchema = 1;

    private PayloadManifest(int schema, string? appVersion,
        IReadOnlyList<PayloadManifestFile> files, string hash)
    {
        Schema = schema;
        AppVersion = appVersion;
        Files = files;
        Hash = hash;
    }

    public int Schema { get; }
    public string? AppVersion { get; }
    public IReadOnlyList<PayloadManifestFile> Files { get; }

    /// <summary>SHA-256 over the exact manifest text; used as the cache marker identity.</summary>
    public string Hash { get; }

    public static PayloadManifest Parse(string json, string source)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("The payload manifest '" + source + "' is empty.");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                "The payload manifest '" + source + "' is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(
                    "The payload manifest '" + source + "' must be a JSON object.");

            if (!root.TryGetProperty("schema", out var schemaNode)
                || schemaNode.ValueKind != JsonValueKind.Number
                || !schemaNode.TryGetInt32(out var schema))
                throw new InvalidDataException(
                    "The payload manifest '" + source + "' has no schema version.");
            if (schema != CurrentSchema)
                throw new InvalidDataException(
                    "The payload manifest '" + source + "' uses unsupported schema " + schema + ".");

            string? appVersion = null;
            if (root.TryGetProperty("appVersion", out var versionNode)
                && versionNode.ValueKind != JsonValueKind.Null)
            {
                if (versionNode.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(versionNode.GetString()))
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' has an invalid appVersion.");
                appVersion = versionNode.GetString();
            }

            if (!root.TryGetProperty("files", out var filesNode)
                || filesNode.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException(
                    "The payload manifest '" + source + "' has no files array.");

            var files = new List<PayloadManifestFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in filesNode.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' contains an invalid file entry.");

                if (!item.TryGetProperty("path", out var pathNode)
                    || pathNode.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' has a file entry without a path.");
                var path = EmbeddedPayload.NormalizeRelativePath(pathNode.GetString()!);

                if (!item.TryGetProperty("length", out var lengthNode)
                    || lengthNode.ValueKind != JsonValueKind.Number
                    || !lengthNode.TryGetInt64(out var length)
                    || length < 0)
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' has an invalid length for '" + path + "'.");

                if (!item.TryGetProperty("sha256", out var hashNode)
                    || hashNode.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' has no SHA-256 for '" + path + "'.");
                var hash = (hashNode.GetString() ?? string.Empty).Trim();
                if (hash.Length != 64 || !IsHex(hash))
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' has an invalid SHA-256 for '" + path + "'.");

                if (!seen.Add(path))
                    throw new InvalidDataException(
                        "The payload manifest '" + source + "' lists '" + path + "' more than once.");

                files.Add(new PayloadManifestFile(path, length, hash.ToUpperInvariant()));
            }

            if (files.Count == 0)
                throw new InvalidDataException(
                    "The payload manifest '" + source + "' does not list any files.");

            var identity = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            return new PayloadManifest(schema, appVersion, files, identity);
        }
    }

    private static bool IsHex(string value)
    {
        foreach (var c in value)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }
}

/// <summary>
/// Extracts the payload bundled into the all-in-one executable. The archive is
/// embedded as a managed resource named <c>ZteToolbox.payload.zip</c>; external
/// payload folders still take priority so portable installs keep working.
/// Every archive is verified against an embedded, build-generated manifest
/// (relative path, length and SHA-256) before the <c>.ready</c> marker is written.
/// </summary>
internal static class EmbeddedPayload
{
    private const string ResourceName = "ZteToolbox.payload.zip";
    private const string ManifestResourceName = "ZteToolbox.payload.manifest.json";
    private const string ReadyMarker = ".ready";
    private const string MutexName = "Local\\ZteToolboxPayloadExtract";
    private const int BufferSize = 81920;

    public static string? TryExtract()
    {
        var assembly = typeof(EmbeddedPayload).Assembly;
        using var resource = assembly.GetManifestResourceStream(ResourceName);
        if (resource is null) return null;

        using var manifestResource = assembly.GetManifestResourceStream(ManifestResourceName);
        if (manifestResource is null)
            throw new InvalidDataException(
                "The embedded payload has no manifest. Rebuild with -p:EmbedPayload=true.");

        string manifestText;
        using (var reader = new StreamReader(manifestResource, new UTF8Encoding(false), true))
            manifestText = reader.ReadToEnd();
        var manifest = PayloadManifest.Parse(manifestText, ManifestResourceName);

        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                          ?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "0.0.0.0";
        var tag = SafeName(version);
        var baseDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZteToolbox", "payload");
        return EnsureExtracted(resource, manifest, baseDirectory, tag);
    }

    internal static string EnsureExtracted(Stream zipStream, PayloadManifest manifest,
        string baseDirectory, string tag)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            throw new ArgumentException("A payload cache directory is required.", nameof(baseDirectory));
        tag = SafeName(tag);
        var fullBase = Path.GetFullPath(baseDirectory);
        Directory.CreateDirectory(fullBase);
        var target = Path.Combine(fullBase, tag);
        if (IsCacheReady(target, tag, manifest.Hash)) return target;

        using var mutex = new Mutex(false, MutexName);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromMinutes(10)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new IOException(
                    "Timed out waiting for another instance to extract the payload.");

            if (IsCacheReady(target, tag, manifest.Hash)) return target;

            var temporary = Path.Combine(
                fullBase, tag + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporary);
                ExtractVerified(zipStream, manifest, temporary);
                WriteMarker(temporary, tag, manifest.Hash);
                if (Directory.Exists(target) || File.Exists(target))
                    DeleteCacheSafely(target, fullBase);
                Directory.Move(temporary, target);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(temporary))
                        DeleteCacheSafely(temporary, fullBase);
                }
                catch
                {
                }
            }
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }

        if (!IsCacheReady(target, tag, manifest.Hash))
            throw new InvalidDataException(
                "The embedded payload was extracted, but its verified marker is missing.");
        return target;
    }

    internal static bool IsCacheReady(string target, string tag, string manifestHash)
    {
        try
        {
            var markerPath = Path.Combine(target, ReadyMarker);
            if (!File.Exists(markerPath)) return false;
            using (var document = JsonDocument.Parse(File.ReadAllText(markerPath)))
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (!root.TryGetProperty("schema", out var schemaNode)
                    || schemaNode.ValueKind != JsonValueKind.Number
                    || !schemaNode.TryGetInt32(out var schema)
                    || schema != PayloadManifest.CurrentSchema)
                    return false;
                if (!root.TryGetProperty("tag", out var tagNode)
                    || tagNode.ValueKind != JsonValueKind.String
                    || !string.Equals(tagNode.GetString(), tag, StringComparison.Ordinal))
                    return false;
                if (!root.TryGetProperty("manifest", out var hashNode)
                    || hashNode.ValueKind != JsonValueKind.String
                    || !string.Equals(hashNode.GetString(), manifestHash,
                        StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return File.Exists(Path.Combine(target, "tools", "adb.exe"))
                && Directory.Exists(Path.Combine(target, "res"))
                && File.Exists(Path.Combine(target, "db", "dev.csv"));
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or JsonException
                                   or InvalidOperationException)
        {
            return false;
        }
    }

    internal static string BuildManifestJson(Stream zipStream, string? appVersion = null)
    {
        if (zipStream.CanSeek) zipStream.Position = 0;
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new List<(string Path, long Length, string Sha256)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (IsDirectoryEntry(entry))
            {
                NormalizeDirectoryEntry(entry);
                continue;
            }

            var path = NormalizeEntryPath(entry);
            if (!seen.Add(path))
                throw new InvalidDataException(
                    "The payload archive lists '" + path + "' more than once.");

            using var input = entry.Open();
            using var hasher = SHA256.Create();
            var buffer = new byte[BufferSize];
            long length = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.TransformBlock(buffer, 0, read, null, 0);
                length += read;
            }
            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (entry.Length >= 0 && entry.Length != length)
                throw new InvalidDataException(
                    "The payload archive entry '" + path + "' has an inconsistent length.");
            entries.Add((path, length, Convert.ToHexString(hasher.Hash!)));
        }

        if (entries.Count == 0)
            throw new InvalidDataException("The payload archive does not contain any files.");
        entries.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));

        var builder = new StringBuilder();
        builder.Append("{\"schema\":").Append(PayloadManifest.CurrentSchema);
        if (!string.IsNullOrWhiteSpace(appVersion))
            builder.Append(",\"appVersion\":\"").Append(EscapeJson(appVersion!)).Append('"');
        builder.Append(",\"files\":[");
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append("{\"path\":\"").Append(EscapeJson(entries[i].Path))
                .Append("\",\"length\":").Append(entries[i].Length)
                .Append(",\"sha256\":\"").Append(entries[i].Sha256).Append("\"}");
        }
        builder.Append("]}");
        return builder.ToString();
    }

    private static void ExtractVerified(Stream zipStream, PayloadManifest manifest,
        string destinationRoot)
    {
        if (zipStream.CanSeek) zipStream.Position = 0;
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var expected = new Dictionary<string, PayloadManifestFile>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files) expected.Add(file.Path, file);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (IsDirectoryEntry(entry))
            {
                NormalizeDirectoryEntry(entry);
                continue;
            }

            var path = NormalizeEntryPath(entry);
            if (!seen.Add(path))
                throw new InvalidDataException(
                    "The payload archive lists '" + path + "' more than once.");
            if (!expected.ContainsKey(path))
                throw new InvalidDataException(
                    "The payload archive contains an unexpected file: '" + path + "'.");
        }

        foreach (var file in manifest.Files)
            if (!seen.Contains(file.Path))
                throw new InvalidDataException(
                    "The payload archive is missing the file '" + file.Path + "'.");

        foreach (var entry in archive.Entries)
        {
            if (IsDirectoryEntry(entry)) continue;
            var path = NormalizeEntryPath(entry);
            var file = expected[path];
            var relative = file.Path.Replace('/', Path.DirectorySeparatorChar);
            var fullPath = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            EnsureWithin(destinationRoot, fullPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            ExtractEntry(entry, file, fullPath);
        }
    }

    private static void ExtractEntry(ZipArchiveEntry entry, PayloadManifestFile file,
        string fullPath)
    {
        if (entry.Length >= 0 && entry.Length != file.Length)
            throw new InvalidDataException(
                "The payload file '" + file.Path + "' has length " + entry.Length +
                " but the manifest expects " + file.Length + " bytes.");

        using var input = entry.Open();
        using var output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, BufferSize, FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > file.Length)
                throw new InvalidDataException(
                    "The payload file '" + file.Path + "' is larger than its manifest length.");
            hasher.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }

        if (total != file.Length)
            throw new InvalidDataException(
                "The payload file '" + file.Path + "' has length " + total +
                " but the manifest expects " + file.Length + " bytes.");
        var actual = Convert.ToHexString(hasher.GetHashAndReset());
        if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The payload file '" + file.Path + "' does not match its manifest SHA-256.");
    }

    private static void WriteMarker(string target, string tag, string manifestHash)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = PayloadManifest.CurrentSchema,
            ["tag"] = tag,
            ["manifest"] = manifestHash
        });
        File.WriteAllText(Path.Combine(target, ReadyMarker), json, new UTF8Encoding(false));
    }

    private static void DeleteCacheSafely(string path, string baseDirectory)
    {
        var fullBase = Path.GetFullPath(baseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase)
            || fullPath.Length <= fullBase.Length)
            throw new IOException(
                "Refusing to delete a payload cache outside the owned payload directory: " + fullPath);

        if (File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            var fileInfo = new FileInfo(fullPath);
            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException(
                    "Refusing to delete a reparse point instead of the payload cache: " + fullPath);
            File.Delete(fullPath);
            return;
        }
        if (!Directory.Exists(fullPath)) return;

        var info = new DirectoryInfo(fullPath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(fullPath, recursive: false);
            return;
        }

        foreach (var child in info.EnumerateFileSystemInfos("*",
                     new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         AttributesToSkip = 0,
                         IgnoreInaccessible = false
                     }))
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException(
                    "Refusing to delete the payload cache because it contains a reparse point: " +
                    child.FullName);
        }
        Directory.Delete(fullPath, recursive: true);
    }

    internal static string NormalizeRelativePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidDataException("The payload contains an empty file path.");
        if (raw.IndexOf('\0') >= 0)
            throw new InvalidDataException("The payload path contains a NUL character.");

        var path = raw.Replace('\\', '/');
        if (path.StartsWith("/", StringComparison.Ordinal)
            || Path.IsPathRooted(path)
            || (path.Length >= 2 && path[1] == ':'))
            throw new InvalidDataException("The payload path is rooted: '" + raw + "'.");

        var segments = path.Split('/');
        var normalized = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
                throw new InvalidDataException(
                    "The payload path contains an empty segment: '" + raw + "'.");
            if (segment is "." or "..")
                throw new InvalidDataException(
                    "The payload path escapes its root: '" + raw + "'.");
            if (segment.EndsWith(" ", StringComparison.Ordinal)
                || segment.EndsWith(".", StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The payload path has a trailing dot or space: '" + raw + "'.");
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException(
                    "The payload path contains invalid characters: '" + raw + "'.");
            if (IsReservedDeviceName(segment))
                throw new InvalidDataException(
                    "The payload path uses a reserved device name: '" + raw + "'.");
            normalized.Add(segment);
        }

        if (normalized.Count == 1
            && string.Equals(normalized[0], ReadyMarker, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The payload path uses the reserved cache marker name: '" + raw + "'.");

        return string.Join("/", normalized);
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        var name = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ').ToUpperInvariant();
        if (name is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (name.Length == 4
            && (name.StartsWith("COM", StringComparison.Ordinal)
                || name.StartsWith("LPT", StringComparison.Ordinal))
            && name[3] is >= '1' and <= '9')
            return true;
        return false;
    }

    private static string NormalizeEntryPath(ZipArchiveEntry entry)
    {
        if (IsSymlink(entry))
            throw new InvalidDataException(
                "The payload archive contains a symlink entry: '" + entry.FullName + "'.");
        return NormalizeRelativePath(entry.FullName);
    }

    private static string NormalizeDirectoryEntry(ZipArchiveEntry entry)
    {
        var raw = entry.FullName.TrimEnd('/', '\\');
        if (raw.Length == 0)
            throw new InvalidDataException("The payload archive contains an invalid directory entry.");
        return NormalizeRelativePath(raw);
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry) =>
        entry.FullName.EndsWith("/", StringComparison.Ordinal)
        || entry.FullName.EndsWith("\\", StringComparison.Ordinal);

    private static bool IsSymlink(ZipArchiveEntry entry)
    {
        var mode = (entry.ExternalAttributes >> 16) & 0xF000;
        return mode == 0xA000;
    }

    private static void EnsureWithin(string root, string fullPath)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The payload path escapes the extraction directory: '" + fullPath + "'.");
    }

    private static string EscapeJson(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < ' ') builder.Append("\\u").Append(((int)c).ToString("x4"));
                    else builder.Append(c);
                    break;
            }
        }
        return builder.ToString();
    }

    private static string SafeName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
            builder.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        var name = builder.ToString().Trim('.', ' ');
        return name.Length == 0 ? "payload" : name[..Math.Min(name.Length, 96)];
    }
}
