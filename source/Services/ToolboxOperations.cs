using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed record EdlSession(int Port, string Memory, string WorkDirectory, string ProgrammerPath);

public sealed record PartitionLocation(
    string Name,
    int Lun,
    ulong StartSector,
    ulong SectorCount,
    int SectorSize)
{
    public ulong EndSector => StartSector + SectorCount - 1;
    public long SizeBytes => checked((long)SectorCount * SectorSize);
    public string SizeText => GptPartition.FormatSize(SizeBytes);
}

public sealed record PartitionTable(
    int Lun,
    string GptFile,
    string? BackupGptFile,
    ulong BackupGptStart,
    ulong BackupGptSectors,
    List<PartitionLocation> Partitions);

public sealed class BackupPartitionEntry
{
    public string Name { get; set; } = "";
    public int Lun { get; set; }
    public ulong StartSector { get; set; }
    public ulong SectorCount { get; set; }
    public int SectorSize { get; set; }
    public string File { get; set; } = "";
    public string? Sha256 { get; set; }
}

public sealed class UnlockBackupManifest
{
    public int FormatVersion { get; set; } = 2;
    public string Product { get; set; } = "";
    public string Scheme { get; set; } = "";
    public string Memory { get; set; } = "";
    public int SectorSize { get; set; }
    public string Slot { get; set; } = "";
    public bool AbLayout { get; set; }
    public string BackupFolder { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public bool Completed { get; set; }
    public string LastStep { get; set; } = "";
    public List<string> CompletedSteps { get; set; } = [];
    public int GptLun { get; set; } = -1;
    public int GptSectorSize { get; set; }
    public string? GptOriginalFile { get; set; }
    public string? GptOriginalSha256 { get; set; }
    public string? GptBackupFile { get; set; }
    public string? GptBackupSha256 { get; set; }
    public ulong GptBackupStart { get; set; }
    public ulong GptBackupSectors { get; set; }
    public bool ModifiedGptFlashed { get; set; }
    public bool EraseDataAfterUnlock { get; set; }
    public List<BackupPartitionEntry> Partitions { get; set; } = [];
}

public sealed class PendingRestoreMarker
{
    public string Product { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
}

public sealed class FullBackupManifest
{
    public string Product { get; set; } = "";
    public string Name { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public string Memory { get; set; } = "";
    public string Slot { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public List<string> XmlFiles { get; set; } = [];
    public List<BackupPartitionEntry> Partitions { get; set; } = [];
}

public sealed record BackupProgress(double Percent, string Message);

/// <summary>Result of a variant-flag change: what was read from the phone and what was written.</summary>
public sealed record VariantChangeResult(string PreviousCode, string TargetCode, string BackupFile);

/// <summary>Thrown when the variant currently stored in ztecfg is not listed in the model table.</summary>
public sealed class UnknownVariantException(string code, string backupFile)
    : Exception($"The current variant '{code}' is not listed in variantflag.csv.")
{
    public string Code { get; } = code;
    public string BackupFile { get; } = backupFile;
}

public sealed class ToolboxOperations
{
    private readonly PayloadPaths _paths;
    private readonly LogService _log;
    private readonly AdbService _adb;
    private readonly FastbootService _fastboot;
    private readonly EdlService _edl;
    private readonly GptToolService _gpt;
    private readonly MagiskPatcher _magisk;
    private readonly IProcessRunner _process;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public ToolboxOperations(
        PayloadPaths paths,
        LogService log,
        AdbService adb,
        FastbootService fastboot,
        EdlService edl,
        GptToolService gpt,
        MagiskPatcher magisk,
        IProcessRunner process)
    {
        _paths = paths;
        _log = log;
        _adb = adb;
        _fastboot = fastboot;
        _edl = edl;
        _gpt = gpt;
        _magisk = magisk;
        _process = process;
    }

    public async Task<EdlSession> OpenSessionAsync(ToolboxModel model, int port, string? requestedMemory,
        CancellationToken ct)
    {
        var programmer = _paths.ProgrammerPath(model.Product)
                         ?? throw new FileNotFoundException(
                             $"EDL programmer for {model.Product} is missing. Expected res\\{model.Product}\\devprg.");
        var work = _paths.NewWorkDirectory("edl-" + model.Product);
        var memory = string.IsNullOrWhiteSpace(requestedMemory) || requestedMemory == EdlStorage.Auto
            ? EdlStorage.Normalize(model.StorageType)
            : EdlStorage.Normalize(requestedMemory);
        var resolved = await _edl.PrepareAsync(port, programmer, memory, model.EdlConfigurePlan, work, ct);
        return new EdlSession(port, resolved, work, programmer);
    }

    public async Task SendProgrammerOnlyAsync(ToolboxModel model, int port, CancellationToken ct)
    {
        var programmer = _paths.ProgrammerPath(model.Product)
                         ?? throw new FileNotFoundException($"EDL programmer for {model.Product} is missing.");
        await _edl.SendProgrammerAsync(port, programmer, ct);
    }

    public async Task<List<PartitionTable>> ReadPartitionMapAsync(EdlSession session, CancellationToken ct,
        IProgress<BackupProgress>? progress = null, bool requireValidGpt = true)
    {
        var maxLun = session.Memory.Equals(EdlStorage.Ufs, StringComparison.OrdinalIgnoreCase) ? 6 : 1;
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        var result = new List<PartitionTable>();
        for (var lun = 0; lun < maxLun; lun++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(lun * 100.0 / maxLun, $"Reading GPT LUN {lun}..."));

            byte[] raw;
            string gptFile;
            try
            {
                gptFile = await _edl.ReadGptAsync(session.Port, session.Memory, lun, session.WorkDirectory, ct);
                raw = await File.ReadAllBytesAsync(gptFile, ct);
            }
            catch (Exception ex)
            {
                _log.Warn("edl", $"LUN {lun} is unavailable or could not be read: {ex.Message}");
                continue;
            }

            List<GptPartition> parsed;
            try
            {
                parsed = GptParser.Parse(raw, sectorSize, lun);
            }
            catch (InvalidDataException ex) when (IsMissingGpt(ex))
            {
                _log.Info("edl", $"LUN {lun}: no GPT signature (treated as absent).");
                continue;
            }
            catch (Exception ex)
            {
                if (requireValidGpt)
                    throw new InvalidDataException($"LUN {lun} contains an invalid GPT: {ex.Message}", ex);
                _log.Warn("edl", $"LUN {lun} has an invalid GPT and was skipped: {ex.Message}");
                continue;
            }

            var backupLba = GptParser.ReadAlternateLba(raw, sectorSize);
            var backupSectors = session.Memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase)
                ? 33ul : 5ul;
            var backupStart = backupLba + 1 >= backupSectors ? backupLba + 1 - backupSectors : 0;
            if (backupLba == 0 || backupStart == 0)
                throw new InvalidDataException($"LUN {lun} GPT has no usable backup header location.");

            var backupFile = Path.Combine(session.WorkDirectory, $"gpt_backup{lun}.bin");
            try
            {
                await _edl.ReadSectorsAsync(session.Port, session.Memory, lun, backupStart,
                    (int)backupSectors, backupFile, session.WorkDirectory, ct);
                var backupRaw = await File.ReadAllBytesAsync(backupFile, ct);
                var backupParsed = GptParser.Parse(backupRaw, sectorSize, lun);
                if (!SameLayout(parsed, backupParsed))
                    throw new InvalidDataException(
                        $"LUN {lun}: primary and backup GPT layouts do not match.");
            }
            catch (Exception ex)
            {
                if (requireValidGpt)
                    throw new InvalidDataException(
                        $"LUN {lun}: the backup GPT could not be validated: {ex.Message}", ex);
                _log.Warn("edl", $"LUN {lun}: backup GPT was not validated: {ex.Message}");
                backupFile = "";
            }

            var partitions = parsed.Select(p => new PartitionLocation(
                p.Name, lun, p.FirstLba, p.SectorCount, sectorSize)).ToList();
            result.Add(new PartitionTable(lun, gptFile, string.IsNullOrEmpty(backupFile) ? null : backupFile,
                backupStart, backupSectors, partitions));
            _log.Info("edl", $"LUN {lun}: {partitions.Count} partitions, primary and backup GPT validated.");
        }
        return result;
    }

