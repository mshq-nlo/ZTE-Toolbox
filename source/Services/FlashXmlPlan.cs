using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ZteToolbox.Services;

public sealed record FlashXmlFile(string Path, int Index, bool IsPatch);

public sealed record FlashImageHash(int Lun, string Label, string FileName, long Length, string Sha256);

/// <summary>
/// Strictly selected rawprogram/patch XML files for one Firehose session.
/// Only the exact names rawprogramN.xml and patchN.xml are accepted; everything
/// else (rawprogram_unsparse, rawprogram_WIPE_PARTITIONS, rawprogram_BLANK_GPT,
/// ...) is reported and never sent to the phone.
/// </summary>
public sealed class FlashXmlPlan
{
    public string Folder { get; }
    public IReadOnlyList<FlashXmlFile> Files { get; }
    public IReadOnlyList<string> Ignored { get; }

    internal FlashXmlPlan(string folder, IReadOnlyList<FlashXmlFile> files, IReadOnlyList<string> ignored)
    {
        Folder = folder;
        Files = files;
        Ignored = ignored;
    }

    /// <summary>Relative names in rawprogram0, patch0, rawprogram1, patch1 order.</summary>
    public string SendXmlArgument => string.Join(',', Files.Select(f => Path.GetFileName(f.Path)));

    public void ValidateForMemory(string memory)
    {
        var expected = EdlStorage.SectorSize(memory);
        foreach (var file in Files.Where(f => !f.IsPatch))
        {
            var document = Load(file.Path);
            foreach (var program in document.Descendants("program"))
            {
                var name = (string?)program.Attribute("filename");
                if (string.IsNullOrWhiteSpace(name)) continue;

                var sectorAttribute = program.Attribute("SECTOR_SIZE_IN_BYTES");
                if (sectorAttribute is null || !int.TryParse(sectorAttribute.Value, out var sectorSize))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: a <program> element has no valid SECTOR_SIZE_IN_BYTES.");

                if (sectorSize != expected)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: SECTOR_SIZE_IN_BYTES is {sectorSize}, but {memory} requires {expected}.");
            }
        }
    }

    /// <summary>
    /// Hashes every image referenced by the selected rawprogram files. The report is
    /// written by the caller before the EDL session is opened, so a package cannot be
    /// flashed without a durable record of exactly which bytes were sent.
    /// </summary>
    public async Task<IReadOnlyList<FlashImageHash>> ComputeImageHashesAsync(CancellationToken ct)
    {
        var hashes = new List<FlashImageHash>();
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Files.Where(f => !f.IsPatch))
        {
            var document = Load(file.Path);
            foreach (var program in document.Descendants("program"))
            {
                var name = (string?)program.Attribute("filename");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var full = Path.GetFullPath(Path.Combine(Folder, name));
                if (!cache.TryGetValue(full, out var sha))
                {
                    await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 1024 * 1024, useAsync: true);
                    sha = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                    cache[full] = sha;
                }
                var label = (string?)program.Attribute("label") ?? Path.GetFileName(name);
                var info = new FileInfo(full);
                hashes.Add(new FlashImageHash(file.Index, label, name, info.Length, sha));
            }
        }
        return hashes;
    }

    internal static XDocument Load(string path)
    {
        try
        {
            return XDocument.Load(path, LoadOptions.None);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not parse {Path.GetFileName(path)}: {ex.Message}", ex);
        }
    }
}

