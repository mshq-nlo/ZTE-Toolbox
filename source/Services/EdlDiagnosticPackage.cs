using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed record DiagnosticFileInfo(string Name, long Size);

public sealed record EdlDiagnosticPreview(
    string SessionDirectory,
    IReadOnlyList<DiagnosticFileInfo> Files,
    string Warning);

/// <summary>
/// Collects the small, non-user-data artifacts from the newest EDL session and
/// app log into a ZIP suitable for support. Partition images are deliberately
/// excluded: only GPT headers/entries, probe output, Sahara output and traces.
/// </summary>
public static class EdlDiagnosticPackage
{
    static EdlDiagnosticPackage()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly string[] AllowedPrefixes =
    [
        "port_trace", "sahara_", "probe_", "gpt_main", "gpt_backup", "configure-", "session.json"
    ];

    private static readonly string[] ToolNames =
    [
        "QSaharaServer.exe", "fh_loader.exe", "qcedlcmdhelper.exe"
    ];

    public static EdlDiagnosticPreview Preview(string workRoot)
    {
        var session = FindLatestSession(workRoot)
                      ?? throw new InvalidOperationException(
                          "No EDL session folder was found. Run an EDL operation first.");
        var files = EnumerateSessionFiles(session)
            .Select(file => new DiagnosticFileInfo(Path.GetFileName(file), new FileInfo(file).Length))
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var warning =
            "The archive contains GPT metadata (partition names, GUIDs, LBA ranges) and device identifiers. " +
            "It does not contain partition images, QCN/NV, IMEI, serial numbers or userdata. " +
            "Review the file list before sharing it.";
        return new EdlDiagnosticPreview(session, files, warning);
    }

    public static string Create(string workRoot, string logDirectory, string destination,
        string? payloadRoot = null, string? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(workRoot)) throw new ArgumentException("Work root is required.", nameof(workRoot));
        if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("Destination is required.", nameof(destination));
        var destinationPath = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(destinationPath)
                     ?? throw new InvalidOperationException("Destination has no directory.");
        Directory.CreateDirectory(parent);
        var session = Preview(workRoot).SessionDirectory;

        var temp = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                var files = new List<ArchiveFile>();
                foreach (var file in EnumerateSessionFiles(session))
                {
                    var name = Path.GetFileName(file);
                    files.Add(AddSanitizedFile(zip, file, "session/" + name));
                }

                if (!string.IsNullOrWhiteSpace(logDirectory) && Directory.Exists(logDirectory))
                {
                    foreach (var log in Directory.EnumerateFiles(logDirectory, "*.log", SearchOption.TopDirectoryOnly)
                                 .OrderByDescending(File.GetLastWriteTimeUtc).Take(2))
                        files.Add(AddSanitizedFile(zip, log, "logs/" + Path.GetFileName(log)));
                }