    private static bool IsMissingGpt(InvalidDataException ex) =>
        ex.Message.Contains("signature not found", StringComparison.OrdinalIgnoreCase);

    private static bool SameLayout(IReadOnlyList<GptPartition> primary, IReadOnlyList<GptPartition> backup)
    {
        if (primary.Count != backup.Count) return false;
        var left = primary.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var right = backup.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < left.Count; i++)
        {
            if (!left[i].Name.Equals(right[i].Name, StringComparison.OrdinalIgnoreCase)
                || left[i].FirstLba != right[i].FirstLba
                || left[i].LastLba != right[i].LastLba
                || left[i].UniqueGuid != right[i].UniqueGuid)
                return false;
        }
        return true;
    }

    public static PartitionLocation? FindPartition(IEnumerable<PartitionTable> tables, params string[] names)
    {
        var all = tables.SelectMany(t => t.Partitions).ToList();
        foreach (var name in names)
        {
            var matches = all.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1)
                throw new InvalidOperationException(
                    $"Partition '{name}' is ambiguous: it exists on LUNs " +
                    string.Join(", ", matches.Select(p => p.Lun).Distinct()) + ".");
            if (matches.Count == 1) return matches[0];
        }
        return null;
    }

    public async Task<string> BackupPartitionAsync(EdlSession session, PartitionLocation partition,
        string folder, string? preferredName, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var fileName = preferredName ?? $"{partition.Name}.img";
        var file = Path.Combine(folder, fileName);
        progress?.Report(new BackupProgress(0, $"Reading {partition.Name} ({partition.SizeText})..."));
        await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
            partition.StartSector, partition.SectorCount, file, session.WorkDirectory, ct);
        _log.Success("backup", $"{partition.Name} -> {file}");
        progress?.Report(new BackupProgress(100, $"{partition.Name} backed up."));
        return file;
    }

    public async Task WritePartitionAsync(EdlSession session, PartitionLocation partition, string image,
        CancellationToken ct)
    {
        if (!File.Exists(image)) throw new FileNotFoundException("Image not found", image);
        var fileSize = new FileInfo(image).Length;
        if (fileSize > partition.SizeBytes && !EdlService.IsSparse(image))
            throw new InvalidOperationException(
                $"Image is larger than partition {partition.Name} ({fileSize} > {partition.SizeBytes} bytes).");

        // Always write the declared partition size. Retrying with a smaller sector count
        // can leave the rest of the partition untouched and was removed intentionally.
        await _edl.WritePartitionAsync(session.Port, session.Memory, partition.Name,
            partition.StartSector, partition.SectorCount, image, partition.Lun, session.WorkDirectory, ct);
    }

    public static FlashXmlPlan BuildFlashPlan(string folder, string memory, bool requireAllLuns) =>
        FlashXmlPlanner.Build(folder, memory, requireAllLuns);

    public async Task FlashXmlFolderAsync(EdlSession session, FlashXmlPlan plan, bool abLayout,
        CancellationToken ct, IProgress<BackupProgress>? progress = null)
    {
        plan.ValidateForMemory(session.Memory);
        foreach (var ignored in plan.Ignored)
            _log.Info("flash", "Ignoring: " + ignored);

        _log.Info("flash",
            $"Flashing {plan.Files.Count} XML file(s) in one Firehose session: {plan.SendXmlArgument}");
        progress?.Report(new BackupProgress(0, $"Flashing {plan.Files.Count} XML file(s)..."));
        await _edl.FlashXmlsAsync(session.Port, session.Memory, plan.Folder,
            plan.Files.Select(f => f.Path).ToList(), session.WorkDirectory, ct);

        // The bootable storage drive must point at the slot with the freshly written
        // boot image. Without it a UFS phone can boot the other (empty) slot.
        await SetBootableStorageDriveAsync(session, abLayout, ct);
        progress?.Report(new BackupProgress(100, "Flashing complete."));
    }

    private async Task SetBootableStorageDriveAsync(EdlSession session, bool abLayout, CancellationToken ct)
    {
        int value;
        if (session.Memory.Equals(EdlStorage.Ufs, StringComparison.OrdinalIgnoreCase))
        {
            if (!abLayout)
            {
                value = 1;
            }
            else
            {
                var slot = await GetCurrentSlotEdlAsync(session, ct)
                    ?? throw new InvalidOperationException(
                        "Unable to determine the active slot from the GPT. setbootablestoragedrive was not sent.");
                value = slot == "a" ? 1 : 2;
                _log.Info("edl", "Active slot after flashing: " + slot);
            }
        }
        else
        {
            value = 0;
        }

        await _edl.SetBootableStorageDriveAsync(session.Port, session.Memory, value,
            session.WorkDirectory, ct);
        _log.Success("edl", "Bootable storage drive set to " + value + ".");
    }

    public async Task<string> ExtractFlashPackageAsync(string archive, CancellationToken ct)
    {
        var work = _paths.NewWorkDirectory("package");
        _log.Info("flash", "Extracting " + archive);
        var result = await _process.RunAsync(_paths.Tool("7z.exe"),
            ["x", "-y", "-aoa", "-o" + work, archive],
            work, "7z", TimeSpan.FromMinutes(20), ct);
        if (!result.Success) throw new InvalidOperationException("Could not extract the firmware package.\n" + result.Combined);
        return work;
    }

    public async Task<FullBackupManifest> BackupAllAsync(EdlSession session, ToolboxModel model, string slot,
        bool includeUserData, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct, progress);
        if (tables.Count == 0) throw new InvalidOperationException("No GPT partitions were readable.");
        var folder = _paths.CreateBackupFolder(model.Product);
        var images = Path.Combine(folder, "images");
        Directory.CreateDirectory(images);
        _log.Info("backup", "Backup folder: " + folder);

        var manifest = new FullBackupManifest
        {
            Product = model.Product,
            Name = model.Name,
            Memory = session.Memory,
            Slot = slot,
            BackupFolder = folder
        };
        var usedImageFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "last_parti", "mindowsesp", "mindowswin", "mindowsdat"
        };
        if (!includeUserData) excluded.Add("userdata");

        var workItems = tables.SelectMany(t => t.Partitions)
            .Where(p => !excluded.Contains(p.Name))
            .ToList();
        var total = workItems.Count;
        var done = 0;
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var gptName = $"gpt_main{table.Lun}.bin";
            File.Copy(table.GptFile, Path.Combine(folder, gptName), overwrite: true);
            if (!string.IsNullOrWhiteSpace(table.BackupGptFile) && File.Exists(table.BackupGptFile))
                File.Copy(table.BackupGptFile, Path.Combine(folder, $"gpt_backup{table.Lun}.bin"), overwrite: true);

            var xml = new XElement("data");
            xml.Add(GptProgram(gptName, table.Lun, session.Memory, primary: true));
            if (File.Exists(Path.Combine(folder, $"gpt_backup{table.Lun}.bin")))
                xml.Add(GptProgram($"gpt_backup{table.Lun}.bin", table.Lun, session.Memory, primary: false));

            foreach (var partition in table.Partitions)
            {
                if (excluded.Contains(partition.Name)) continue;
                ct.ThrowIfCancellationRequested();
                var invalid = Path.GetInvalidFileNameChars();
                var safeName = string.Concat(partition.Name.Select(c => invalid.Contains(c) ? '_' : c));
                var fileName = $"{safeName}.img";
                if (!usedImageFiles.Add(fileName))
                {
                    fileName = $"{safeName}_lun{partition.Lun}.img";
                    var suffix = 2;
                    while (!usedImageFiles.Add(fileName))
                        fileName = $"{safeName}_lun{partition.Lun}_{suffix++}.img";
                }
                var relative = "images/" + fileName;
                var target = Path.Combine(folder, relative);
                done++;
                progress?.Report(new BackupProgress(done * 100.0 / Math.Max(1, total),
                    $"[{done}/{total}] Reading {partition.Name} ({partition.SizeText})..."));
                try
                {
                    await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
                        partition.StartSector, partition.SectorCount, target, session.WorkDirectory, ct);
                    manifest.Partitions.Add(new BackupPartitionEntry
                    {
                        Name = partition.Name,
                        Lun = partition.Lun,
                        StartSector = partition.StartSector,
                        SectorCount = partition.SectorCount,
                        SectorSize = partition.SectorSize,
                        File = relative
                    });
                    xml.Add(new XElement("program",
                        new XAttribute("SECTOR_SIZE_IN_BYTES", partition.SectorSize),
                        new XAttribute("filename", relative),
                        new XAttribute("label", partition.Name),
                        new XAttribute("physical_partition_number", partition.Lun),
                        new XAttribute("start_sector", partition.StartSector),
                        new XAttribute("num_partition_sectors", partition.SectorCount)));
                }
                catch (Exception ex)
                {
                    _log.Error("backup", $"Skipping unreadable partition {partition.Name}: {ex.Message}");
                }
            }

            var xmlPath = Path.Combine(folder, $"rawprogram{table.Lun}.xml");
            SaveXml(xmlPath, xml);
            manifest.XmlFiles.Add(Path.GetFileName(xmlPath));
        }

        WritePartitionXml(folder, session, tables);
        await File.WriteAllTextAsync(Path.Combine(folder, "backup.json"),
            JsonSerializer.Serialize(manifest, JsonOptions), ct);
        _log.Success("backup", "Full backup finished: " + folder);
        progress?.Report(new BackupProgress(100, "Backup complete: " + folder));
        return manifest;
    }

    public async Task RestoreAllAsync(EdlSession session, string backupFolder, bool abLayout,
        IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        // The backup only contains the LUNs that were readable when it was made.
        var plan = FlashXmlPlanner.Build(backupFolder, session.Memory, requireAllLuns: false);
        progress?.Report(new BackupProgress(0, "Restoring backup..."));
        await FlashXmlFolderAsync(session, plan, abLayout, ct, progress);
        progress?.Report(new BackupProgress(100, "Restore complete."));
    }

    public async Task<UnlockBackupManifest> PrepareUnlockAsync(EdlSession session, ToolboxModel model,
        string slot, IProgress<BackupProgress>? progress, CancellationToken ct,
        Action<UnlockBackupManifest>? manifestSaved = null)
    {
        slot = (slot ?? "").Trim().ToLowerInvariant();
        if (model.IsAB && slot is not ("a" or "b"))
            throw new InvalidOperationException(
                "Unable to determine the active slot. Refusing to modify the bootloader without a known slot.");
        if (!model.IsAB) slot = "a";

        var tables = await ReadPartitionMapAsync(session, ct);
        var folder = _paths.CreateBackupFolder(model.Product + "_unlock");
        var manifest = new UnlockBackupManifest
        {
            FormatVersion = 2,
            Product = model.Product,
            Scheme = model.BlPlan,
            Memory = session.Memory,
            SectorSize = EdlStorage.SectorSize(session.Memory),
            Slot = slot,
            AbLayout = model.IsAB,
            BackupFolder = folder,
            EraseDataAfterUnlock = false,
            Completed = false
        };
        _log.Info("unlock", "Safety backup folder: " + folder);

        async Task<BackupPartitionEntry?> SavePartitionAsync(PartitionLocation? p, string label)
        {
            if (p is null) return null;
            var fileName = $"{label}.img";
            var path = Path.Combine(folder, fileName);
            await _edl.ReadPartitionAsync(session.Port, session.Memory, p.Name, p.Lun,
                p.StartSector, p.SectorCount, path, session.WorkDirectory, ct);
            var entry = new BackupPartitionEntry
            {
                Name = p.Name,
                Lun = p.Lun,
                StartSector = p.StartSector,
                SectorCount = p.SectorCount,
                SectorSize = p.SectorSize,
                File = fileName,
                Sha256 = await ComputeSha256Async(path, ct)
            };
            manifest.Partitions.Add(entry);
            _log.Success("unlock", $"Backed up {p.Name} -> {fileName}");
            return entry;
        }

        PartitionLocation? FindForLayout(string suffixed, string plain) => model.IsAB
            ? FindPartition(tables, suffixed)
            : FindPartition(tables, suffixed, plain);

        PartitionLocation? abl = FindForLayout("abl_" + slot, "abl");
        PartitionLocation? boot = FindForLayout(model.BootPartition + "_" + slot, model.BootPartition);
        PartitionLocation? efisp = FindPartition(tables, "efisp");
        PartitionLocation? aboot = FindPartition(tables, "aboot");
        PartitionLocation? fbop = FindPartition(tables, "fbop");
        PartitionLocation? frp = FindPartition(tables, "frp");

        if ((model.BlPlan == "flashabl" || model.BlPlan == "efisp") && abl is null)
            throw new InvalidOperationException("The abl partition was not found. The safety backup cannot be created.");
        if (model.BlPlan == "efisp" && efisp is null)
            throw new InvalidOperationException("This device has no efisp partition.");
        if (model.BlPlan == "special__ailsa_ii" && (aboot is null || fbop is null))
            throw new InvalidOperationException("The aboot/fbop partitions were not found.");
        if (model.BlPlan == "avb" && boot is null)
            throw new InvalidOperationException(
                $"The {model.BootPartition}_{slot} partition was not found.");
        if (model.BlPlanFrp.Equals("y", StringComparison.OrdinalIgnoreCase) && frp is null)
            throw new InvalidOperationException("The frp partition was not found. Refusing to continue without it.");

        if (model.BlPlan == "flashabl" || model.BlPlan == "efisp")
            await SavePartitionAsync(abl, "abl_" + slot);
        if (model.BlPlan == "efisp")
            await SavePartitionAsync(efisp, "efisp");
        if (model.BlPlan == "special__ailsa_ii")
        {
            await SavePartitionAsync(aboot, "aboot");
            await SavePartitionAsync(fbop, "fbop");
        }
        if (model.BlPlanFrp.Equals("y", StringComparison.OrdinalIgnoreCase))
            await SavePartitionAsync(frp, "frp");

        PartitionTable? targetGpt = null;
        if (model.BlPlan == "avb")
        {
            await SavePartitionAsync(boot, model.BootPartition + "_" + slot);
            targetGpt = tables.FirstOrDefault(t => t.Lun == (session.Memory == EdlStorage.Ufs ? 4 : 0))
                        ?? tables.FirstOrDefault();
            if (targetGpt is null) throw new InvalidOperationException("Cannot locate the boot LUN GPT.");

            manifest.GptLun = targetGpt.Lun;
            manifest.GptSectorSize = EdlStorage.SectorSize(session.Memory);
            manifest.GptOriginalFile = $"gpt_original_{targetGpt.Lun}.bin";
            File.Copy(targetGpt.GptFile, Path.Combine(folder, manifest.GptOriginalFile), overwrite: true);
            manifest.GptOriginalSha256 = await ComputeSha256Async(
                Path.Combine(folder, manifest.GptOriginalFile), ct);

            if (string.IsNullOrWhiteSpace(targetGpt.BackupGptFile) || !File.Exists(targetGpt.BackupGptFile))
                throw new InvalidOperationException(
                    "The backup GPT could not be saved. Refusing to modify the GPT before the first write.");
            manifest.GptBackupFile = $"gpt_backup_original_{targetGpt.Lun}.bin";
            File.Copy(targetGpt.BackupGptFile, Path.Combine(folder, manifest.GptBackupFile), overwrite: true);
            manifest.GptBackupSha256 = await ComputeSha256Async(
                Path.Combine(folder, manifest.GptBackupFile), ct);
            manifest.GptBackupStart = targetGpt.BackupGptStart;
            manifest.GptBackupSectors = targetGpt.BackupGptSectors;

            var modifiedPath = Path.Combine(session.WorkDirectory, "gpt_unlock.bin");
            File.Copy(targetGpt.GptFile, modifiedPath, overwrite: true);

            try
            {
                await _gpt.RemovePartitionAsync(modifiedPath, "vbmeta_a", ct);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Could not remove vbmeta_a from the modified GPT. Aborting before any write.", ex);
            }

            try
            {
                await _gpt.RemovePartitionAsync(modifiedPath, "pvmfw_" + slot, ct);
            }
            catch (Exception ex)
            {
                _log.Info("unlock", $"pvmfw_{slot} was not removed from the GPT: {ex.Message}");
            }

            ValidateModifiedGpt(targetGpt.GptFile, modifiedPath, manifest.GptSectorSize, slot);
            _log.Info("unlock", $"Prepared modified GPT for LUN {targetGpt.Lun}.");
        }

        // The manifest and the pending marker must exist before the first write so a
        // crash in the middle of the unlock can always be recovered at the next start.
        manifest.LastStep = "backup-complete";
        SaveUnlockManifest(folder, manifest);
        WritePendingRestore(manifest);
        manifestSaved?.Invoke(manifest);

        progress?.Report(new BackupProgress(10, "Safety backup complete. Flashing unlock files..."));

        async Task WriteStepAsync(PartitionLocation partition, string image, string step)
        {
            await WritePartitionAsync(session, partition, image, ct);
            manifest.LastStep = step;
            manifest.CompletedSteps.Add(step);
            SaveUnlockManifest(folder, manifest);
        }

        switch (model.BlPlan)
        {
            case "flashabl":
            {
                var file = Path.Combine(_paths.ModelDirectory(model.Product), "abl_unlock.elf");
                if (!File.Exists(file)) throw new FileNotFoundException("abl_unlock.elf is missing.", file);
                await WriteStepAsync(abl!, file, "abl_" + slot);
                break;
            }
            case "efisp":
            {
                var ablFile = Path.Combine(_paths.ModelDirectory(model.Product), "abl_unlock.img");
                var gbl = Path.Combine(_paths.OtherDirectory, "8e5gbl", "gbl_unlock.efi");
                if (!File.Exists(ablFile)) throw new FileNotFoundException("abl_unlock.img is missing.", ablFile);
                if (!File.Exists(gbl)) throw new FileNotFoundException("gbl_unlock.efi is missing.", gbl);
                await WriteStepAsync(abl!, ablFile, "abl_" + slot);
                await WriteStepAsync(efisp!, gbl, "efisp");
                break;
            }
            case "special__ailsa_ii":
            {
                var abootFile = Path.Combine(_paths.ModelDirectory(model.Product), "aboot_unlock.mbn");
                var fbopFile = Path.Combine(_paths.ModelDirectory(model.Product), "fbop_unlock.img");
                if (!File.Exists(abootFile) || !File.Exists(fbopFile))
                    throw new FileNotFoundException("Unlock resources are missing for this model.");
                await WriteStepAsync(aboot!, abootFile, "aboot");
                await WriteStepAsync(fbop!, fbopFile, "fbop");
                break;
            }
            case "avb":
            {
                var uefi = GetAvbUefiPath(model.Product);
                var modifiedPath = Path.Combine(session.WorkDirectory, "gpt_unlock.bin");
                await _edl.WriteGptAsync(session.Port, session.Memory, targetGpt!.Lun, modifiedPath,
                    session.WorkDirectory, ct);
                manifest.ModifiedGptFlashed = true;
                manifest.LastStep = "gpt";
                manifest.CompletedSteps.Add("gpt");
                SaveUnlockManifest(folder, manifest);

                var readbackFile = await _edl.ReadGptAsync(session.Port, session.Memory,
                    targetGpt.Lun, session.WorkDirectory, ct);
                ValidateModifiedGpt(targetGpt.GptFile, readbackFile, manifest.GptSectorSize, slot);

                await WriteStepAsync(boot!, uefi, model.BootPartition + "_" + slot);
                break;
            }
            default:
                throw new InvalidOperationException("This unlock scheme is not supported by the native app: " + model.BlPlan);
        }

        if (model.BlPlanFrp.Equals("y", StringComparison.OrdinalIgnoreCase))
        {
            var frpUnlock = Path.Combine(_paths.AndroidDirectory, "frp_unlock.img");
            if (!File.Exists(frpUnlock))
                throw new FileNotFoundException("frp_unlock.img is missing.", frpUnlock);
            await WriteStepAsync(frp!, frpUnlock, "frp");
        }

        manifest.Completed = true;
        manifest.LastStep = "complete";
        SaveUnlockManifest(folder, manifest);
        progress?.Report(new BackupProgress(100, "Unlock files flashed."));
        return manifest;
    }

    public async Task RestoreUnlockBackupAsync(EdlSession session, string backupFolder,
        UnlockBackupManifest manifest, CancellationToken ct)
    {
        var gptOriginal = string.IsNullOrWhiteSpace(manifest.GptOriginalFile)
            ? null : Path.Combine(backupFolder, manifest.GptOriginalFile);
        if (gptOriginal is not null && File.Exists(gptOriginal))
        {
            if (manifest.GptLun < 0)
                throw new InvalidOperationException("The unlock manifest has no GPT LUN.");
            await _edl.WriteGptAsync(session.Port, session.Memory, manifest.GptLun, gptOriginal,
                session.WorkDirectory, ct);
            var gptBackup = string.IsNullOrWhiteSpace(manifest.GptBackupFile)
                ? null : Path.Combine(backupFolder, manifest.GptBackupFile);
            if (gptBackup is not null && File.Exists(gptBackup) && manifest.GptBackupSectors > 0)
            {
                await _edl.WritePartitionAsync(session.Port, session.Memory, "BackupGPT",
                    manifest.GptBackupStart, manifest.GptBackupSectors, gptBackup, manifest.GptLun,
                    session.WorkDirectory, ct);
            }
        }

        // FRP is restored first, matching the original unlock restore order.
        foreach (var entry in manifest.Partitions
                     .OrderBy(e => e.Name.Equals("frp", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            var file = Path.Combine(backupFolder, entry.File);
            if (!File.Exists(file))
                throw new FileNotFoundException(
                    "The unlock backup is incomplete; refusing to finish the restore without " + entry.Name + ".", file);
            await _edl.WritePartitionAsync(session.Port, session.Memory, entry.Name,
                entry.StartSector, entry.SectorCount, file, entry.Lun, session.WorkDirectory, ct);
        }

        if (manifest.AbLayout)
        {
            if (manifest.Slot is not ("a" or "b"))
                throw new InvalidOperationException(
                    "The unlock manifest has no valid slot. The original active slot cannot be restored.");
            await SetSlotEdlAsync(session, manifest.Slot, ct);
        }

        if (manifest.EraseDataAfterUnlock)
        {
            var tables = await ReadPartitionMapAsync(session, ct);
            var misc = FindPartition(tables, "misc")
                       ?? throw new InvalidOperationException("No misc partition was found for the data-wipe flag.");
            var wipe = Path.Combine(_paths.AndroidDirectory, "misc_wipedata.img");
            if (!File.Exists(wipe)) throw new FileNotFoundException("misc_wipedata.img is missing.", wipe);
            await WritePartitionAsync(session, misc, wipe, ct);
        }

        await _edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
        ClearPendingRestore(backupFolder);
        _log.Success("unlock", "Original partitions restored.");
    }

    public string GetAvbUefiPath(string product)
    {
        var (source, cpu) = product switch
        {
            "NP02J" => ("Littlenine", "8gen2"),
            "NX779J" => ("Littlenine", "8gen3"),
            "NX789J" => ("anonymous1", "8e"),
            "NX737J" => ("anonymous1", "8e"),
            "NX733J" => ("anonymous1", "8e"),
            "NX799J" => ("anonymous1", "8e"),
            "NP05J" => ("anonymous1", "8e"),
            _ => throw new InvalidOperationException("No AVB exploit is mapped for " + product)
        };
        var path = Path.Combine(_paths.OtherDirectory, "avbexploit", source, $"uefi_unlock_{cpu}.img");
        if (!File.Exists(path)) throw new FileNotFoundException("AVB unlock image is missing.", path);
        return path;
    }

    public async Task<string?> GetCurrentSlotEdlAsync(EdlSession session, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct);
        foreach (var table in tables)
        {
            var slot = await _gpt.GetCurrentSlotAsync(table.GptFile, ct);
            if (slot is not null) return slot;
        }
        return null;
    }

    public async Task SetSlotEdlAsync(EdlSession session, string slot, CancellationToken ct)
    {
        if (slot is not ("a" or "b")) throw new ArgumentException("Slot must be a or b.");
        var tables = await ReadPartitionMapAsync(session, ct);
        foreach (var table in tables)
        {
            try
            {
                await _gpt.SwitchSlotAsync(table.GptFile, slot, ct);
                await _edl.WriteGptAsync(session.Port, session.Memory, table.Lun, table.GptFile,
                    session.WorkDirectory, ct);
            }
            catch (Exception ex)
            {
                _log.Warn("slot", $"LUN {table.Lun} slot switch skipped: {ex.Message}");
            }
        }
        var value = session.Memory == EdlStorage.Ufs ? (slot == "a" ? 1 : 2) : 0;
        await _edl.SetBootableStorageDriveAsync(session.Port, session.Memory, value,
            session.WorkDirectory, ct);
        _log.Success("slot", "Slot set to " + slot);
    }

    public async Task FlashRecoveryAsync(EdlSession session, ToolboxModel model, string slot,
        string recoveryImage, bool injectIntoBoot, CancellationToken ct)
    {
        if (!File.Exists(recoveryImage)) throw new FileNotFoundException("Recovery image not found", recoveryImage);
        slot = (slot ?? "").Trim().ToLowerInvariant();
        if (model.IsAB && slot is not ("a" or "b"))
            throw new InvalidOperationException(
                "Unable to determine the active slot. Refusing to flash recovery without a known slot.");
        if (!model.IsAB) slot = "";

        var tables = await ReadPartitionMapAsync(session, ct);
        var layout = model.ParLayout.ToLowerInvariant();

        if (injectIntoBoot || layout.StartsWith("ab"))
        {
            var boot = (model.IsAB
                           ? FindPartition(tables, model.BootPartition + "_" + slot)
                           : FindPartition(tables, model.BootPartition))
                       ?? throw new InvalidOperationException("Boot partition not found.");
            var backup = Path.Combine(_paths.BackupRoot, $"{model.Product}_{boot.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
            await BackupPartitionAsync(session, boot, Path.GetDirectoryName(backup)!, Path.GetFileName(backup), null, ct);
            var patched = Path.Combine(session.WorkDirectory, "boot_recovery.img");
            await _magisk.InjectRecoveryAsync(backup, recoveryImage, patched, ct);
            await WritePartitionAsync(session, boot, patched, ct);
            return;
        }

        var recovery = layout.StartsWith("ab")
            ? FindPartition(tables, "recovery_" + slot)
            : FindPartition(tables, "recovery");
        if (recovery is null)
        {
            // Recovery-less devices use boot injection.
            var boot = (model.IsAB
                           ? FindPartition(tables, model.BootPartition + "_" + slot)
                           : FindPartition(tables, model.BootPartition))
                       ?? throw new InvalidOperationException("No recovery or boot partition was found.");
            var backup = Path.Combine(_paths.BackupRoot, $"{model.Product}_{boot.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
            await BackupPartitionAsync(session, boot, Path.GetDirectoryName(backup)!, Path.GetFileName(backup), null, ct);
            var patched = Path.Combine(session.WorkDirectory, "boot_recovery.img");
            await _magisk.InjectRecoveryAsync(backup, recoveryImage, patched, ct);
            await WritePartitionAsync(session, boot, patched, ct);
            return;
        }

        var original = Path.Combine(_paths.BackupRoot,
            $"{model.Product}_{recovery.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        await BackupPartitionAsync(session, recovery, Path.GetDirectoryName(original)!,
            Path.GetFileName(original), null, ct);
        await WritePartitionAsync(session, recovery, recoveryImage, ct);
    }

    public async Task FlashBootAsync(EdlSession session, ToolboxModel model, string bootImage,
        string? slot, CancellationToken ct)
    {
        slot = (slot ?? "").Trim().ToLowerInvariant();
        if (model.IsAB && slot is not ("a" or "b"))
            throw new InvalidOperationException(
                "Unable to determine the active slot. Refusing to flash boot without a known slot.");

        var tables = await ReadPartitionMapAsync(session, ct);
        var partitionName = model.IsAB ? model.BootPartition + "_" + slot : model.BootPartition;
        var boot = FindPartition(tables, partitionName)
                   ?? throw new InvalidOperationException($"Partition {partitionName} not found.");

        if (new FileInfo(bootImage).Length > boot.SizeBytes && !EdlService.IsSparse(bootImage))
            throw new InvalidOperationException(
                $"Image is larger than partition {boot.Name} ({new FileInfo(bootImage).Length} > {boot.SizeBytes} bytes).");

        var backup = Path.Combine(_paths.BackupRoot,
            $"{model.Product}_{boot.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        await BackupPartitionAsync(session, boot, Path.GetDirectoryName(backup)!,
            Path.GetFileName(backup), null, ct);

        await WritePartitionAsync(session, boot, bootImage, ct);
        await VerifyPartitionWriteAsync(session, boot, bootImage, ct);
    }

    private async Task VerifyPartitionWriteAsync(EdlSession session, PartitionLocation partition,
        string image, CancellationToken ct)
    {
        const long verifyLimit = 64L * 1024 * 1024;
        if (partition.SizeBytes > verifyLimit)
        {
            _log.Info("edl", $"Readback verification skipped for {partition.Name}: partition is larger than 64 MB.");
            return;
        }
        if (EdlService.IsSparse(image))
        {
            _log.Info("edl", $"Readback verification skipped for {partition.Name}: sparse image.");
            return;
        }

        var readback = Path.Combine(session.WorkDirectory,
            $"verify_{partition.Name}_{Guid.NewGuid():N}.img");
        try
        {
            await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
                partition.StartSector, partition.SectorCount, readback, session.WorkDirectory, ct);

            var sourceSize = new FileInfo(image).Length;
            var compareLength = Math.Min(sourceSize, partition.SizeBytes);
            var sourceHash = await HashPrefixAsync(image, compareLength, ct);
            var readHash = await HashPrefixAsync(readback, compareLength, ct);
            if (!sourceHash.SequenceEqual(readHash))
                throw new InvalidDataException(
                    $"Readback verification failed for {partition.Name}: SHA256 mismatch.");
            _log.Success("edl", $"Readback verification passed for {partition.Name}.");
        }
        finally
        {
            try { File.Delete(readback); } catch { }
        }
    }

    private static async Task<byte[]> HashPrefixAsync(string file, long length, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        using var sha = SHA256.Create();
        var buffer = new byte[1024 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read == 0) break;
            sha.TransformBlock(buffer, 0, read, null, 0);
            remaining -= read;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!;
    }

    public async Task<PartitionLocation?> GetPartitionAsync(EdlSession session, string name, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct);
        return FindPartition(tables, name);
    }

    public async Task ClearFrpAsync(EdlSession session, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct);
        var frp = FindPartition(tables, "frp")
                  ?? throw new InvalidOperationException("No frp partition was found.");
        var backupFolder = _paths.CreateBackupFolder("frp");
        await BackupPartitionAsync(session, frp, backupFolder, "frp.img", null, ct);
        var empty = Path.Combine(_paths.OtherDirectory, "frp_empty.img");
        if (!File.Exists(empty)) throw new FileNotFoundException("frp_empty.img is missing.", empty);
        await WritePartitionAsync(session, frp, empty, ct);
        _log.Success("tools", "FRP partition cleared.");
    }

    public async Task ClearEfispAsync(EdlSession session, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct);
        var efisp = FindPartition(tables, "efisp")
                    ?? throw new InvalidOperationException("No efisp partition was found.");
        var backupFolder = _paths.CreateBackupFolder("efisp");
        await BackupPartitionAsync(session, efisp, backupFolder, "efisp.img", null, ct);
        var empty = Path.Combine(_paths.OtherDirectory, "8e5gbl", "efisp_empty.img");
        if (!File.Exists(empty)) throw new FileNotFoundException("efisp_empty.img is missing.", empty);
        await WritePartitionAsync(session, efisp, empty, ct);
        _log.Success("tools", "efisp partition cleared.");
    }

    /// <summary>
    /// Applies a "custom variant" (branded firmware edition) to the phone: reads the
    /// <c>ztecfg</c> partition, backs it up, replaces the 32-byte variant identifier at
    /// offset 4320 and writes the partition back. Mirrors menu item 21 of 1.3.1.
    /// </summary>
    public async Task<VariantChangeResult> ChangeVariantFlagAsync(EdlSession session, ToolboxModel model,
        VariantFlagEntry target, IReadOnlyCollection<string>? knownCodes, IProgress<BackupProgress>? progress,
        CancellationToken ct)
    {
        if (target.Bytes.Length != VariantFlagService.FlagLength)
            throw new ArgumentException("The selected variant is not a 32-byte identifier.", nameof(target));

        progress?.Report(new BackupProgress(5, "Reading the partition table..."));
        var tables = await ReadPartitionMapAsync(session, ct);
        var ztecfg = FindPartition(tables, "ztecfg")
                     ?? throw new InvalidOperationException(
                         "This device has no ztecfg partition, so the variant cannot be changed.");

        if (ztecfg.SizeBytes < VariantFlagService.FlagOffset + VariantFlagService.FlagLength)
            throw new InvalidOperationException(
                $"The ztecfg partition is too small ({ztecfg.SizeBytes} bytes) for the variant offset.");

        var workImage = Path.Combine(session.WorkDirectory, "ztecfg.img");
        progress?.Report(new BackupProgress(15, "Reading the ztecfg partition..."));
        await _edl.ReadPartitionAsync(session.Port, session.Memory, ztecfg.Name, ztecfg.Lun,
            ztecfg.StartSector, ztecfg.SectorCount, workImage, session.WorkDirectory, ct);

        var folder = _paths.CreateBackupFolder(model.Product + "_variantflag");
        var backup = Path.Combine(folder, $"ztecfg_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        File.Copy(workImage, backup, overwrite: true);
        _log.Success("variant", "ztecfg backup: " + backup);

        var previous = VariantFlagService.ReadFlag(workImage);
        _log.Info("variant", $"Current variant flag: '{previous}'");

        if (knownCodes is not null && !string.IsNullOrWhiteSpace(previous)
            && !knownCodes.Any(c => c.Equals(previous, StringComparison.OrdinalIgnoreCase)))
            throw new UnknownVariantException(previous, backup);

        progress?.Report(new BackupProgress(70, "Writing the new variant flag..."));
        VariantFlagService.WriteFlag(workImage, target);

        progress?.Report(new BackupProgress(80, "Flashing the ztecfg partition..."));
        await WritePartitionAsync(session, ztecfg, workImage, ct);
        _log.Success("variant", $"Variant changed: '{previous}' -> '{target.Code}'.");

        progress?.Report(new BackupProgress(100, "Variant written. Reboot the phone."));
        return new VariantChangeResult(previous, target.Code, backup);
    }

    public async Task ApplyWipeDataFlagAsync(EdlSession session, CancellationToken ct)
    {
        var tables = await ReadPartitionMapAsync(session, ct);
        var misc = FindPartition(tables, "misc")
                   ?? throw new InvalidOperationException("No misc partition was found.");
        var wipe = Path.Combine(_paths.AndroidDirectory, "misc_wipedata.img");
        if (!File.Exists(wipe)) throw new FileNotFoundException("misc_wipedata.img is missing.", wipe);
        await WritePartitionAsync(session, misc, wipe, ct);
        _log.Success("tools", "Factory reset flag written to misc.");
    }

    private static XElement GptProgram(string fileName, int lun, string memory, bool primary)
    {
        var sectorSize = EdlStorage.SectorSize(memory);
        var sectors = primary ? (memory == EdlStorage.Emmc ? 34 : 6) : (memory == EdlStorage.Emmc ? 33 : 5);
        var start = primary ? "0" : memory == EdlStorage.Emmc ? "NUM_DISK_SECTORS-33." : "NUM_DISK_SECTORS-5.";
        return new XElement("program",
            new XAttribute("SECTOR_SIZE_IN_BYTES", sectorSize),
            new XAttribute("filename", fileName),
            new XAttribute("label", primary ? "PrimaryGPT" : "BackupGPT"),
            new XAttribute("physical_partition_number", lun),
            new XAttribute("start_sector", start),
            new XAttribute("num_partition_sectors", sectors));
    }

    private static void WritePartitionXml(string folder, EdlSession session, List<PartitionTable> tables)
    {
        var doc = new XDocument(
            new XElement("configuration",
                new XElement("parser_instructions",
                    new XElement("SECTOR_SIZE_IN_BYTES", EdlStorage.SectorSize(session.Memory)),
                    new XElement("WRITE_PROTECT_BOUNDARY_IN_KB", 0),
                    new XElement("GROW_LAST_PARTITION_TO_FILL_DISK", "true")),
                tables.Select(t => new XElement("physical_partition",
                    new XAttribute("physical_partition_number", t.Lun),
                    t.Partitions.Select(p => new XElement("partition",
                        new XAttribute("label", p.Name),
                        new XAttribute("start_sector", p.StartSector),
                        new XAttribute("size_in_kb", p.SizeBytes / 1024)))))));
        SaveXml(Path.Combine(folder, "partition.xml"), doc.Root!);
    }

    private static void SaveXml(string file, XElement data)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false)
        };
        using var writer = XmlWriter.Create(file, settings);
        new XDocument(new XDeclaration("1.0", "utf-8", null), data).Save(writer);
    }

    public static void ValidateModifiedGpt(string originalFile, string modifiedFile, int sectorSize, string slot)
    {
        var original = GptParser.Parse(File.ReadAllBytes(originalFile), sectorSize);
        var modifiedBytes = File.ReadAllBytes(modifiedFile);
        ValidateGptBytes(modifiedBytes, sectorSize, requireNoVbmetaA: true);
        var modified = GptParser.Parse(modifiedBytes, sectorSize);

        var comparer = StringComparer.OrdinalIgnoreCase;
        var originalNames = original.Select(p => p.Name).ToHashSet(comparer);
        var modifiedNames = modified.Select(p => p.Name).ToHashSet(comparer);

        if (modifiedNames.Contains("vbmeta_a"))
            throw new InvalidOperationException("The modified GPT still contains vbmeta_a.");

        var allowedRemoved = new[] { "vbmeta_a", "pvmfw_" + slot }.ToHashSet(comparer);
        var missing = originalNames.Except(modifiedNames, comparer)
            .Where(n => !allowedRemoved.Contains(n))
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "The modified GPT lost partitions: " + string.Join(", ", missing));

        var extra = modifiedNames.Except(originalNames, comparer).ToList();
        if (extra.Count > 0)
            throw new InvalidOperationException(
                "The modified GPT contains unexpected partitions: " + string.Join(", ", extra));
    }

    public static void ValidateGptBytes(byte[] data, int sectorSize, bool requireNoVbmetaA)
    {
        var validation = GptParser.ValidateCrc(data, sectorSize);
        if (!validation.HeaderCrcValid || !validation.EntriesValid)
            throw new InvalidDataException(
                $"GPT CRC check failed (header={validation.HeaderCrcValid}, entries={validation.EntriesValid}).");

        var partitions = GptParser.Parse(data, sectorSize);
        if (partitions.Count == 0)
            throw new InvalidDataException("The GPT contains no partitions.");
        if (requireNoVbmetaA && partitions.Any(p => p.Name.Equals("vbmeta_a", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The modified GPT still contains vbmeta_a.");
    }

    public static void ValidateGptReadback(string gptFile, int sectorSize) =>
        ValidateGptBytes(File.ReadAllBytes(gptFile), sectorSize, requireNoVbmetaA: true);

    public static void SaveUnlockManifest(string folder, UnlockBackupManifest manifest) =>
        WriteJsonAtomic(Path.Combine(folder, "unlock-backup.json"), manifest);

    public PendingRestoreMarker? GetPendingRestore()
    {
        var file = Path.Combine(_paths.BackupRoot, "pending-restore.json");
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingRestoreMarker>(File.ReadAllText(file), JsonOptions);
        }
        catch (Exception ex)
        {
            _log.Error("unlock", "Could not read pending-restore.json: " + ex.Message);
            return null;
        }
    }

    public void ClearPendingRestore(string? backupFolder = null)
    {
        var file = Path.Combine(_paths.BackupRoot, "pending-restore.json");
        if (!File.Exists(file)) return;
        if (!string.IsNullOrWhiteSpace(backupFolder))
        {
            var marker = GetPendingRestore();
            if (marker is not null && !string.IsNullOrWhiteSpace(marker.BackupFolder)
                && !PathsEqual(marker.BackupFolder, backupFolder))
                return;
        }

        try
        {
            File.Delete(file);
            _log.Info("unlock", "pending-restore.json removed.");
        }
        catch (Exception ex)
        {
            _log.Error("unlock", "Could not remove pending-restore.json: " + ex.Message);
        }
    }

    private void WritePendingRestore(UnlockBackupManifest manifest)
    {
        var marker = new PendingRestoreMarker
        {
            Product = manifest.Product,
            BackupFolder = manifest.BackupFolder,
            Created = manifest.Created
        };
        WriteJsonAtomic(Path.Combine(_paths.BackupRoot, "pending-restore.json"), marker);
    }

    private static async Task<string> ComputeSha256Async(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }

    private static async Task VerifyBackupFileAsync(string file, long expectedSize, string? expectedSha256,
        string label, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
            throw new InvalidDataException(
                $"{label}: the manifest has no SHA-256. This backup was made by an older version; " +
                "restore is blocked until a verified backup exists.");
        var info = new FileInfo(file);
        if (!info.Exists)
            throw new FileNotFoundException($"{label}: backup file is missing.", file);
        if (expectedSize <= 0 || info.Length != expectedSize)
            throw new InvalidDataException(
                $"{label}: expected {expectedSize} bytes, found {info.Length}.");
        var actual = await ComputeSha256Async(file, ct);
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{label}: SHA-256 mismatch.");
    }

    private static string ResolveBackupPath(string root, string relative, string label)
    {
        if (string.IsNullOrWhiteSpace(relative))
            throw new InvalidDataException($"{label}: empty backup path.");
        if (relative.Contains(':') || Path.IsPathRooted(relative))
            throw new InvalidDataException($"{label}: absolute or alternate-stream path is not allowed.");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{label}: path escapes the backup folder.");
        var parent = Path.GetDirectoryName(full);
        while (!string.IsNullOrEmpty(parent)
               && parent.Length >= fullRoot.Length - 1)
        {
            if (Directory.Exists(parent)
                && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"{label}: reparse point in the backup path.");
            if (parent.Equals(fullRoot.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase)) break;
            parent = Path.GetDirectoryName(parent);
        }
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{label}: symlinked backup file is not allowed.");
        return full;
    }

    private static void ValidateBackupEntry(BackupPartitionEntry entry, int sectorSize)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
            throw new InvalidDataException("The unlock manifest contains an entry without a partition name.");
        if (entry.Lun < 0 || entry.Lun > 5)
            throw new InvalidDataException($"Partition {entry.Name}: invalid LUN {entry.Lun}.");
        if (entry.SectorSize != sectorSize)
            throw new InvalidDataException(
                $"Partition {entry.Name}: sector size {entry.SectorSize} does not match {sectorSize}.");
        if (entry.SectorCount == 0)
            throw new InvalidDataException($"Partition {entry.Name}: zero sector count.");
        try
        {
            _ = checked(entry.StartSector + entry.SectorCount);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Partition {entry.Name}: sector range overflow.", ex);
        }
    }

    private static void WriteJsonAtomic<T>(string file, T value)
    {
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(temp, file, overwrite: true);
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static UnlockBackupManifest? LoadUnlockManifest(string folder)
    {
        var file = Path.Combine(folder, "unlock-backup.json");
        if (!File.Exists(file)) return null;
        return JsonSerializer.Deserialize<UnlockBackupManifest>(File.ReadAllText(file), JsonOptions);
    }

    public static FullBackupManifest? LoadBackupManifest(string folder)
    {
        var file = Path.Combine(folder, "backup.json");
        if (!File.Exists(file)) return null;
        return JsonSerializer.Deserialize<FullBackupManifest>(File.ReadAllText(file), JsonOptions);
    }
}
