using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ZteToolbox.Services;

public sealed record FlashXmlFile(string Path, int Index, bool IsPatch);

public sealed record FlashImageHash(int Lun, string Label, string FileName, long Length, string Sha256);

public sealed record FlashFileHash(string RelativePath, long Length, string Sha256);

public sealed record FlashPlanSnapshot(
    IReadOnlyList<FlashFileHash> XmlFiles,
    IReadOnlyList<FlashFileHash> Images);

/// <summary>
/// Strictly selected rawprogram XML files for one Firehose session. Only the exact
/// names rawprogramN.xml are accepted. patchN.xml is rejected until a verified
/// patch parser exists; everything else is reported and never sent to the phone.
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

    public string SendXmlArgument => string.Join(',', Files.Select(f => Path.GetFileName(f.Path)));

    public void ValidateForMemory(string memory)
    {
        var expected = EdlStorage.SectorSize(memory);
        foreach (var file in Files)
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

    public async Task<IReadOnlyList<FlashImageHash>> ComputeImageHashesAsync(CancellationToken ct)
    {
        var hashes = new List<FlashImageHash>();
        foreach (var program in EnumeratePrograms())
        {
            var full = ResolveImagePath(program.File, program.Name);
            var sha = await HashAsync(full, ct);
            var info = new FileInfo(full);
            hashes.Add(new FlashImageHash(program.File.Index, program.Label, program.Name, info.Length, sha));
        }
        return hashes;
    }

    public async Task<FlashPlanSnapshot> ComputeSnapshotAsync(CancellationToken ct)
    {
        var xml = new List<FlashFileHash>();
        foreach (var file in Files.OrderBy(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase))
        {
            var info = new FileInfo(file.Path);
            xml.Add(new FlashFileHash(Relative(file.Path), info.Length, await HashAsync(file.Path, ct)));
        }

        var images = new Dictionary<string, FlashFileHash>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in EnumeratePrograms())
        {
            var full = ResolveImagePath(program.File, program.Name);
            if (images.ContainsKey(full)) continue;
            var info = new FileInfo(full);
            images[full] = new FlashFileHash(Relative(full), info.Length, await HashAsync(full, ct));
        }
        return new FlashPlanSnapshot(xml, images.Values.ToList());
    }

    public async Task VerifySnapshotAsync(FlashPlanSnapshot snapshot, CancellationToken ct)
    {
        ValidateExactXmlSet();
        foreach (var expected in snapshot.XmlFiles)
        {
            var path = ResolveRelative(expected.RelativePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != expected.Length
                || !(await HashAsync(path, ct)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The firmware XML changed after preflight: {expected.RelativePath}. Refusing to write.");
        }
        foreach (var expected in snapshot.Images)
        {
            var path = ResolveRelative(expected.RelativePath);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != expected.Length
                || !(await HashAsync(path, ct)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The firmware image changed after preflight: {expected.RelativePath}. Refusing to write.");
        }
    }

    public void ValidateExactXmlSet()
    {
        var selected = Files.Select(f => Path.GetFileName(f.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.GetFiles(Folder, "*.xml", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!FlashXmlPlanner.IsRawProgramName(name)) continue;
            if (!selected.Contains(name))
                throw new InvalidDataException(
                    $"Unexpected firmware XML is present: {name}. The package changed after preflight.");
        }
    }

    public void ValidateAgainstGpt(IReadOnlyList<PartitionTable> tables, string memory)
    {
        if (tables.Count == 0)
            throw new InvalidOperationException("No live GPT is available; refusing to flash.");
        var sectorSize = EdlStorage.SectorSize(memory);
        var byLun = tables.ToDictionary(t => t.Lun);
        foreach (var program in EnumeratePrograms())
        {
            if (!byLun.TryGetValue(program.File.Index, out var table))
                throw new InvalidOperationException(
                    $"{Path.GetFileName(program.File.Path)} targets LUN {program.File.Index}, " +
                    "but that LUN has no readable GPT.");
            if (program.SectorSize != table.Partitions.FirstOrDefault()?.SectorSize
                && program.SectorSize != sectorSize)
                throw new InvalidOperationException(
                    $"{Path.GetFileName(program.File.Path)}: sector size does not match the live GPT.");

            var label = program.Label;
            if (label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase))
            {
                var count = memory == EdlStorage.Emmc ? 34ul : 6ul;
                if (program.Start != 0 || program.Count != count)
                    throw new InvalidOperationException(
                        $"PrimaryGPT on LUN {table.Lun} must target start 0 with {count} sectors.");
                continue;
            }
            if (label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
            {
                if (!program.SymbolicStart)
                    throw new InvalidOperationException(
                        $"BackupGPT on LUN {table.Lun} must use NUM_DISK_SECTORS-N. address form.");
                if (program.Count != table.BackupGptSectors)
                    throw new InvalidOperationException(
                        $"BackupGPT on LUN {table.Lun} has {program.Count} sectors, " +
                        $"but the live backup GPT occupies {table.BackupGptSectors}.");
                continue;
            }

            var partition = table.Partitions.FirstOrDefault(p =>
                p.Name.Equals(label, StringComparison.OrdinalIgnoreCase));
            if (partition is null)
                throw new InvalidOperationException(
                    $"Package partition '{label}' does not exist on LUN {table.Lun}. Refusing to flash.");
            if (program.Start != partition.StartSector || program.Count != partition.SectorCount)
                throw new InvalidOperationException(
                    $"Package partition '{label}' targets LUN {table.Lun} sectors " +
                    $"{program.Start}..{program.Start + program.Count - 1}, but the live GPT has " +
                    $"{partition.StartSector}..{partition.EndSector}. Refusing to flash.");
        }
    }

    private IEnumerable<ProgramTarget> EnumeratePrograms()
    {
        foreach (var file in Files)
        {
            var document = Load(file.Path);
            foreach (var program in document.Descendants("program"))
            {
                var name = (string?)program.Attribute("filename");
                var startText = (string?)program.Attribute("start_sector") ?? "";
                var countText = (string?)program.Attribute("num_partition_sectors");
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(startText)
                    && string.IsNullOrWhiteSpace(countText)) continue;
                if (string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: a <program> element has no filename.");
                var label = (string?)program.Attribute("label");
                if (string.IsNullOrWhiteSpace(label))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program filename=\"{name}\"> has no label.");
                var symbolic = TryReadSymbolicStart(startText, out var symbolicOffset);
                if (!symbolic
                    && (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid start_sector.");
                if (!ulong.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid num_partition_sectors.");
                var start = symbolic ? symbolicOffset : ulong.Parse(startText, CultureInfo.InvariantCulture);
                yield return new ProgramTarget(file, label, name, start, count, symbolic,
                    FlashXmlPlanner.ExpectedSectorSize(program, file.Path));
            }
        }
    }

    private string ResolveImagePath(FlashXmlFile file, string name)
    {
        if (Path.IsPathRooted(name))
            throw new InvalidDataException(
                $"{Path.GetFileName(file.Path)} uses an absolute image path: {name}");
        var full = Path.GetFullPath(Path.Combine(Folder, name));
        var root = Path.TrimEndingDirectorySeparator(Folder) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"{Path.GetFileName(file.Path)} refers to a file outside the firmware folder: {name}");
        if (!File.Exists(full))
            throw new FileNotFoundException(
                $"{Path.GetFileName(file.Path)} requires {name}, but the file is missing.", full);
        return full;
    }

    private string ResolveRelative(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Folder, relative));
        var root = Path.TrimEndingDirectorySeparator(Folder) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A preflight path escapes the firmware folder: " + relative);
        return full;
    }

    private string Relative(string full) =>
        Path.GetRelativePath(Folder, full).Replace('\\', '/');

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private static bool TryReadSymbolicStart(string text, out ulong offset)
    {
        offset = 0;
        var match = Regex.Match(text, @"^\s*NUM_DISK_SECTORS\s*-\s*(\d+)\s*\.?\s*$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        return match.Success && ulong.TryParse(match.Groups[1].Value, out offset);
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

    private sealed record ProgramTarget(
        FlashXmlFile File,
        string Label,
        string Name,
        ulong Start,
        ulong Count,
        bool SymbolicStart,
        int SectorSize);
}

public static partial class FlashXmlPlanner
{
    [GeneratedRegex(@"^rawprogram(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawProgramRegex();

    [GeneratedRegex(@"^patch(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PatchRegex();

    public static bool IsRawProgramName(string name) => RawProgramRegex().IsMatch(name);

    public static FlashXmlPlan Build(string folder, string memory, bool requireAllLuns)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        folder = ResolveXmlFolder(folder);

        var ignored = new List<string>();
        var rawPrograms = new SortedDictionary<int, string>();

        foreach (var file in Directory.GetFiles(folder, "*.xml", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            var raw = RawProgramRegex().Match(name);
            if (raw.Success)
            {
                var index = int.Parse(raw.Groups[1].Value);
                if (!rawPrograms.TryAdd(index, file))
                    throw new InvalidDataException("Duplicate XML selector: " + name);
                continue;
            }
            if (PatchRegex().IsMatch(name))
                throw new InvalidOperationException(
                    $"{name} is a Firehose patch XML. Patch XML is disabled until every operation, " +
                    "LUN and sector range can be verified. Remove it or use a package without patch XML.");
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

        var files = rawPrograms
            .Select(pair => new FlashXmlFile(pair.Value, pair.Key, IsPatch: false))
            .ToList();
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
        var candidates = Directory.GetDirectories(full).Where(HasRawProgramZero).ToList();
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

            var ranges = new Dictionary<int, List<(ulong Start, ulong End, string Label)>>();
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
                var symbolicStart = startText is not null
                    && Regex.IsMatch(startText, @"^\s*NUM_DISK_SECTORS\s*-\s*\d+\s*\.?\s*$",
                        RegexOptions.CultureInvariant);
                if (!symbolicStart
                    && (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid start_sector.");
                if (!ulong.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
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
                if (Path.IsPathRooted(name) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)} refers to a file outside the firmware folder: {name}");
                if (!File.Exists(full))
                    throw new FileNotFoundException(
                        $"{Path.GetFileName(file.Path)} requires {name}, but the file is missing.", full);

                var sectorSize = ExpectedSectorSize(program, file.Path);
                if (count > 0 && !symbolicStart)
                {
                    if (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> has an invalid start_sector.");
                    if (start > ulong.MaxValue - count)
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: '{label}' sector range overflows.");
                    if (!ranges.TryGetValue(lun, out var list))
                    {
                        list = [];
                        ranges[lun] = list;
                    }
                    list.Add((start, start + count, label));
                }

                if (!isBackupGpt && !label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase))
                {
                    var capacity = checked((long)count * sectorSize);
                    var fileSize = new FileInfo(full).Length;
                    if (EdlService.IsSparse(full))
                    {
                        var expanded = SparseImage.GetExpandedSize(full);
                        if (expanded > capacity)
                            throw new InvalidOperationException(
                                $"{Path.GetFileName(file.Path)}: {name} expands to {expanded} bytes, larger than " +
                                $"the {capacity}-byte range for '{label}'.");
                    }
                    else if (fileSize > capacity)
                    {
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: {name} is {fileSize} bytes, larger than " +
                            $"the {capacity}-byte range for '{label}'.");
                    }
                }
            }

            foreach (var (lun, list) in ranges)
            {
                list.Sort((a, b) => a.Start.CompareTo(b.Start));
                for (var i = 1; i < list.Count; i++)
                {
                    if (list[i].Start < list[i - 1].End)
                        throw new InvalidOperationException(
                            $"{Path.GetFileName(file.Path)}: overlapping ranges on LUN {lun}: " +
                            $"'{list[i - 1].Label}' and '{list[i].Label}'.");
                }
            }
        }
    }

    internal static int ExpectedSectorSize(XElement program, string xmlPath)
    {
        var attribute = program.Attribute("SECTOR_SIZE_IN_BYTES");
        if (attribute is null || !int.TryParse(attribute.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var size) || size <= 0)
            throw new InvalidOperationException(
                $"{Path.GetFileName(xmlPath)}: a <program> element has no valid SECTOR_SIZE_IN_BYTES.");
        return size;
    }
}