public static partial class FlashXmlPlanner
{
    [GeneratedRegex(@"^rawprogram(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawProgramRegex();

    [GeneratedRegex(@"^patch(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PatchRegex();

    /// <summary>
    /// Selects the XML set. When <paramref name="requireAllLuns"/> is true a UFS package
    /// must contain rawprogram0..5, and eMMC/SPI NOR must contain rawprogram0.
    /// </summary>
    public static FlashXmlPlan Build(string folder, string memory, bool requireAllLuns)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        folder = ResolveXmlFolder(folder);

        var ignored = new List<string>();
        var rawPrograms = new SortedDictionary<int, string>();
        var patches = new SortedDictionary<int, string>();

        foreach (var file in Directory.GetFiles(folder, "*.xml", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            var raw = RawProgramRegex().Match(name);
            if (raw.Success)
            {
                var index = int.Parse(raw.Groups[1].Value);
                if (rawPrograms.TryAdd(index, file)) continue;
                ignored.Add(name);
                continue;
            }

            var patch = PatchRegex().Match(name);
            if (patch.Success)
            {
                var index = int.Parse(patch.Groups[1].Value);
                if (patches.TryAdd(index, file)) continue;
                ignored.Add(name);
                continue;
            }

            ignored.Add(name);
        }

        if (rawPrograms.Count == 0)
            throw new InvalidOperationException(
                "No rawprogramN.xml files were found in the selected folder (only the folder itself is searched).");

        var isUfs = EdlStorage.Normalize(memory) == EdlStorage.Ufs;
        if (requireAllLuns)
        {
            var required = isUfs ? Enumerable.Range(0, 6) : [0];
            var missing = required.Where(i => !rawPrograms.ContainsKey(i)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException(
                    "The firmware package is incomplete: missing " +
                    string.Join(", ", missing.Select(i => $"rawprogram{i}.xml")) + ".");
        }
        else if (!rawPrograms.ContainsKey(0))
        {
            throw new InvalidOperationException("The backup does not contain rawprogram0.xml.");
        }

        var files = new List<FlashXmlFile>();
        foreach (var index in rawPrograms.Keys)
        {
            files.Add(new FlashXmlFile(rawPrograms[index], index, IsPatch: false));
            if (patches.TryGetValue(index, out var patchFile))
                files.Add(new FlashXmlFile(patchFile, index, IsPatch: true));
        }

        foreach (var patch in patches.Where(p => !rawPrograms.ContainsKey(p.Key)))
            ignored.Add(Path.GetFileName(patch.Value));

        var plan = new FlashXmlPlan(Path.GetFullPath(folder), files, ignored
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList());

        ValidateFiles(plan);
        return plan;
    }
    private static string ResolveXmlFolder(string folder)
    {
        var full = Path.GetFullPath(folder);
        if (HasRawProgramZero(full)) return full;

        var candidates = Directory.GetDirectories(full)
            .Where(HasRawProgramZero)
            .ToList();
        if (candidates.Count == 1) return candidates[0];

        throw new InvalidOperationException(candidates.Count == 0
            ? "rawprogram0.xml was not found in the selected folder or in exactly one subfolder."
            : "rawprogram0.xml was found in several subfolders. Select the correct firmware folder explicitly.");
    }

    private static bool HasRawProgramZero(string folder) =>
        Directory.GetFiles(folder, "*.xml", SearchOption.TopDirectoryOnly)
            .Any(f => RawProgramRegex().Match(Path.GetFileName(f)) is { Success: true } match
                      && match.Groups[1].Value == "0");

    private static void ValidateFiles(FlashXmlPlan plan)
    {
        var root = Path.TrimEndingDirectorySeparator(plan.Folder) + Path.DirectorySeparatorChar;
        foreach (var file in plan.Files)
        {
            var document = FlashXmlPlan.Load(file.Path);
            if (document.Descendants("erase").Any())
                throw new InvalidOperationException(
                    $"{Path.GetFileName(file.Path)} contains an <erase> element. Refusing to flash because it can wipe the GPT.");

            if (file.IsPatch) continue;
            var ranges = new Dictionary<int, List<(long Start, long End, string Label)>>();
            foreach (var program in document.Descendants("program"))
            {
                var name = (string?)program.Attribute("filename");
                var label = (string?)program.Attribute("label") ?? name ?? "?";
                var startText = (string?)program.Attribute("start_sector");
                var countText = (string?)program.Attribute("num_partition_sectors");
                var lunText = (string?)program.Attribute("physical_partition_number");
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(startText)
                    && string.IsNullOrWhiteSpace(countText)) continue;

                if (string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has no filename.");
                var isBackupGpt = label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase);
                var symbolicStart = isBackupGpt && startText is not null
                    && Regex.IsMatch(startText, @"^\s*NUM_DISK_SECTORS\s*-\s*\d+\s*\.?\s*$",
                        RegexOptions.CultureInvariant);
                var hasStart = long.TryParse(startText, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var start);
                if (!hasStart && !symbolicStart)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid start_sector.");
                if (hasStart && start < 0)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has a negative start_sector.");
                if (!long.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
                    || count < 0)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid num_partition_sectors.");
                var lun = file.Index;
                if (!string.IsNullOrWhiteSpace(lunText)
                    && (!int.TryParse(lunText, NumberStyles.Integer, CultureInfo.InvariantCulture, out lun)
                        || lun < 0 || lun > 5))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid physical_partition_number.");
                if (lun != file.Index)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> belongs to LUN {lun}, " +
                        $"but the file is rawprogram{file.Index}.xml.");

                var full = Path.GetFullPath(Path.Combine(plan.Folder, name));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)} refers to a file outside the firmware folder: {name}");
                if (!File.Exists(full))
                    throw new FileNotFoundException(
                        $"{Path.GetFileName(file.Path)} requires {name}, but the file is missing.", full);

                var sectorSize = ExpectedSectorSize(program, file.Path);
                var capacity = count * sectorSize;
                var fileSize = new FileInfo(full).Length;
                var isGptImage = label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase)
                                 || label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase);
                if (!isGptImage && !EdlService.IsSparse(full) && fileSize > capacity)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: {name} is {fileSize} bytes, larger than " +
                        $"the {capacity}-byte range for '{label}'.");
                if (count > 0 && hasStart)
                {
                    if (start > long.MaxValue - count)
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: '{label}' sector range overflows.");
                    if (!ranges.TryGetValue(lun, out var list))
                    {
                        list = new List<(long, long, string)>();
                        ranges[lun] = list;
                    }
                    list.Add((start, start + count, label));
                }
            }

            foreach (var (lun, list) in ranges)
            {
                list.Sort((a, b) => a.Start.CompareTo(b.Start));
                for (var i = 1; i < list.Count; i++)
                {
                    var previous = list[i - 1];
                    var current = list[i];
                    if (current.Start < previous.End)
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: overlapping ranges on LUN {lun}: " +
                            $"'{previous.Label}' and '{current.Label}'.");
                }
            }
        }
    }

    private static int ExpectedSectorSize(XElement program, string xmlPath)
    {
        var attribute = program.Attribute("SECTOR_SIZE_IN_BYTES");
        if (attribute is null || !int.TryParse(attribute.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var size) || size <= 0)
            throw new InvalidOperationException(
                $"{Path.GetFileName(xmlPath)}: a <program> element has no valid SECTOR_SIZE_IN_BYTES.");
        return size;
    }
}
