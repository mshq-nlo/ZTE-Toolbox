using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed record FlashXmlFile(string Path, int Index, bool IsPatch);

public sealed record FlashImageHash(int Lun, string Label, string FileName, long Length,
    string Sha256, ulong StartSector, ulong SectorCount, int SectorSize, bool Sparse,
    bool SymbolicStart);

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

    public async Task<IReadOnlyList<FlashImageHash>> ComputeImageHashesAsync(
        CancellationToken ct, IReadOnlyList<PartitionTable>? tables = null)
    {
        var hashes = new List<FlashImageHash>();
        foreach (var program in EnumeratePrograms())
        {
            var full = ResolveImagePath(program.File, program.Name);
            var sha = await HashAsync(full, ct);
            var info = new FileInfo(full);
            var start = program.Start;
            if (program.SymbolicStart && tables is not null)
            {
                var table = tables.FirstOrDefault(t => t.Lun == program.File.Index)
                            ?? throw new InvalidOperationException(
                                $"{Path.GetFileName(program.File.Path)}: {program.Label} uses a " +
                                $"symbolic start_sector, but LUN {program.File.Index} has no live GPT.");
                if (program.Count != table.BackupGptSectors)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(program.File.Path)}: {program.Label} covers " +
                        $"{program.Count} sectors, but the live backup GPT has {table.BackupGptSectors}.");
                start = table.BackupGptStart;
            }
            hashes.Add(new FlashImageHash(program.File.Index, program.Label, program.Name,
                info.Length, sha, start, program.Count, program.SectorSize,
                EdlService.IsSparse(full), program.SymbolicStart));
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
        var normalized = EdlStorage.Normalize(memory);
        var sectorSize = EdlStorage.SectorSize(memory);
        var primarySectors = normalized == EdlStorage.Emmc ? 34ul : 6ul;
        var maximumLun = normalized == EdlStorage.Emmc ? 0 : 5;
        var byLun = tables.ToDictionary(t => t.Lun);
        foreach (var file in Files)
        {
            var xmlName = Path.GetFileName(file.Path);
            if (file.Index < 0 || file.Index > maximumLun)
                throw new InvalidOperationException(
                    $"{xmlName} targets LUN {file.Index}, which is not a supported {normalized} LUN. " +
                    "Refusing to flash.");
            if (!byLun.TryGetValue(file.Index, out var table))
                throw new InvalidOperationException(
                    $"{xmlName} targets LUN {file.Index}, but that LUN has no readable GPT.");

            var programs = EnumeratePrograms(file).ToList();
            ValidateGptPrograms(file, programs, table, normalized, primarySectors, sectorSize);
            var packageGpt = LoadPackageGpt(file, programs, sectorSize);

            foreach (var program in programs)
            {
                if (program.SectorSize != sectorSize)
                    throw new InvalidOperationException(
                        $"{xmlName}: SECTOR_SIZE_IN_BYTES is {program.SectorSize}, but {memory} requires {sectorSize}.");

                var label = program.Label;
                if (label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
                {
                    if (packageGpt is not null)
                    {
                        var diskLastLba = table.BackupGptStart + table.BackupGptSectors - 1;
                        if (packageGpt.Primary.Header.AlternateLba != diskLastLba)
                            throw new InvalidDataException(
                                $"{xmlName}: the package GPT describes a disk ending at LBA " +
                                $"{packageGpt.Primary.Header.AlternateLba}, but the live backup GPT ends at " +
                                $"LBA {diskLastLba}. Refusing to flash.");
                    }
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

                if (packageGpt is not null)
                {
                    var packagePartition = packageGpt.Primary.Partitions.FirstOrDefault(p =>
                        p.Name.Equals(label, StringComparison.OrdinalIgnoreCase));
                    if (packagePartition is null)
                        throw new InvalidDataException(
                            $"{xmlName}: partition '{label}' is not declared in the package GPT that this " +
                            $"same package writes to LUN {table.Lun}. Refusing to flash.");
                    if (program.Start != packagePartition.FirstLba
                        || program.Count != packagePartition.SectorCount)
                        throw new InvalidDataException(
                            $"{xmlName}: partition '{label}' targets sectors " +
                            $"{program.Start}..{program.Start + program.Count - 1}, but the package GPT " +
                            $"declares {packagePartition.FirstLba}..{packagePartition.LastLba}. Refusing to flash.");
                }
            }
        }
    }

    private void ValidateGptPrograms(FlashXmlFile file, IReadOnlyList<ProgramTarget> programs,
        PartitionTable table, string normalizedMemory, ulong primarySectors, int sectorSize)
    {
        var xmlName = Path.GetFileName(file.Path);
        ProgramTarget? primary = null;
        ProgramTarget? backup = null;
        foreach (var program in programs)
        {
            if (program.Label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase))
            {
                if (primary is not null)
                    throw new InvalidDataException($"{xmlName}: duplicate PrimaryGPT programs.");
                primary = program;
            }
            else if (program.Label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
            {
                if (backup is not null)
                    throw new InvalidDataException($"{xmlName}: duplicate BackupGPT programs.");
                backup = program;
            }
        }

        if (primary is null && backup is null) return;
        if (primary is null || backup is null)
            throw new InvalidDataException(
                $"{xmlName}: a GPT update must provide both PrimaryGPT and BackupGPT images. " +
                "Refusing to write only one half of the partition table.");

        if (primary.SymbolicStart || primary.Start != 0 || primary.Count != primarySectors)
            throw new InvalidOperationException(
                $"{xmlName}: PrimaryGPT on LUN {table.Lun} must target start 0 with {primarySectors} sectors " +
                $"(found symbolic={primary.SymbolicStart}, start={primary.Start}, count={primary.Count}).");
        if (!backup.SymbolicStart)
            throw new InvalidOperationException(
                $"{xmlName}: BackupGPT on LUN {table.Lun} must use the NUM_DISK_SECTORS-N. address form.");
        if (backup.Count == 0 || backup.Start == 0)
            throw new InvalidOperationException(
                $"{xmlName}: BackupGPT on LUN {table.Lun} has a zero sector offset or count.");
        if (backup.Start != backup.Count || backup.Count != table.BackupGptSectors)
            throw new InvalidOperationException(
                $"{xmlName}: BackupGPT on LUN {table.Lun} uses NUM_DISK_SECTORS-{backup.Start}. with count " +
                $"{backup.Count}, but the last {table.BackupGptSectors} sectors are the only valid backup GPT " +
                "location. Refusing to flash.");

        ValidateGptImageLength(primary, primarySectors, sectorSize, table, isPrimary: true);
        ValidateGptImageLength(backup, table.BackupGptSectors, sectorSize, table, isPrimary: false);
    }

    private void ValidateGptImageLength(ProgramTarget program, ulong expectedSectors, int sectorSize,
        PartitionTable table, bool isPrimary)
    {
        var full = ResolveImagePath(program.File, program.Name);
        var expected = checked((long)expectedSectors * sectorSize);
        var info = new FileInfo(full);
        if (info.Length != expected)
            throw new InvalidDataException(
                $"{Path.GetFileName(program.File.Path)}: {program.Name} is {info.Length} bytes, but " +
                $"{program.Label} on LUN {table.Lun} requires exactly {expected} bytes " +
                $"({expectedSectors} sectors x {sectorSize}). Refusing to flash.");
    }

    private PackageGpt? LoadPackageGpt(FlashXmlFile file, IReadOnlyList<ProgramTarget> programs, int sectorSize)
    {
        var xmlName = Path.GetFileName(file.Path);
        var primaryPrograms = programs
            .Where(p => p.Label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase)).ToList();
        var backupPrograms = programs
            .Where(p => p.Label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase)).ToList();
        if (primaryPrograms.Count == 0 && backupPrograms.Count == 0) return null;
        if (primaryPrograms.Count != 1 || backupPrograms.Count != 1)
            throw new InvalidDataException(
                $"{xmlName}: the package must contain exactly one PrimaryGPT and one BackupGPT image.");
        var primaryPath = ResolveImagePath(file, primaryPrograms[0].Name);
        var backupPath = ResolveImagePath(file, backupPrograms[0].Name);
        var primary = ReadGptImage(primaryPath, sectorSize, isPrimary: true, xmlName);
        var backup = ReadGptImage(backupPath, sectorSize, isPrimary: false, xmlName);
        ValidateGptPair(primary, backup, xmlName);
        return new PackageGpt(primary, backup);
    }

    internal static GptImage ReadGptImage(string path, int sectorSize, bool isPrimary, string xmlName)
    {
        var fileName = Path.GetFileName(path);
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"{xmlName}: could not read GPT image {fileName}: {ex.Message}", ex);
        }

        var expectedHeader = isPrimary ? sectorSize : data.Length - sectorSize;
        if (data.Length < sectorSize * 2 || expectedHeader < 0)
            throw new InvalidDataException($"{fileName} is too short to be a GPT image.");
        var headerOffset = GptParser.FindHeaderOffset(data, sectorSize);
        if (headerOffset != expectedHeader)
            throw new InvalidDataException(
                $"{fileName} is not a complete {(isPrimary ? "primary" : "backup")} GPT image: " +
                $"the header was found at byte {headerOffset}, expected {expectedHeader}.");

        var validation = GptParser.ValidateCrc(data, sectorSize);
        if (!validation.HeaderCrcValid)
            throw new InvalidDataException($"{fileName}: GPT header CRC is invalid.");
        if (!validation.EntriesValid)
            throw new InvalidDataException($"{fileName}: GPT partition entry CRC is invalid.");

        List<GptPartition> partitions;
        try
        {
            partitions = GptParser.ParseValidated(data, sectorSize);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{fileName} is not a valid GPT image: {ex.Message}", ex);
        }

        var headerSize = BitConverter.ToUInt32(data, headerOffset + 12);
        if (headerSize < 92 || headerSize > sectorSize || headerOffset + headerSize > data.Length)
            throw new InvalidDataException($"{fileName}: unsupported GPT header size.");
        var header = new GptHeader(
            BitConverter.ToUInt64(data, headerOffset + 24),
            BitConverter.ToUInt64(data, headerOffset + 32),
            BitConverter.ToUInt64(data, headerOffset + 40),
            BitConverter.ToUInt64(data, headerOffset + 48),
            new Guid(data.AsSpan(headerOffset + 56, 16)),
            BitConverter.ToUInt64(data, headerOffset + 72),
            BitConverter.ToUInt32(data, headerOffset + 80),
            BitConverter.ToUInt32(data, headerOffset + 84));
        return new GptImage(header, partitions);
    }

    internal static void ValidateGptPair(GptImage primary, GptImage backup, string xmlName)
    {
        var p = primary.Header;
        var b = backup.Header;
        if (p.DiskGuid != b.DiskGuid)
            throw new InvalidDataException(
                $"{xmlName}: PrimaryGPT and BackupGPT carry different disk GUIDs.");
        if (p.EntryCount != b.EntryCount || p.EntrySize != b.EntrySize
            || p.FirstUsable != b.FirstUsable || p.LastUsable != b.LastUsable)
            throw new InvalidDataException(
                $"{xmlName}: PrimaryGPT and BackupGPT describe different partition layouts.");
        if (p.CurrentLba != 1 || b.AlternateLba != 1 || p.AlternateLba != b.CurrentLba)
            throw new InvalidDataException(
                $"{xmlName}: PrimaryGPT and BackupGPT headers are not a primary/backup pair of one disk.");
        if (primary.Partitions.Count != backup.Partitions.Count)
            throw new InvalidDataException(
                $"{xmlName}: PrimaryGPT and BackupGPT contain a different number of partitions.");
        for (var i = 0; i < primary.Partitions.Count; i++)
        {
            var left = primary.Partitions[i];
            var right = backup.Partitions[i];
            if (left.Index != right.Index
                || !left.Name.Equals(right.Name, StringComparison.Ordinal)
                || left.TypeGuid != right.TypeGuid
                || left.UniqueGuid != right.UniqueGuid
                || left.FirstLba != right.FirstLba
                || left.LastLba != right.LastLba
                || left.Attributes != right.Attributes)
                throw new InvalidDataException(
                    $"{xmlName}: PrimaryGPT and BackupGPT disagree at partition '{left.Name}' " +
                    $"(index {left.Index}). Refusing to flash an inconsistent partition table.");
        }
    }

    private IEnumerable<ProgramTarget> EnumeratePrograms(FlashXmlFile? only = null)
    {
        foreach (var file in Files)
        {
            if (only is not null && !ReferenceEquals(only, file)) continue;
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
                if (symbolic && !label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(file.Path)}: <program label=\"{label}\"> uses a symbolic " +
                        "start_sector, but only BackupGPT may use NUM_DISK_SECTORS-N.");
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

    internal string ResolveImagePath(FlashXmlFile file, string name)
    {
        if (Path.IsPathRooted(name))
            throw new InvalidDataException(
                $"{Path.GetFileName(file.Path)} uses an absolute image path: {name}");
        var full = Path.GetFullPath(Path.Combine(Folder, name));
        EnsureInsideFirmware(Path.GetFileName(file.Path), name, full);
        if (!File.Exists(full))
            throw new FileNotFoundException(
                $"{Path.GetFileName(file.Path)} requires {name}, but the file is missing.", full);
        return full;
    }

    private string ResolveRelative(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Folder, relative));
        EnsureInsideFirmware("A preflight path", relative, full);
        return full;
    }

    /// <summary>
    /// Rejects lexical escapes and every symlink/junction/reparse point that resolves
    /// outside the firmware package, including links on intermediate segments.
    /// </summary>
    private void EnsureInsideFirmware(string source, string name, string full)
    {
        var root = ResolveRealPath(Folder);
        var real = ResolveRealPath(full);
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!real.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"{source} refers to a file outside the firmware folder " +
                $"(a path or symlink escapes the package): {name}");
    }

    private static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return full;
        var current = root;
        foreach (var segment in full[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(candidate)
                ? new DirectoryInfo(candidate)
                : new FileInfo(candidate);
            if (!info.Exists)
            {
                current = candidate;
                continue;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true)
                             ?? throw new InvalidDataException(
                                 $"Cannot resolve reparse point '{candidate}'. Refusing to use it.");
                var targetFull = Path.IsPathRooted(target.FullName)
                    ? target.FullName
                    : Path.Combine(Path.GetDirectoryName(candidate) ?? current, target.FullName);
                current = Path.GetFullPath(targetFull);
            }
            else
            {
                current = candidate;
            }
        }
        return current;
    }

    private string Relative(string full) =>
        Path.GetRelativePath(Folder, full).Replace('\\', '/');

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    internal static bool TryReadSymbolicStart(string text, out ulong offset)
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

    internal sealed record GptHeader(
        ulong CurrentLba,
        ulong AlternateLba,
        ulong FirstUsable,
        ulong LastUsable,
        Guid DiskGuid,
        ulong EntryLba,
        uint EntryCount,
        uint EntrySize);

    internal sealed record GptImage(GptHeader Header, IReadOnlyList<GptPartition> Partitions);

    private sealed record PackageGpt(GptImage Primary, GptImage Backup);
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

        ValidateFiles(plan, memory);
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

    private static void ValidateFiles(FlashXmlPlan plan, string memory)
    {
        var normalized = EdlStorage.Normalize(memory);
        var knownStorage = normalized is EdlStorage.Ufs or EdlStorage.Emmc;
        var expectedPrimary = normalized == EdlStorage.Emmc ? 34ul : 6ul;
        var expectedBackup = normalized == EdlStorage.Emmc ? 33ul : 5ul;

        foreach (var file in plan.Files)
        {
            var xmlName = Path.GetFileName(file.Path);
            var document = FlashXmlPlan.Load(file.Path);
            if (document.Descendants("erase").Any())
                throw new InvalidOperationException(
                    $"{xmlName} contains an <erase> element. Refusing to flash because it can wipe the GPT.");

            var ranges = new Dictionary<int, List<(ulong Start, ulong End, string Label)>>();
            FlashXmlPlan.GptImage? primaryGpt = null;
            FlashXmlPlan.GptImage? backupGpt = null;
            string? primaryImage = null;
            string? backupImage = null;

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
                        $"{xmlName}: <program label=\"{label}\"> has no filename.");

                var isPrimaryGpt = label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase);
                var isBackupGpt = label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase);
                var symbolicStart = FlashXmlPlan.TryReadSymbolicStart(startText ?? "", out var symbolicOffset);
                ulong start;
                if (symbolicStart)
                    start = symbolicOffset;
                else if (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                             out start))
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> has an invalid start_sector.");
                if (!ulong.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> has an invalid num_partition_sectors.");
                if (count == 0)
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> has a zero num_partition_sectors.");

                var lun = file.Index;
                if (!string.IsNullOrWhiteSpace(lunText)
                    && (!int.TryParse(lunText, NumberStyles.Integer, CultureInfo.InvariantCulture, out lun)
                        || lun < 0 || lun > 5))
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> has an invalid physical_partition_number.");
                if (lun != file.Index)
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> belongs to LUN {lun}, " +
                        $"but the file is rawprogram{file.Index}.xml.");
                if (normalized == EdlStorage.Emmc && file.Index != 0)
                    throw new InvalidOperationException(
                        $"{xmlName}: eMMC has a single GPT LUN 0, but this file targets LUN {file.Index}.");

                var full = plan.ResolveImagePath(file, name);
                var info = new FileInfo(full);
                if (info.Length == 0)
                    throw new InvalidDataException(
                        $"{xmlName}: {name} is an empty image. Refusing to flash.");
                var sectorSize = ExpectedSectorSize(program, file.Path);
                if (knownStorage && sectorSize != EdlStorage.SectorSize(normalized))
                    throw new InvalidOperationException(
                        $"{xmlName}: SECTOR_SIZE_IN_BYTES is {sectorSize}, but {normalized} requires " +
                        $"{EdlStorage.SectorSize(normalized)}.");

                if (isPrimaryGpt)
                {
                    if (symbolicStart)
                        throw new InvalidOperationException(
                            $"{xmlName}: PrimaryGPT cannot use a symbolic start_sector.");
                    if (start != 0)
                        throw new InvalidOperationException(
                            $"{xmlName}: PrimaryGPT must target start sector 0.");
                    if (knownStorage && count != expectedPrimary)
                        throw new InvalidOperationException(
                            $"{xmlName}: PrimaryGPT has {count} sectors, but {normalized} requires " +
                            $"{expectedPrimary}.");
                    if (primaryGpt is not null)
                        throw new InvalidDataException($"{xmlName}: duplicate PrimaryGPT programs.");
                    ValidateDeclaredGptSize(xmlName, name, info, count, sectorSize, label,
                        isPrimary: true);
                    primaryImage = name;
                    primaryGpt = FlashXmlPlan.ReadGptImage(full, sectorSize, isPrimary: true, xmlName);
                    continue;
                }

                if (isBackupGpt)
                {
                    if (!symbolicStart)
                        throw new InvalidOperationException(
                            $"{xmlName}: BackupGPT must use the NUM_DISK_SECTORS-N. address form.");
                    if (symbolicOffset == 0)
                        throw new InvalidOperationException(
                            $"{xmlName}: BackupGPT has a zero NUM_DISK_SECTORS offset.");
                    if (symbolicOffset != count)
                        throw new InvalidOperationException(
                            $"{xmlName}: BackupGPT uses NUM_DISK_SECTORS-{symbolicOffset}. with count " +
                            $"{count}; the offset must equal the number of backup sectors.");
                    if (knownStorage && count != expectedBackup)
                        throw new InvalidOperationException(
                            $"{xmlName}: BackupGPT has {count} sectors, but {normalized} requires " +
                            $"{expectedBackup}.");
                    if (backupGpt is not null)
                        throw new InvalidDataException($"{xmlName}: duplicate BackupGPT programs.");
                    ValidateDeclaredGptSize(xmlName, name, info, count, sectorSize, label,
                        isPrimary: false);
                    backupImage = name;
                    backupGpt = FlashXmlPlan.ReadGptImage(full, sectorSize, isPrimary: false, xmlName);
                    continue;
                }

                if (symbolicStart)
                    throw new InvalidOperationException(
                        $"{xmlName}: <program label=\"{label}\"> uses a symbolic start_sector, " +
                        "but only BackupGPT may use NUM_DISK_SECTORS-N.");
                if (start > ulong.MaxValue - count)
                    throw new InvalidOperationException(
                        $"{xmlName}: '{label}' sector range overflows.");
                if (!ranges.TryGetValue(lun, out var list))
                {
                    list = [];
                    ranges[lun] = list;
                }
                list.Add((start, start + count, label));

                long capacity;
                try
                {
                    capacity = checked((long)count * sectorSize);
                }
                catch (OverflowException ex)
                {
                    throw new InvalidOperationException(
                        $"{xmlName}: '{label}' sector count overflows.", ex);
                }
                if (EdlService.IsSparse(full))
                {
                    var expanded = SparseImage.GetExpandedSize(full);
                    if (expanded <= 0)
                        throw new InvalidDataException(
                            $"{xmlName}: {name} expands to an empty sparse image.");
                    if (expanded > capacity)
                        throw new InvalidOperationException(
                            $"{xmlName}: {name} expands to {expanded} bytes, larger than " +
                            $"the {capacity}-byte range for '{label}'.");
                }
                else if (info.Length > capacity)
                {
                    throw new InvalidOperationException(
                        $"{xmlName}: {name} is {info.Length} bytes, larger than " +
                        $"the {capacity}-byte range for '{label}'.");
                }
            }

            if ((primaryGpt is null) != (backupGpt is null))
                throw new InvalidDataException(
                    $"{xmlName}: a GPT update must provide both PrimaryGPT and BackupGPT images " +
                    $"(missing {(primaryGpt is null ? primaryImage ?? "PrimaryGPT" : backupImage ?? "BackupGPT")}).");
            if (primaryGpt is not null && backupGpt is not null)
                FlashXmlPlan.ValidateGptPair(primaryGpt, backupGpt, xmlName);

            foreach (var (lun, list) in ranges)
            {
                list.Sort((a, b) => a.Start.CompareTo(b.Start));
                for (var i = 1; i < list.Count; i++)
                {
                    if (list[i].Start < list[i - 1].End)
                        throw new InvalidOperationException(
                            $"{xmlName}: overlapping ranges on LUN {lun}: " +
                            $"'{list[i - 1].Label}' and '{list[i].Label}'.");
                }
            }
        }
    }

    private static void ValidateDeclaredGptSize(string xmlName, string name, FileInfo info,
        ulong count, int sectorSize, string label, bool isPrimary)
    {
        long expected;
        try
        {
            expected = checked((long)count * sectorSize);
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException($"{xmlName}: {label} size overflows.", ex);
        }
        if (info.Length != expected)
            throw new InvalidDataException(
                $"{xmlName}: {name} is {info.Length} bytes, but {label} requires exactly {expected} bytes " +
                $"({count} sectors x {sectorSize}). Refusing to flash.");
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