                var metadata = BuildMetadata(session, files, payloadRoot, appVersion);
                AddText(zip, "session-metadata.json", metadata.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true
                }));
                AddText(zip, "diagnostics.txt", BuildManifest(session, files, metadata));
            }
            File.Move(temp, destinationPath, overwrite: true);
            return destinationPath;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed record ArchiveFile(string Name, long Size, string Sha256);

    private static IEnumerable<string> EnumerateSessionFiles(string session) =>
        Directory.EnumerateFiles(session, "*", SearchOption.TopDirectoryOnly)
            .Where(file => AllowedPrefixes.Any(prefix =>
                Path.GetFileName(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase);

    private static string? FindLatestSession(string workRoot)
    {
        if (!Directory.Exists(workRoot)) return null;
        var sessions = Directory.EnumerateDirectories(workRoot, "edl-*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .ToList();
        return sessions.FirstOrDefault(session => EnumerateSessionFiles(session).Any())
               ?? sessions.FirstOrDefault();
    }

    private static ArchiveFile AddSanitizedFile(ZipArchive zip, string path, string entryName)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 8L * 1024 * 1024)
            return new ArchiveFile(entryName, 0, "skipped");
        var bytes = File.ReadAllBytes(path);
        if (IsTextArtifact(entryName)) bytes = MaskUserBytes(bytes);
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using (var target = entry.Open())
            target.Write(bytes, 0, bytes.Length);
        using var sha = SHA256.Create();
        return new ArchiveFile(entryName, bytes.LongLength, Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant());
    }

    private static bool IsTextArtifact(string entryName) =>
        entryName.Contains("port_trace", StringComparison.OrdinalIgnoreCase)
        || entryName.Contains("sahara_output", StringComparison.OrdinalIgnoreCase)
        || entryName.Contains("configure-", StringComparison.OrdinalIgnoreCase)
        || entryName.EndsWith("session.json", StringComparison.OrdinalIgnoreCase)
        || entryName.Contains(".log", StringComparison.OrdinalIgnoreCase);

    private static byte[] MaskUserBytes(byte[] data)
    {
        var user = Environment.UserName;
        if (string.IsNullOrWhiteSpace(user)) return data;
        var encodings = new List<Encoding> { new UTF8Encoding(false), Encoding.Unicode };
        foreach (var codePage in new[] { 1251, 866 })
        {
            try { encodings.Add(Encoding.GetEncoding(codePage)); } catch { }
        }
        foreach (var encoding in encodings)
        {
            var needle = encoding.GetBytes(user);
            var replacement = encoding.GetBytes("<user>");
            data = ReplaceBytes(data, needle, replacement);
        }
        return data;
    }

    private static byte[] ReplaceBytes(byte[] data, byte[] needle, byte[] replacement)
    {
        if (needle.Length == 0) return data;
        var index = IndexOf(data, needle, 0);
        if (index < 0) return data;
        var output = new List<byte>(data.Length);
        var cursor = 0;
        while (index >= 0)
        {
            output.AddRange(data.AsSpan(cursor, index - cursor).ToArray());
            output.AddRange(replacement);
            cursor = index + needle.Length;
            index = IndexOf(data, needle, cursor);
        }
        output.AddRange(data.AsSpan(cursor).ToArray());
        return output.ToArray();
    }

    private static int IndexOf(byte[] data, byte[] needle, int start)
    {
        for (var i = start; i <= data.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (data[i + j] == needle[j]) continue;
                match = false;
                break;
            }
            if (match) return i;
        }
        return -1;
    }

    private static void AddText(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var target = entry.Open();
        using var writer = new StreamWriter(target, new UTF8Encoding(false));
        writer.Write(text);
    }

    private static JsonObject BuildMetadata(string session, IReadOnlyList<ArchiveFile> files,
        string? payloadRoot, string? appVersion)
    {
        var sessionJsonPath = Path.Combine(session, "session.json");
        JsonObject sessionNode;
        try
        {
            sessionNode = File.Exists(sessionJsonPath)
                ? JsonNode.Parse(File.ReadAllText(sessionJsonPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            sessionNode = new JsonObject();
        }
        sessionNode["sessionFolder"] = Path.GetFileName(session);

        var sectorSize = sessionNode["sectorSize"]?.GetValue<int>() ?? 4096;
        var tracePath = Path.Combine(session, "port_trace.txt");
        var traceMetrics = ReadTraceMetrics(tracePath);
        var traceReads = ReadTraceReads(tracePath);
        var gpt = new JsonArray();
        foreach (var file in files.Where(file =>
                     Path.GetFileName(file.Name).StartsWith("gpt_", StringComparison.OrdinalIgnoreCase)
                     || Path.GetFileName(file.Name).StartsWith("probe_", StringComparison.OrdinalIgnoreCase)))
        {
            var fileName = Path.GetFileName(file.Name);
            var path = Path.Combine(session, fileName);
            var info = DescribeGptFile(path, sectorSize, fileName);
            if (info is not null) gpt.Add(info);
        }

        var tools = new JsonArray();
        foreach (var tool in EnumerateTools(payloadRoot))
            tools.Add(tool);
        var traceNode = new JsonObject();
        foreach (var pair in traceMetrics)
            traceNode[pair.Key] = pair.Value;

        var sessionFolder = Path.GetFileName(session);
        var folderModel = Regex.Match(sessionFolder,
            @"^edl-(?:firehose-)?(?<model>.+?)-\d{8}-\d{6}-[0-9a-f]{32}$",
            RegexOptions.IgnoreCase);
        var firstRead = traceReads.OfType<JsonObject>().FirstOrDefault();
        var tracePort = traceMetrics.GetValueOrDefault("comPort");
        var traceStorage = traceMetrics.GetValueOrDefault("storage");
        var summary = new JsonObject
        {
            ["model"] = sessionNode["model"]?.GetValue<string>()
                ?? (folderModel.Success ? folderModel.Groups["model"].Value : null),
            ["product"] = sessionNode["product"]?.GetValue<string>()
                ?? (folderModel.Success ? folderModel.Groups["model"].Value : null),
            ["sessionStatus"] = sessionNode["status"]?.DeepClone(),
            ["comPort"] = tracePort is not null ? JsonValue.Create(tracePort) : sessionNode["comPort"]?.DeepClone(),
            ["storage"] = traceStorage is not null ? JsonValue.Create(traceStorage) : sessionNode["storage"]?.DeepClone(),
            ["sectorSize"] = firstRead?["sectorSize"]?.GetValue<long>() ?? sectorSize,
            ["lun"] = firstRead?["lun"]?.GetValue<int>(),
            ["readRange"] = firstRead is null
                ? null
                : new JsonObject
                {
                    ["startLba"] = firstRead["startLba"]?.GetValue<string>(),
                    ["sectorCount"] = firstRead["sectorCount"]?.GetValue<string>()
                }
        };

        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["createdAt"] = DateTimeOffset.Now.ToString("O"),
            ["appVersion"] = appVersion ?? typeof(EdlDiagnosticPackage).Assembly.GetName().Version?.ToString(),
            ["os"] = Environment.OSVersion.VersionString,
            ["session"] = sessionNode,
            ["summary"] = summary,
            ["gpt"] = gpt,
            ["tools"] = tools,
            ["traceMetrics"] = traceNode,
            ["traceReads"] = traceReads,
            ["files"] = new JsonArray(files.Select(file => (JsonNode)new JsonObject
            {
                ["name"] = file.Name,
                ["size"] = file.Size,
                ["sha256"] = file.Sha256
            }).ToArray())
        };
    }

    private static JsonObject? DescribeGptFile(string path, int sectorSize, string name)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var signature = Encoding.ASCII.GetBytes("EFI PART");
            var offset = -1;
            for (var i = 0; i <= bytes.Length - signature.Length; i++)
            {
                if (!bytes.AsSpan(i, signature.Length).SequenceEqual(signature)) continue;
                offset = i;
                break;
            }
            if (offset < 0 || offset % sectorSize != 0) return null;

            GptHeaderInfo header;
            try
            {
                header = GptParser.ReadHeader(bytes, sectorSize);
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["file"] = name,
                    ["fileBytes"] = bytes.Length,
                    ["headerOffsetInBuffer"] = offset,
                    ["valid"] = false,
                    ["error"] = ex.Message
                };
            }

            return new JsonObject
            {
                ["file"] = name,
                ["fileBytes"] = bytes.Length,
                ["headerOffsetInBuffer"] = header.HeaderOffset,
                ["bufferStartLba"] = header.BufferStartLba.ToString(),
                ["headerLba"] = header.CurrentLba.ToString(),
                ["alternateLba"] = header.AlternateLba.ToString(),
                ["partitionEntryLba"] = header.PartitionEntryLba.ToString(),
                ["entryCount"] = header.EntryCount,
                ["entrySize"] = header.EntrySize,
                ["entrySectors"] = header.EntrySectors,
                ["entriesOffsetInBuffer"] = header.EntriesOffset,
                ["storedHeaderCrc"] = $"0x{header.StoredHeaderCrc:x8}",
                ["computedHeaderCrc"] = $"0x{header.ComputedHeaderCrc:x8}",
                ["headerCrcValid"] = header.HeaderCrcValid,
                ["storedEntriesCrc"] = $"0x{header.StoredEntriesCrc:x8}",
                ["computedEntriesCrc"] = $"0x{header.ComputedEntriesCrc:x8}",
                ["entriesCrcValid"] = header.EntriesValid
            };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["file"] = name, ["valid"] = false, ["error"] = ex.Message };
        }
    }

    private static Dictionary<string, string> ReadTraceMetrics(string tracePath)
    {
        var metrics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(tracePath)) return metrics;
        var pattern = new Regex(@"^(?<key>[A-Za-z][A-Za-z0-9_]*)=(?<value>.+)$", RegexOptions.Compiled);
        foreach (var line in File.ReadLines(tracePath))
        {
            var match = pattern.Match(line.Trim());
            if (match.Success && !metrics.ContainsKey(match.Groups["key"].Value))
                metrics[match.Groups["key"].Value] = match.Groups["value"].Value.Trim();
        }
        var text = string.Join("\n", File.ReadLines(tracePath).Take(200));
        var port = Regex.Match(text, @"--port=.{0,8}COM(?<value>\d+)");
        if (port.Success) metrics["comPort"] = port.Groups["value"].Value;
        var storage = Regex.Match(text, @"--memoryname=(?<value>[A-Za-z0-9_]+)");
        if (storage.Success) metrics["storage"] = storage.Groups["value"].Value;
        return metrics;
    }

    private static JsonArray ReadTraceReads(string tracePath)
    {
        var result = new JsonArray();
        if (!File.Exists(tracePath)) return result;
        var pattern = new Regex(
            "<read\\b[^>]*SECTOR_SIZE_IN_BYTES=\"(?<size>\\d+)\"[^>]*physical_partition_number=\"(?<lun>\\d+)\"[^>]*start_sector=\"(?<start>\\d+)\"[^>]*num_partition_sectors=\"(?<count>\\d+)\"",
            RegexOptions.Compiled);
        foreach (Match match in pattern.Matches(File.ReadAllText(tracePath)))
        {
            if (result.Count >= 32) break;
            result.Add(new JsonObject
            {
                ["sectorSize"] = long.Parse(match.Groups["size"].Value),
                ["lun"] = int.Parse(match.Groups["lun"].Value),
                ["startLba"] = match.Groups["start"].Value,
                ["sectorCount"] = match.Groups["count"].Value
            });
        }
        return result;
    }

    private static IEnumerable<JsonObject> EnumerateTools(string? payloadRoot)
    {
        if (string.IsNullOrWhiteSpace(payloadRoot) || !Directory.Exists(payloadRoot))
            yield break;
        foreach (var name in ToolNames)
        {
            var path = Directory.EnumerateFiles(payloadRoot, name, SearchOption.AllDirectories).FirstOrDefault();
            if (path is null) continue;
            var info = new JsonObject
            {
                ["name"] = Path.GetFileName(path),
                ["sha256"] = HashFile(path)
            };
            try
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                info["fileVersion"] = version.FileVersion;
                info["productVersion"] = version.ProductVersion;
            }
            catch { }
            yield return info;
        }
    }

    private static string BuildManifest(string session, IReadOnlyList<ArchiveFile> files, JsonObject metadata)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ZTE Toolbox EDL diagnostic package");
        builder.AppendLine("Created: " + DateTimeOffset.Now.ToString("O"));
        builder.AppendLine("Session folder: " + MaskUser(Path.GetFileName(session)));
        builder.AppendLine("This archive contains no partition images, QCN/NV, IMEI, serial numbers or userdata.");
        builder.AppendLine();
        builder.AppendLine("Files:");
        foreach (var file in files)
            builder.AppendLine($"  {file.Name}  {file.Size} bytes  sha256={file.Sha256}");
        builder.AppendLine();
        builder.AppendLine(metadata.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return builder.ToString();
    }

    private static string HashFile(string path)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static string MaskUser(string value)
    {
        var user = Environment.UserName;
        return string.IsNullOrWhiteSpace(user) ? value : value.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
    }
}
