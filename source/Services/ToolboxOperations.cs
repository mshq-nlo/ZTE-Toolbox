using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    public bool BackupComplete { get; set; }
    public bool UnlockPayloadWritten { get; set; }
    public bool BootloaderUnlockConfirmed { get; set; }
    public bool OriginalPartitionsRestored { get; set; }
    public bool Verified { get; set; }
    public bool RecoveryRequired { get; set; }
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
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
}

public enum PendingRestoreStatus
{
    Missing,
    Valid,
    Corrupt
}

public sealed record PendingRestoreState(PendingRestoreStatus Status, PendingRestoreMarker? Marker,
    string Error)
{
    public static PendingRestoreState Missing { get; } = new(PendingRestoreStatus.Missing, null, "");
}

public sealed class GptRecoveryMarker
{
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
}

public sealed class GptSlotJournalEntry
{
    public int Lun { get; set; }
    public string OriginalPrimary { get; set; } = "";
    public string OriginalPrimarySha256 { get; set; } = "";
    public string OriginalBackup { get; set; } = "";
    public string OriginalBackupSha256 { get; set; } = "";
    public ulong BackupGptStart { get; set; }
    public ulong BackupGptSectors { get; set; }
    public bool WriteStarted { get; set; }
    public bool RolledBack { get; set; }
}

public sealed class GptSlotJournal
{
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "";
    public string TargetSlot { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public bool Completed { get; set; }
    public List<GptSlotJournalEntry> Entries { get; set; } = [];
}

public sealed class BackupFileEntry
{
    public string File { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
}

public sealed class UserPartitionBackupManifest
{
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "";
    public string Memory { get; set; } = "";
    public string Partition { get; set; } = "";
    public int Lun { get; set; }
    public ulong StartSector { get; set; }
    public ulong SectorCount { get; set; }
    public int SectorSize { get; set; }
    public long SizeBytes { get; set; }
    public string BackupFile { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string ImageFile { get; set; } = "";
    public string ImageSha256 { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
}

public sealed class FullBackupManifest
{
    public const int CurrentFormatVersion = 2;
    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public bool IsComplete { get; set; }
    public int ExpectedPartitions { get; set; }
    public List<string> Errors { get; set; } = [];
    public string Product { get; set; } = "";
    public string Name { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public string Memory { get; set; } = "";
    public string Slot { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    public List<BackupFileEntry> XmlFiles { get; set; } = [];
    public List<BackupFileEntry> GptFiles { get; set; } = [];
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

    public async Task<PartitionLocation> ResolveCurrentPartitionAsync(EdlSession session,
        PartitionLocation expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var tables = await ReadPartitionMapAsync(session, ct);
        var table = tables.FirstOrDefault(t => t.Lun == expected.Lun)
                    ?? throw new InvalidOperationException(
                        $"LUN {expected.Lun} is no longer readable. The partition map must be refreshed.");
        var matches = table.Partitions.Where(p =>
            p.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException(
                $"Partition {expected.Name} is no longer uniquely present on LUN {expected.Lun}. " +
                "Refresh the partition list and select it again.");
        var actual = matches[0];
        if (actual.StartSector != expected.StartSector
            || actual.SectorCount != expected.SectorCount
            || actual.SectorSize != expected.SectorSize)
            throw new InvalidOperationException(
                $"Partition {expected.Name} changed since it was selected " +
                $"(was {expected.StartSector}+{expected.SectorCount}, now {actual.StartSector}+{actual.SectorCount}). " +
                "Refusing to write to stale coordinates.");
        return actual;
    }

    public async Task WriteUserPartitionAsync(EdlSession session, ToolboxModel model,
        PartitionLocation partition, string image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(partition);
        if (!File.Exists(image)) throw new FileNotFoundException("Image not found", image);
        if (EdlService.IsSparse(image))
            throw new InvalidOperationException(
                "Sparse images are not accepted for a manual partition write: the written size cannot be " +
                "verified byte-for-byte. Use a raw image or the EDL full-flash flow.");
        var fileSize = new FileInfo(image).Length;
        if (fileSize != partition.SizeBytes)
            throw new InvalidOperationException(
                $"Image size {fileSize} does not match partition {partition.Name} " +
                $"({partition.SizeBytes} bytes). Refusing a partial or over-sized write.");

        var folder = Path.Combine(_paths.BackupRoot, "partition-backups");
        Directory.CreateDirectory(folder);
        var safeName = string.Concat(partition.Name.Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var backupFile = Path.Combine(folder, $"{safeName}_{stamp}.img");
        await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
            partition.StartSector, partition.SectorCount, backupFile, session.WorkDirectory, ct);
        var backupInfo = new FileInfo(backupFile);
        if (backupInfo.Length != partition.SizeBytes)
            throw new InvalidDataException(
                $"Backup of {partition.Name} is {backupInfo.Length} bytes, expected {partition.SizeBytes}. " +
                "Nothing was written to the phone.");
        var backupSha = await ComputeSha256Async(backupFile, ct);
        var imageSha = await ComputeSha256Async(image, ct);
        var manifest = new UserPartitionBackupManifest
        {
            Product = model.Product,
            Memory = session.Memory,
            Partition = partition.Name,
            Lun = partition.Lun,
            StartSector = partition.StartSector,
            SectorCount = partition.SectorCount,
            SectorSize = partition.SectorSize,
            SizeBytes = partition.SizeBytes,
            BackupFile = Path.GetFileName(backupFile),
            Sha256 = backupSha,
            ImageFile = image,
            ImageSha256 = imageSha
        };
        await File.WriteAllTextAsync(Path.Combine(folder, $"{safeName}_{stamp}.json"),
            JsonSerializer.Serialize(manifest, JsonOptions), ct);
        await File.WriteAllTextAsync(backupFile + ".sha256", backupSha + Environment.NewLine, ct);
        _log.Info("partition", $"Original {partition.Name} saved to {backupFile}");

        await _edl.WritePartitionAsync(session.Port, session.Memory, partition.Name,
            partition.StartSector, partition.SectorCount, image, partition.Lun, session.WorkDirectory, ct);

        var verify = Path.Combine(session.WorkDirectory,
            "partition_verify_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
                partition.StartSector, partition.SectorCount, verify, session.WorkDirectory, ct);
            var verifyInfo = new FileInfo(verify);
            if (verifyInfo.Length != partition.SizeBytes)
                throw new InvalidDataException(
                    $"{partition.Name} readback is {verifyInfo.Length} bytes, expected {partition.SizeBytes}.");
            var verifySha = await ComputeSha256Async(verify, ct);
            if (!verifySha.Equals(imageSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"{partition.Name} readback SHA-256 does not match the image. " +
                    $"The original is backed up at {backupFile}.");
        }
        finally
        {
            try { if (File.Exists(verify)) File.Delete(verify); } catch { }
        }
        _log.Success("partition", $"{partition.Name} written and verified against the image SHA-256.");
    }

    public static FlashXmlPlan BuildFlashPlan(string folder, string memory, bool requireAllLuns) =>
        FlashXmlPlanner.Build(folder, memory, requireAllLuns);

    public async Task FlashXmlFolderAsync(EdlSession session, FlashXmlPlan plan,
        FlashPlanSnapshot snapshot, FullBackupManifest requiredBackup, bool abLayout,
        CancellationToken ct, IProgress<BackupProgress>? progress = null)
    {
        plan.ValidateForMemory(session.Memory);
        foreach (var ignored in plan.Ignored)
            _log.Info("flash", "Ignoring: " + ignored);

        var tables = await ReadPartitionMapAsync(session, ct, progress);
        plan.ValidateAgainstGpt(tables, session.Memory);
        await ValidateFullBackupForFlashAsync(requiredBackup, tables, ct);

        // Rehash the exact XML and image bytes immediately before Firehose. This is
        // the last gate against a package changed during EDL connect/wait.
        await plan.VerifySnapshotAsync(snapshot, ct);

        _log.Info("flash",
            $"Flashing {plan.Files.Count} XML file(s) in one Firehose session: {plan.SendXmlArgument}");
        progress?.Report(new BackupProgress(0, $"Flashing {plan.Files.Count} XML file(s)..."));
        await _edl.FlashXmlsAsync(session.Port, session.Memory, plan.Folder,
            plan.Files.Select(f => f.Path).ToList(), session.WorkDirectory, ct);

        var after = await ReadPartitionMapAsync(session, ct);
        plan.ValidateAgainstGpt(after, session.Memory);
        _log.Info("flash", "Post-flash GPT matches the firmware plan on every LUN.");

        // The bootable storage drive must point at the slot with the freshly written
        // boot image. Without it a UFS phone can boot the other (empty) slot.
        await SetBootableStorageDriveAsync(session, abLayout, ct);
        progress?.Report(new BackupProgress(100, "Flashing complete; GPT verified."));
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
        var errors = new List<string>();
        var done = 0;
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var gptName = $"gpt_main{table.Lun}.bin";
            var gptTarget = Path.Combine(folder, gptName);
            File.Copy(table.GptFile, gptTarget, overwrite: true);
            manifest.GptFiles.Add(new BackupFileEntry
            {
                File = gptName,
                SizeBytes = new FileInfo(gptTarget).Length,
                Sha256 = await ComputeSha256Async(gptTarget, ct)
            });
            if (!string.IsNullOrWhiteSpace(table.BackupGptFile) && File.Exists(table.BackupGptFile))
            {
                var backupName = $"gpt_backup{table.Lun}.bin";
                var backupTarget = Path.Combine(folder, backupName);
                File.Copy(table.BackupGptFile, backupTarget, overwrite: true);
                manifest.GptFiles.Add(new BackupFileEntry
                {
                    File = backupName,
                    SizeBytes = new FileInfo(backupTarget).Length,
                    Sha256 = await ComputeSha256Async(backupTarget, ct)
                });
            }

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
                        File = relative,
                        Sha256 = await ComputeSha256Async(target, ct)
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
                    errors.Add($"{partition.Name} (LUN {partition.Lun}): {ex.Message}");
                    _log.Error("backup", $"Unreadable partition {partition.Name}: {ex.Message}");
                }
            }

            var xmlPath = Path.Combine(folder, $"rawprogram{table.Lun}.xml");
            SaveXml(xmlPath, xml);
            manifest.XmlFiles.Add(new BackupFileEntry
            {
                File = Path.GetFileName(xmlPath),
                SizeBytes = new FileInfo(xmlPath).Length,
                Sha256 = await ComputeSha256Async(xmlPath, ct)
            });
        }

        WritePartitionXml(folder, session, tables);
        var partitionXml = Path.Combine(folder, "partition.xml");
        manifest.XmlFiles.Add(new BackupFileEntry
        {
            File = "partition.xml",
            SizeBytes = new FileInfo(partitionXml).Length,
            Sha256 = await ComputeSha256Async(partitionXml, ct)
        });
        manifest.ExpectedPartitions = total;
        manifest.Errors = errors;
        manifest.IsComplete = errors.Count == 0 && manifest.Partitions.Count == total;
        await File.WriteAllTextAsync(Path.Combine(folder, "backup.json"),
            JsonSerializer.Serialize(manifest, JsonOptions), ct);
        if (!manifest.IsComplete)
        {
            throw new InvalidOperationException(
                "The full backup is incomplete and cannot be treated as a restore point. " +
                "The partial folder and manifest were kept for diagnostics: " + folder +
                " Errors: " + string.Join(" | ", errors));
        }
        _log.Success("backup", "Full backup finished: " + folder);
        progress?.Report(new BackupProgress(100, "Backup complete: " + folder));
        return manifest;
    }

    public async Task RestoreAllAsync(EdlSession session, string backupFolder, ToolboxModel model,
        bool abLayout, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(backupFolder) || !Directory.Exists(backupFolder))
            throw new DirectoryNotFoundException("The full backup folder does not exist: " + backupFolder);
        var folder = Path.GetFullPath(backupFolder);
        var manifest = LoadBackupManifest(folder)
                       ?? throw new InvalidDataException(
                           "backup.json is missing. A full backup cannot be restored without its manifest.");
        if (manifest.FormatVersion != FullBackupManifest.CurrentFormatVersion)
            throw new InvalidOperationException(
                $"The full backup uses format {manifest.FormatVersion}; this version restores only " +
                $"format {FullBackupManifest.CurrentFormatVersion}. Restore is blocked.");
        if (string.IsNullOrWhiteSpace(manifest.Product)
            || !manifest.Product.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The full backup is for '{manifest.Product}', not '{model.Product}'. Restore is blocked.");
        if (string.IsNullOrWhiteSpace(manifest.Memory)
            || !EdlStorage.Normalize(manifest.Memory).Equals(EdlStorage.Normalize(session.Memory),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The full backup is for {manifest.Memory} storage, but this session is {session.Memory}. " +
                "Restore is blocked.");
        if (!manifest.IsComplete || manifest.Errors.Count > 0)
            throw new InvalidDataException(
                "The full backup is marked incomplete. Restore is blocked: " +
                string.Join(" | ", manifest.Errors));
        if (manifest.Partitions.Count == 0
            || manifest.ExpectedPartitions != manifest.Partitions.Count)
            throw new InvalidDataException(
                "The full backup manifest does not contain the expected partition set. Restore is blocked.");
        if (abLayout && manifest.Slot is not ("a" or "b"))
            throw new InvalidDataException(
                "The full backup does not identify a valid A/B slot. Restore is blocked.");

        var sectorSize = EdlStorage.SectorSize(session.Memory);
        if (manifest.XmlFiles.Count == 0)
            throw new InvalidDataException(
                "The full backup has no XML integrity records. Restore is blocked.");
        foreach (var xml in manifest.XmlFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (xml.SizeBytes <= 0 || string.IsNullOrWhiteSpace(xml.Sha256))
                throw new InvalidDataException(
                    $"The full backup has no integrity data for XML {xml.File}. Restore is blocked.");
            var name = Path.GetFileName(xml.File);
            if (!name.Equals(xml.File, StringComparison.Ordinal)
                || !(FlashXmlPlanner.IsRawProgramName(name)
                     || name.Equals("partition.xml", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    $"The full backup contains an unexpected XML record: {xml.File}. Restore is blocked.");
            var path = ResolveBackupPath(folder, xml.File, xml.File);
            await VerifyBackupFileAsync(path, xml.SizeBytes, xml.Sha256, xml.File, ct);
        }

        var gptByLun = new Dictionary<int, (BackupFileEntry? Primary, BackupFileEntry? Backup)>();
        foreach (var gpt in manifest.GptFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (gpt.SizeBytes <= 0 || string.IsNullOrWhiteSpace(gpt.Sha256))
                throw new InvalidDataException(
                    $"The full backup has no integrity data for {gpt.File}. Restore is blocked.");
            var name = Path.GetFileName(gpt.File);
            if (!name.Equals(gpt.File, StringComparison.Ordinal))
                throw new InvalidDataException("The full backup GPT path is invalid. Restore is blocked.");
            var primary = Regex.Match(name, @"^gpt_main(\d+)\.bin$", RegexOptions.IgnoreCase);
            var backup = Regex.Match(name, @"^gpt_backup(\d+)\.bin$", RegexOptions.IgnoreCase);
            if (!primary.Success && !backup.Success)
                throw new InvalidDataException(
                    $"The full backup contains an unexpected GPT file: {name}. Restore is blocked.");
            var lun = int.Parse(primary.Success ? primary.Groups[1].Value : backup.Groups[1].Value);
            var path = ResolveBackupPath(folder, gpt.File, gpt.File);
            await VerifyBackupFileAsync(path, gpt.SizeBytes, gpt.Sha256, gpt.File, ct);
            if (primary.Success)
            {
                if (gptByLun.TryGetValue(lun, out var existing) && existing.Primary is not null)
                    throw new InvalidDataException($"The full backup has duplicate GPT data for LUN {lun}.");
                gptByLun[lun] = (gpt, existing.Backup);
            }
            else
            {
                if (gptByLun.TryGetValue(lun, out var existing) && existing.Backup is not null)
                    throw new InvalidDataException($"The full backup has duplicate backup GPT data for LUN {lun}.");
                gptByLun[lun] = (existing.Primary, gpt);
            }
        }
        if (manifest.GptFiles.Count == 0 || gptByLun.Count == 0)
            throw new InvalidDataException(
                "The full backup has no GPT files. Restore is blocked.");

        var tables = await ReadPartitionMapAsync(session, ct);
        if (tables.Count == 0)
            throw new InvalidOperationException("No valid GPT was readable; restore is blocked.");
        foreach (var table in tables)
        {
            if (!gptByLun.TryGetValue(table.Lun, out var gpt) || gpt.Primary is null)
                throw new InvalidDataException(
                    $"The full backup has no primary GPT for LUN {table.Lun}. Restore is blocked.");
            if (gpt.Backup is null)
                throw new InvalidDataException(
                    $"The full backup has no backup GPT for LUN {table.Lun}. Restore is blocked.");
            var savedPrimary = Path.Combine(folder, gpt.Primary.File);
            var savedBackup = Path.Combine(folder, gpt.Backup.File);
            var primaryBytes = await File.ReadAllBytesAsync(savedPrimary, ct);
            var backupBytes = await File.ReadAllBytesAsync(savedBackup, ct);
            var saved = GptParser.Parse(primaryBytes, sectorSize, table.Lun);
            var savedBackupLayout = GptParser.Parse(backupBytes, sectorSize, table.Lun);
            if (!SameLayout(saved, savedBackupLayout))
                throw new InvalidDataException(
                    $"The full backup primary and backup GPT differ on LUN {table.Lun}. Restore is blocked.");
            var allowedExtras = new[] { "vbmeta_a", "vbmeta_b", "pvmfw_a", "pvmfw_b" };
            foreach (var live in table.Partitions)
            {
                var match = saved.FirstOrDefault(p =>
                    p.Name.Equals(live.Name, StringComparison.OrdinalIgnoreCase));
                if (match is null || match.FirstLba != live.StartSector
                    || match.SectorCount != live.SectorCount)
                    throw new InvalidDataException(
                        $"The full backup GPT for LUN {table.Lun} does not match the live layout at " +
                        $"partition {live.Name}. Restore is blocked.");
            }
            foreach (var savedPartition in saved)
            {
                if (table.Partitions.Any(p => p.Name.Equals(savedPartition.Name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!allowedExtras.Contains(savedPartition.Name, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"The full backup GPT for LUN {table.Lun} adds unexpected partition " +
                        $"{savedPartition.Name}. Restore is blocked.");
            }
        }

        foreach (var entry in manifest.Partitions)
        {
            ct.ThrowIfCancellationRequested();
            ValidateBackupEntry(entry, sectorSize);
            var table = tables.FirstOrDefault(t => t.Lun == entry.Lun)
                        ?? throw new InvalidDataException(
                            $"LUN {entry.Lun} from the full backup is not readable. Restore is blocked.");
            var target = table.Partitions.FirstOrDefault(p =>
                p.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))
                         ?? throw new InvalidDataException(
                             $"Partition {entry.Name} from the full backup does not exist. Restore is blocked.");
            if (target.StartSector != entry.StartSector
                || target.SectorCount != entry.SectorCount
                || target.SectorSize != entry.SectorSize)
                throw new InvalidDataException(
                    $"Partition {entry.Name} geometry changed since the full backup. Restore is blocked.");
            long expectedSize;
            try
            {
                expectedSize = checked((long)entry.SectorCount * entry.SectorSize);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"Partition {entry.Name}: size overflow.", ex);
            }
            var file = ResolveBackupPath(folder, entry.File, entry.Name);
            await VerifyBackupFileAsync(file, expectedSize, entry.Sha256, entry.Name, ct);
        }

        var plan = FlashXmlPlanner.Build(folder, session.Memory, requireAllLuns: false);
        var manifestRawNames = manifest.XmlFiles
            .Select(x => Path.GetFileName(x.File))
            .Where(FlashXmlPlanner.IsRawProgramName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var planNames = plan.Files.Select(f => Path.GetFileName(f.Path))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!manifestRawNames.SequenceEqual(planNames, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The rawprogram XML set does not match backup.json. Restore is blocked.");
        plan.ValidateExactXmlSet();
        plan.ValidateForMemory(session.Memory);
        plan.ValidateAgainstGpt(tables, session.Memory);

        var expectedWrites = manifest.Partitions.Count + manifest.GptFiles.Count;
        var completed = 0;
        foreach (var entry in manifest.Partitions)
        {
            ct.ThrowIfCancellationRequested();
            var partition = new PartitionLocation(entry.Name, entry.Lun, entry.StartSector,
                entry.SectorCount, entry.SectorSize);
            var file = ResolveBackupPath(folder, entry.File, entry.Name);
            completed++;
            progress?.Report(new BackupProgress(completed * 100.0 / expectedWrites,
                $"[{completed}/{expectedWrites}] Restoring {entry.Name} (LUN {entry.Lun})..."));
            await WritePartitionAsync(session, partition, file, ct);
        }

        foreach (var table in tables.OrderBy(t => t.Lun))
        {
            ct.ThrowIfCancellationRequested();
            var gpt = gptByLun[table.Lun];
            var primaryEntry = gpt.Primary ?? throw new InvalidDataException(
                $"The full backup has no primary GPT for LUN {table.Lun}. Restore is blocked.");
            var backupEntry = gpt.Backup ?? throw new InvalidDataException(
                $"The full backup has no backup GPT for LUN {table.Lun}. Restore is blocked.");
            var primaryPath = Path.Combine(folder, primaryEntry.File);
            var backupPath = Path.Combine(folder, backupEntry.File);
            completed++;
            progress?.Report(new BackupProgress(completed * 100.0 / expectedWrites,
                $"[{completed}/{expectedWrites}] Restoring GPT LUN {table.Lun}..."));
            var primarySectors = session.Memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase)
                ? 34ul : 6ul;
            await WriteRawRangeAsync(session, "PrimaryGPT", table.Lun, 0, primarySectors, primaryPath, ct);
            await WriteRawRangeAsync(session, "BackupGPT", table.Lun, table.BackupGptStart,
                table.BackupGptSectors, backupPath, ct);
        }

        await SetBootableStorageDriveAsync(session, abLayout, ct);
        progress?.Report(new BackupProgress(100, "Restore complete and verified."));
    }

    private async Task WriteRawRangeAsync(EdlSession session, string label, int lun, ulong start,
        ulong sectors, string sourceFile, CancellationToken ct)
    {
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        var required = checked((long)sectors * sectorSize);
        var info = new FileInfo(sourceFile);
        if (!info.Exists || info.Length < required)
            throw new InvalidDataException(
                $"{Path.GetFileName(sourceFile)} is shorter than {label} ({required} bytes). Nothing was written.");
        var work = Path.Combine(session.WorkDirectory, $"restore_{label}_{lun}_{Guid.NewGuid():N}.bin");
        try
        {
            await using (var source = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var target = new FileStream(work, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 1024 * 1024, useAsync: true))
            {
                var buffer = new byte[1024 * 1024];
                while (required > 0)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0,
                        (int)Math.Min(buffer.Length, required)), ct);
                    if (read == 0) throw new InvalidDataException($"{label} source ended early.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    required -= read;
                }
            }
            await WritePartitionAsync(session,
                new PartitionLocation(label, lun, start, sectors, sectorSize), work, ct);
        }
        finally
        {
            try { if (File.Exists(work)) File.Delete(work); } catch { }
        }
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

            // The AVB GPT edit must target the same disk that contains the boot
            // partition. Guessing LUN 4 (UFS) or LUN 0 (eMMC) can edit the wrong GPT.
            var bootTarget = boot ?? throw new InvalidOperationException("The boot partition is missing.");
            targetGpt = tables.FirstOrDefault(t => t.Lun == bootTarget.Lun
                && t.Partitions.Any(p => p.Name.Equals(bootTarget.Name, StringComparison.OrdinalIgnoreCase)
                                         && p.StartSector == bootTarget.StartSector
                                         && p.SectorCount == bootTarget.SectorCount))
                        ?? throw new InvalidOperationException(
                            "Cannot locate the GPT that owns the boot partition. Refusing to modify the GPT.");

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
        manifest.BackupComplete = true;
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
                var ablFile = Path.Combine(_paths.ModelDirectory(model.Product), "abl_unlock.elf");
                var gbl = Path.Combine(_paths.OtherDirectory, "8e5gbl", "gbl_unlock.efi");
                if (!File.Exists(ablFile)) throw new FileNotFoundException("abl_unlock.elf is missing.", ablFile);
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

                // gpttool edits the primary copy only. Rebuild and write the backup
                // copy too, otherwise the device has two conflicting GPTs and a
                // later restore cannot be validated safely.
                var modifiedBytes = await File.ReadAllBytesAsync(modifiedPath, ct);
                var originalBackupBytes = await File.ReadAllBytesAsync(targetGpt.BackupGptFile!, ct);
                var modifiedBackup = GptParser.RebuildBackupFromPrimary(
                    modifiedBytes, originalBackupBytes, manifest.GptSectorSize);
                var modifiedBackupPath = Path.Combine(session.WorkDirectory, "gpt_unlock_backup.bin");
                await File.WriteAllBytesAsync(modifiedBackupPath, modifiedBackup, ct);
                try
                {
                    await _edl.WritePartitionAsync(session.Port, session.Memory, "BackupGPT",
                        targetGpt.BackupGptStart, targetGpt.BackupGptSectors, modifiedBackupPath,
                        targetGpt.Lun, session.WorkDirectory, ct);
                    var backupReadback = Path.Combine(session.WorkDirectory,
                        "gpt_unlock_backup_verify_" + Guid.NewGuid().ToString("N") + ".bin");
                    try
                    {
                        await _edl.ReadSectorsAsync(session.Port, session.Memory, targetGpt.Lun,
                            targetGpt.BackupGptStart, (int)targetGpt.BackupGptSectors, backupReadback,
                            session.WorkDirectory, ct);
                        var readbackBytes = await File.ReadAllBytesAsync(backupReadback, ct);
                        if (!readbackBytes.AsSpan().SequenceEqual(modifiedBackup))
                            throw new InvalidDataException(
                                "The modified backup GPT readback does not match. The pending restore marker was kept.");
                    }
                    finally
                    {
                        try { if (File.Exists(backupReadback)) File.Delete(backupReadback); } catch { }
                    }
                }
                finally
                {
                    try { if (File.Exists(modifiedBackupPath)) File.Delete(modifiedBackupPath); } catch { }
                }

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
        manifest.UnlockPayloadWritten = true;
        manifest.LastStep = "payload-written";
        SaveUnlockManifest(folder, manifest);
        progress?.Report(new BackupProgress(100, "Unlock files flashed."));
        return manifest;
    }

    public async Task RestoreUnlockBackupAsync(EdlSession session, string backupFolder,
        UnlockBackupManifest manifest, ToolboxModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(backupFolder) || !Directory.Exists(backupFolder))
            throw new DirectoryNotFoundException(
                "The unlock backup folder does not exist; restore is blocked. " + backupFolder);

        var folder = Path.GetFullPath(backupFolder);
        manifest.BackupFolder = folder;
        var sectorSize = EdlStorage.SectorSize(session.Memory);

        // Everything below is validated before the first write. A restore must never
        // start from a manifest whose files or target geometry do not match this phone.
        if (manifest.FormatVersion < 2)
            throw new InvalidDataException(
                "This unlock backup was made by an older version without integrity data. " +
                "Restore is blocked; keep the folder and restore it with the matching app version.");
        if (!manifest.BackupComplete)
            throw new InvalidDataException(
                "The unlock safety backup is marked incomplete. Restore is blocked; keep the folder for manual recovery.");
        if (string.IsNullOrWhiteSpace(manifest.Product)
            || !manifest.Product.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The unlock backup is for model '{manifest.Product}', not '{model.Product}'. Restore is blocked.");
        if (string.IsNullOrWhiteSpace(manifest.Memory)
            || !EdlStorage.Normalize(manifest.Memory).Equals(EdlStorage.Normalize(session.Memory),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The unlock backup is for {manifest.Memory} storage, but this session is {session.Memory}. " +
                "Restore is blocked.");
        if (manifest.SectorSize != sectorSize)
            throw new InvalidDataException(
                $"The unlock backup sector size ({manifest.SectorSize}) does not match this storage ({sectorSize}).");
        if (manifest.AbLayout != model.IsAB)
            throw new InvalidOperationException(
                "The unlock backup A/B layout does not match the selected model. Restore is blocked.");
        if (manifest.AbLayout && manifest.Slot is not ("a" or "b"))
            throw new InvalidOperationException(
                "The unlock manifest has no valid slot. The original active slot cannot be restored.");
        if (manifest.Partitions.Count == 0 && manifest.GptLun < 0)
            throw new InvalidDataException("The unlock manifest contains no restorable partitions.");

        var tables = await ReadPartitionMapAsync(session, ct);
        if (tables.Count == 0)
            throw new InvalidOperationException("No valid GPT was readable; restore is blocked.");

        var partitions = new List<(BackupPartitionEntry Entry, PartitionLocation Target, string File)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Partitions)
        {
            ct.ThrowIfCancellationRequested();
            ValidateBackupEntry(entry, sectorSize);
            if (!seen.Add(entry.Lun + ":" + entry.Name))
                throw new InvalidDataException(
                    $"The unlock manifest contains duplicate entries for {entry.Name} on LUN {entry.Lun}.");

            var table = tables.FirstOrDefault(t => t.Lun == entry.Lun)
                        ?? throw new InvalidDataException(
                            $"LUN {entry.Lun} from the unlock backup is not readable. Restore is blocked.");
            var target = table.Partitions.FirstOrDefault(p =>
                p.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))
                         ?? throw new InvalidDataException(
                             $"Partition {entry.Name} from the unlock backup no longer exists on LUN {entry.Lun}. " +
                             "Restore is blocked.");
            if (target.StartSector != entry.StartSector
                || target.SectorCount != entry.SectorCount
                || target.SectorSize != entry.SectorSize)
                throw new InvalidDataException(
                    $"Partition {entry.Name} geometry changed since the backup " +
                    $"(backup {entry.StartSector}+{entry.SectorCount}, current {target.StartSector}+{target.SectorCount}). " +
                    "Restore is blocked.");

            long expectedSize;
            try
            {
                expectedSize = checked((long)entry.SectorCount * entry.SectorSize);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"Partition {entry.Name}: backup size overflow.", ex);
            }

            var file = ResolveBackupPath(folder, entry.File, entry.Name);
            await VerifyBackupFileAsync(file, expectedSize, entry.Sha256, entry.Name, ct);
            partitions.Add((entry, target, file));
        }

        GptPartition[]? originalGpt = null;
        string? originalGptFile = null;
        string? backupGptFile = null;
        if (manifest.GptLun >= 0)
        {
            if (manifest.GptSectorSize != sectorSize)
                throw new InvalidDataException(
                    "The saved GPT sector size does not match this storage. Restore is blocked.");
            if (string.IsNullOrWhiteSpace(manifest.GptOriginalFile)
                || string.IsNullOrWhiteSpace(manifest.GptBackupFile)
                || string.IsNullOrWhiteSpace(manifest.GptOriginalSha256)
                || string.IsNullOrWhiteSpace(manifest.GptBackupSha256))
                throw new InvalidDataException(
                    "The unlock manifest has incomplete GPT integrity data. Restore is blocked.");

            // ReadGptAsync always saves a 512 KiB primary-GPT window for both UFS and eMMC.
            const long gptReadSize = 512 * 1024;
            originalGptFile = ResolveBackupPath(folder, manifest.GptOriginalFile, "Original GPT");
            backupGptFile = ResolveBackupPath(folder, manifest.GptBackupFile, "Backup GPT");
            await VerifyBackupFileAsync(originalGptFile, gptReadSize, manifest.GptOriginalSha256,
                "Original GPT", ct);

            long backupGptSize;
            try
            {
                backupGptSize = checked((long)manifest.GptBackupSectors * sectorSize);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("Backup GPT size overflow.", ex);
            }
            await VerifyBackupFileAsync(backupGptFile, backupGptSize, manifest.GptBackupSha256,
                "Backup GPT", ct);

            var table = tables.FirstOrDefault(t => t.Lun == manifest.GptLun)
                        ?? throw new InvalidDataException(
                            $"GPT LUN {manifest.GptLun} is not readable. Restore is blocked.");
            if (table.BackupGptStart != manifest.GptBackupStart
                || table.BackupGptSectors != manifest.GptBackupSectors)
                throw new InvalidDataException(
                    "The backup GPT location changed since the unlock backup. Restore is blocked.");

            originalGpt = GptParser.Parse(
                await File.ReadAllBytesAsync(originalGptFile, ct), sectorSize, manifest.GptLun).ToArray();
            var originalBackup = GptParser.Parse(
                await File.ReadAllBytesAsync(backupGptFile, ct), sectorSize, manifest.GptLun);
            if (!SameLayout(originalGpt, originalBackup))
                throw new InvalidDataException(
                    "The saved primary and backup GPT layouts do not match. Restore is blocked.");

            var currentGpt = GptParser.Parse(
                await File.ReadAllBytesAsync(table.GptFile, ct), sectorSize, manifest.GptLun);
            var originalByName = originalGpt.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            var currentByName = currentGpt.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var current in currentGpt)
            {
                if (!originalByName.TryGetValue(current.Name, out var original)
                    || original.FirstLba != current.FirstLba
                    || original.LastLba != current.LastLba
                    || original.UniqueGuid != current.UniqueGuid)
                    throw new InvalidDataException(
                        $"The current GPT partition {current.Name} does not match the saved GPT. Restore is blocked.");
            }

            var allowedRemoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "vbmeta_a", "pvmfw_" + manifest.Slot
            };
            var unexpectedLoss = originalGpt
                .Where(p => !currentByName.ContainsKey(p.Name) && !allowedRemoved.Contains(p.Name))
                .Select(p => p.Name)
                .ToList();
            if (unexpectedLoss.Count > 0)
                throw new InvalidDataException(
                    "The current GPT is missing partitions that the unlock backup cannot explain: "
                    + string.Join(", ", unexpectedLoss) + ". Restore is blocked.");
        }

        string? wipeFile = null;
        string? wipeHash = null;
        long wipeSize = 0;
        if (manifest.EraseDataAfterUnlock)
        {
            var misc = FindPartition(tables, "misc")
                       ?? throw new InvalidOperationException("No misc partition was found for the data-wipe flag.");
            wipeFile = Path.Combine(_paths.AndroidDirectory, "misc_wipedata.img");
            if (!File.Exists(wipeFile))
                throw new FileNotFoundException("misc_wipedata.img is missing.", wipeFile);
            wipeSize = new FileInfo(wipeFile).Length;
            if (wipeSize <= 0 || wipeSize > misc.SizeBytes || wipeSize > int.MaxValue)
                throw new InvalidDataException(
                    $"misc_wipedata.img is {wipeSize} bytes; the misc partition is {misc.SizeBytes} bytes.");
            wipeHash = await ComputeSha256Async(wipeFile, ct);
        }

        // Preflight passed. Record the recovery marker before the first write; if the
        // process dies or the user cancels now, the next start will offer this restore.
        WritePendingRestore(manifest);

        if (originalGpt is not null && originalGptFile is not null && backupGptFile is not null)
        {
            await _edl.WriteGptAsync(session.Port, session.Memory, manifest.GptLun, originalGptFile,
                session.WorkDirectory, ct);
            await _edl.WritePartitionAsync(session.Port, session.Memory, "BackupGPT",
                manifest.GptBackupStart, manifest.GptBackupSectors, backupGptFile, manifest.GptLun,
                session.WorkDirectory, ct);

            var readbackGptFile = await _edl.ReadGptAsync(session.Port, session.Memory,
                manifest.GptLun, session.WorkDirectory, ct);
            var readbackGpt = GptParser.Parse(
                await File.ReadAllBytesAsync(readbackGptFile, ct), sectorSize, manifest.GptLun);
            if (!SameLayout(originalGpt, readbackGpt))
                throw new InvalidDataException(
                    "The primary GPT readback does not match the saved GPT. The pending restore marker was kept.");

            var readbackBackup = Path.Combine(session.WorkDirectory,
                "gpt_backup_restore_verify_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                await _edl.ReadSectorsAsync(session.Port, session.Memory, manifest.GptLun,
                    manifest.GptBackupStart, (int)manifest.GptBackupSectors, readbackBackup,
                    session.WorkDirectory, ct);
                var backupHash = await ComputeSha256Async(readbackBackup, ct);
                if (!backupHash.Equals(manifest.GptBackupSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        "The backup GPT readback does not match the saved GPT. The pending restore marker was kept.");
            }
            finally
            {
                try { if (File.Exists(readbackBackup)) File.Delete(readbackBackup); } catch { }
            }
        }

        // FRP is restored first, matching the original unlock restore order.
        foreach (var (entry, target, file) in partitions
                     .OrderBy(e => e.Entry.Name.Equals("frp", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            ct.ThrowIfCancellationRequested();
            await _edl.WritePartitionAsync(session.Port, session.Memory, entry.Name,
                entry.StartSector, entry.SectorCount, file, entry.Lun, session.WorkDirectory, ct);

            var verify = Path.Combine(session.WorkDirectory,
                "restore_verify_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                await _edl.ReadPartitionAsync(session.Port, session.Memory, entry.Name, entry.Lun,
                    entry.StartSector, entry.SectorCount, verify, session.WorkDirectory, ct);
                var actualSize = new FileInfo(verify).Length;
                var expectedSize = target.SizeBytes;
                if (actualSize != expectedSize)
                    throw new InvalidDataException(
                        $"The {entry.Name} readback is {actualSize} bytes, expected {expectedSize}. " +
                        "The pending restore marker was kept.");
                var actualHash = await ComputeSha256Async(verify, ct);
                if (!actualHash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"The {entry.Name} readback does not match the backup SHA-256. " +
                        "The pending restore marker was kept.");
            }
            finally
            {
                try { if (File.Exists(verify)) File.Delete(verify); } catch { }
            }
        }

        if (manifest.AbLayout)
        {
            await SetSlotEdlAsync(session, model, manifest.Slot, ct);
            var actualSlot = await GetCurrentSlotEdlAsync(session, ct);
            if (!string.Equals(actualSlot, manifest.Slot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The active slot readback is '{actualSlot ?? "unknown"}', expected '{manifest.Slot}'. " +
                    "The pending restore marker was kept.");
        }

        if (manifest.EraseDataAfterUnlock && wipeFile is not null && wipeHash is not null)
        {
            var misc = FindPartition(tables, "misc")!;
            var miscBeforeWipe = Path.Combine(folder, "misc_before_wipe.img");
            await _edl.ReadPartitionAsync(session.Port, session.Memory, misc.Name, misc.Lun,
                misc.StartSector, misc.SectorCount, miscBeforeWipe, session.WorkDirectory, ct);
            await File.WriteAllTextAsync(Path.Combine(folder, "misc_before_wipe.sha256"),
                await ComputeSha256Async(miscBeforeWipe, ct) + Environment.NewLine, ct);
            _log.Info("unlock", "Current misc saved before the data-wipe flag: " + miscBeforeWipe);

            await WritePartitionAsync(session, misc, wipeFile, ct);
            var verifyWipe = Path.Combine(session.WorkDirectory,
                "wipe_verify_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                await _edl.ReadPartitionAsync(session.Port, session.Memory, misc.Name, misc.Lun,
                    misc.StartSector, misc.SectorCount, verifyWipe, session.WorkDirectory, ct);
                var bytes = await File.ReadAllBytesAsync(verifyWipe, ct);
                if (bytes.Length < wipeSize)
                    throw new InvalidDataException(
                        "The misc readback is shorter than misc_wipedata.img. The pending restore marker was kept.");
                var actualHash = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, (int)wipeSize)));
                if (!actualHash.Equals(wipeHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        "The misc readback does not match misc_wipedata.img. The pending restore marker was kept.");
            }
            finally
            {
                try { if (File.Exists(verifyWipe)) File.Delete(verifyWipe); } catch { }
            }
        }

        manifest.OriginalPartitionsRestored = true;
        manifest.Verified = true;
        manifest.RecoveryRequired = false;
        manifest.LastStep = "restored";
        SaveUnlockManifest(folder, manifest);
        await _edl.RebootToSystemAsync(session.Port, session.Memory, session.WorkDirectory, ct);
        ClearPendingRestore(folder);
        _log.Success("unlock", "Original partitions restored and verified.");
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

    public async Task SetSlotEdlAsync(EdlSession session, ToolboxModel model, string slot,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.IsAB)
            throw new InvalidOperationException(
                "This model is not A/B. Refusing to change the active slot.");
        if (slot is not ("a" or "b")) throw new ArgumentException("Slot must be a or b.");
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        var tables = await ReadPartitionMapAsync(session, ct);
        if (tables.Count == 0)
            throw new InvalidOperationException("No valid GPT was readable; the slot was not changed.");

        var journalFolder = Path.Combine(_paths.BackupRoot,
            "gpt-slot-" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "-" +
            Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(journalFolder);
        var journal = new GptSlotJournal
        {
            Product = model.Product,
            TargetSlot = slot,
            BackupFolder = journalFolder
        };
        var plans = new List<(GptSlotJournalEntry Entry, string NewPrimary, string NewBackup)>();

        // Build every new primary/backup pair and persist the original GPT bytes
        // before the first device write. A failure here has not touched the device.
        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(table.BackupGptFile)
                || !File.Exists(table.BackupGptFile))
                throw new InvalidDataException(
                    $"LUN {table.Lun}: the backup GPT was not saved; refusing a partial slot write.");

            var originalPrimary = Path.Combine(journalFolder, $"lun{table.Lun}-primary-original.bin");
            var originalBackup = Path.Combine(journalFolder, $"lun{table.Lun}-backup-original.bin");
            File.Copy(table.GptFile, originalPrimary, true);
            File.Copy(table.BackupGptFile, originalBackup, true);
            var originalPrimarySha = await ComputeSha256Async(originalPrimary, ct);
            var originalBackupSha = await ComputeSha256Async(originalBackup, ct);

            var outcome = await _gpt.SwitchSlotAsync(table.GptFile, slot, ct);
            if (outcome.Result == SlotSwitchResult.NotSupported)
            {
                _log.Info("slot",$"LUN {table.Lun} has no A/B slot metadata; unchanged.");
                continue;
            }
            if (outcome.Result == SlotSwitchResult.Failed)
                throw new InvalidOperationException(
                    $"LUN {table.Lun}: {outcome.Error}. No device write was made.");

            var primaryBytes = await File.ReadAllBytesAsync(table.GptFile, ct);
            var backupBytes = GptParser.RebuildBackupFromPrimary(primaryBytes,
                await File.ReadAllBytesAsync(originalBackup, ct), sectorSize);
            var newPrimary = Path.Combine(journalFolder, $"lun{table.Lun}-primary-new.bin");
            var newBackup = Path.Combine(journalFolder, $"lun{table.Lun}-backup-new.bin");
            await File.WriteAllBytesAsync(newPrimary, primaryBytes, ct);
            await File.WriteAllBytesAsync(newBackup, backupBytes, ct);
            GptParser.Parse(primaryBytes, sectorSize, table.Lun);

            var entry = new GptSlotJournalEntry
            {
                Lun = table.Lun,
                OriginalPrimary = originalPrimary,
                OriginalPrimarySha256 = originalPrimarySha,
                OriginalBackup = originalBackup,
                OriginalBackupSha256 = originalBackupSha,
                BackupGptStart = table.BackupGptStart,
                BackupGptSectors = table.BackupGptSectors
            };
            journal.Entries.Add(entry);
            plans.Add((entry, newPrimary, newBackup));
        }

        if (plans.Count == 0)
            throw new InvalidOperationException(
                "No LUN accepted the slot switch. The active slot was not changed.");

        WriteJsonAtomic(Path.Combine(journalFolder, "journal.json"), journal);
        var bootableAttempted = false;
        try
        {
            foreach (var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                plan.Entry.WriteStarted = true;
                WriteJsonAtomic(Path.Combine(journalFolder, "journal.json"), journal);
                await _edl.WriteGptAsync(session.Port, session.Memory, plan.Entry.Lun,
                    plan.NewPrimary, session.WorkDirectory, ct);
                await _edl.WritePartitionAsync(session.Port, session.Memory, "BackupGPT",
                    plan.Entry.BackupGptStart, plan.Entry.BackupGptSectors, plan.NewBackup,
                    plan.Entry.Lun, session.WorkDirectory, ct);

                var verifyBackup = Path.Combine(session.WorkDirectory,
                    "gpt_slot_verify_" + Guid.NewGuid().ToString("N") + ".bin");
                var readbackGpt = Path.Combine(session.WorkDirectory,
                    "gpt_slot_primary_" + Guid.NewGuid().ToString("N") + ".bin");
                try
                {
                    await _edl.ReadSectorsAsync(session.Port, session.Memory, plan.Entry.Lun,
                        plan.Entry.BackupGptStart, (int)plan.Entry.BackupGptSectors,
                        verifyBackup, session.WorkDirectory, ct);
                    var expectedBackupSha = await ComputeSha256Async(plan.NewBackup, ct);
                    var actualBackupSha = await ComputeSha256Async(verifyBackup, ct);
                    if (!actualBackupSha.Equals(expectedBackupSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"LUN {plan.Entry.Lun}: backup GPT readback does not match the switched GPT.");

                    var readbackFile = await _edl.ReadGptAsync(session.Port, session.Memory,
                        plan.Entry.Lun, session.WorkDirectory, ct);
                    var actualGpt = GptParser.Parse(
                        await File.ReadAllBytesAsync(readbackFile, ct), sectorSize, plan.Entry.Lun);
                    var expectedGpt = GptParser.Parse(
                        await File.ReadAllBytesAsync(plan.NewPrimary, ct), sectorSize, plan.Entry.Lun);
                    if (!SameLayout(expectedGpt, actualGpt))
                        throw new InvalidDataException(
                            $"LUN {plan.Entry.Lun}: primary GPT readback does not match the switched GPT.");
                    var actualSlot = await _gpt.GetCurrentSlotAsync(readbackFile, ct);
                    if (!string.Equals(actualSlot, slot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"LUN {plan.Entry.Lun}: active slot readback is " +
                            $"'{actualSlot ?? "unknown"}', expected '{slot}'.");
                }
                finally
                {
                    try { if (File.Exists(verifyBackup)) File.Delete(verifyBackup); } catch { }
                    try { if (File.Exists(readbackGpt)) File.Delete(readbackGpt); } catch { }
                }
            }

            var slotReadback = await GetCurrentSlotEdlAsync(session, ct);
            if (!string.Equals(slotReadback, slot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The active slot readback is '{slotReadback ?? "unknown"}', expected '{slot}'.");

            var value = session.Memory == EdlStorage.Ufs ? (slot == "a" ? 1 : 2) : 0;
            bootableAttempted = true;
            await _edl.SetBootableStorageDriveAsync(session.Port, session.Memory, value,
                session.WorkDirectory, ct);

            journal.Completed = true;
            WriteJsonAtomic(Path.Combine(journalFolder, "journal.json"), journal);
            _log.Success("slot", $"Slot set to {slot} and verified on {plans.Count} LUN(s).");
        }
        catch (Exception ex)
        {
            _log.Error("slot", $"Slot switch failed: {ex.Message}. Rolling back the GPT copies.");
            var rollbackErrors = await RollbackGptSlotAsync(session, journal, sectorSize);
            if (rollbackErrors.Count > 0 || bootableAttempted)
            {
                var reason = (rollbackErrors.Count > 0
                                 ? "GPT rollback failed: " + string.Join(" | ", rollbackErrors)
                                 : "GPT rollback succeeded, but the bootable storage drive was already changed.")
                             + " Original error: " + ex.Message;
                WriteGptRecoveryMarker(model.Product, journalFolder, reason);
                throw new InvalidOperationException(
                    "The slot switch failed and requires manual recovery. " + reason +
                    " The journal is in " + journalFolder + ".", ex);
            }

            if (ex is OperationCanceledException) throw;
            throw new InvalidOperationException(
                "The slot switch failed and all affected GPT copies were rolled back. " + ex.Message, ex);
        }
    }

    private async Task<List<string>> RollbackGptSlotAsync(EdlSession session, GptSlotJournal journal,
        int sectorSize)
    {
        var errors = new List<string>();
        foreach (var entry in journal.Entries.Where(e => e.WriteStarted && !e.RolledBack))
        {
            try
            {
                await _edl.WriteGptAsync(session.Port, session.Memory, entry.Lun,
                    entry.OriginalPrimary, session.WorkDirectory, CancellationToken.None);
                await _edl.WritePartitionAsync(session.Port, session.Memory, "BackupGPT",
                    entry.BackupGptStart, entry.BackupGptSectors, entry.OriginalBackup, entry.Lun,
                    session.WorkDirectory, CancellationToken.None);

                var verifyBackup = Path.Combine(session.WorkDirectory,
                    "gpt_slot_rollback_verify_" + Guid.NewGuid().ToString("N") + ".bin");
                try
                {
                    await _edl.ReadSectorsAsync(session.Port, session.Memory, entry.Lun,
                        entry.BackupGptStart, (int)entry.BackupGptSectors, verifyBackup,
                        session.WorkDirectory, CancellationToken.None);
                    var actualBackupSha = await ComputeSha256Async(verifyBackup, CancellationToken.None);
                    if (!actualBackupSha.Equals(entry.OriginalBackupSha256,
                            StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"LUN {entry.Lun}: rolled-back backup GPT readback does not match the original.");
                }
                finally
                {
                    try { if (File.Exists(verifyBackup)) File.Delete(verifyBackup); } catch { }
                }

                var readbackFile = await _edl.ReadGptAsync(session.Port, session.Memory,
                    entry.Lun, session.WorkDirectory, CancellationToken.None);
                var expected = GptParser.Parse(
                    await File.ReadAllBytesAsync(entry.OriginalPrimary), sectorSize, entry.Lun);
                var actual = GptParser.Parse(
                    await File.ReadAllBytesAsync(readbackFile), sectorSize, entry.Lun);
                if (!SameLayout(expected, actual))
                    throw new InvalidDataException(
                        $"LUN {entry.Lun}: rolled-back primary GPT readback does not match the original.");

                entry.RolledBack = true;
                WriteJsonAtomic(Path.Combine(journal.BackupFolder, "journal.json"), journal);
                _log.Info("slot", $"LUN {entry.Lun}: original primary and backup GPT restored.");
            }
            catch (Exception ex)
            {
                errors.Add($"LUN {entry.Lun}: {ex.Message}");
                _log.Error("slot", $"LUN {entry.Lun} rollback failed: {ex.Message}");
            }
        }
        return errors;
    }

    public async Task FlashRecoveryAsync(EdlSession session, ToolboxModel model, string slot,
        string recoveryImage, bool injectIntoBoot, CancellationToken ct)
    {
        ValidateAndroidBootImage(recoveryImage, "recovery image");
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
        ValidateAndroidBootImage(bootImage, "boot image");
        slot = (slot ?? "").Trim().ToLowerInvariant();
        if (model.IsAB && slot is not ("a" or "b"))
            throw new InvalidOperationException(
                "Unable to determine the active slot. Refusing to flash boot without a known slot.");

        var tables = await ReadPartitionMapAsync(session, ct);
        var partitionName = model.IsAB ? model.BootPartition + "_" + slot : model.BootPartition;
        var boot = FindPartition(tables, partitionName)
                   ?? throw new InvalidOperationException($"Partition {partitionName} not found.");

        if (new FileInfo(bootImage).Length > boot.SizeBytes)
            throw new InvalidOperationException(
                $"Image is larger than partition {boot.Name} ({new FileInfo(bootImage).Length} > {boot.SizeBytes} bytes).");

        var backup = Path.Combine(_paths.BackupRoot,
            $"{model.Product}_{boot.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        await BackupPartitionAsync(session, boot, Path.GetDirectoryName(backup)!,
            Path.GetFileName(backup), null, ct);

        await WritePartitionAsync(session, boot, bootImage, ct);
    }

    private static void ValidateAndroidBootImage(string path, string description)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException($"The {description} was not found.", path);
        var info = new FileInfo(path);
        if (info.Length < 8)
            throw new InvalidDataException(
                $"The {description} '{info.Name}' is too small to be an Android boot image.");
        if (EdlService.IsSparse(path))
            throw new InvalidDataException(
                $"The {description} '{info.Name}' is a sparse image. Use a raw boot/recovery image.");
        Span<byte> magic = stackalloc byte[8];
        using (var stream = File.OpenRead(path))
        {
            if (stream.Read(magic) != magic.Length)
                throw new InvalidDataException(
                    $"The {description} '{info.Name}' could not be read completely.");
        }
        var known = magic.SequenceEqual("ANDROID!"u8)
                    || magic.SequenceEqual("VNDRBOOT"u8)
                    || magic.SequenceEqual("CHROMEOS"u8);
        if (!known)
            throw new InvalidDataException(
                $"The {description} '{info.Name}' does not start with an Android boot image header " +
                "(ANDROID!, VNDRBOOT or CHROMEOS). Refusing to write an arbitrary file to a boot partition.");
    }

    private async Task WritePartitionAsync(EdlSession session, PartitionLocation partition,
        string image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partition);
        if (string.IsNullOrWhiteSpace(image) || !File.Exists(image))
            throw new FileNotFoundException("Partition image not found", image);
        if (EdlService.IsSparse(image))
            throw new InvalidOperationException(
                $"Sparse image '{Path.GetFileName(image)}' is not accepted for a direct partition write: " +
                "its final size cannot be verified byte-for-byte. Use the EDL full-flash flow.");
        var size = new FileInfo(image).Length;
        if (size == 0)
            throw new InvalidDataException($"Partition image '{Path.GetFileName(image)}' is empty.");
        if (size > partition.SizeBytes)
            throw new InvalidOperationException(
                $"Image '{Path.GetFileName(image)}' is {size} bytes, larger than partition " +
                $"{partition.Name} ({partition.SizeBytes} bytes). Refusing an over-sized write.");

        var backupFolder = Path.Combine(_paths.BackupRoot, "prewrite");
        Directory.CreateDirectory(backupFolder);
        var safeName = string.Concat(partition.Name.Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var original = Path.Combine(backupFolder,
            $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.img");
        await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
            partition.StartSector, partition.SectorCount, original, session.WorkDirectory, ct);
        var originalInfo = new FileInfo(original);
        if (!originalInfo.Exists || originalInfo.Length != partition.SizeBytes)
            throw new InvalidDataException(
                $"Pre-write backup of {partition.Name} is {originalInfo.Length} bytes, " +
                $"expected {partition.SizeBytes}. Nothing was written to the phone.");
        var originalSha = await ComputeSha256Async(original, ct);
        await File.WriteAllTextAsync(original + ".sha256", originalSha + Environment.NewLine, ct);

        await _edl.WritePartitionAsync(session.Port, session.Memory, partition.Name,
            partition.StartSector, partition.SectorCount, image, partition.Lun, session.WorkDirectory, ct);

        var readback = Path.Combine(session.WorkDirectory,
            $"verify_{partition.Name}_{Guid.NewGuid():N}.img");
        try
        {
            await _edl.ReadPartitionAsync(session.Port, session.Memory, partition.Name, partition.Lun,
                partition.StartSector, partition.SectorCount, readback, session.WorkDirectory, ct);
            var readbackInfo = new FileInfo(readback);
            if (!readbackInfo.Exists || readbackInfo.Length != partition.SizeBytes)
                throw new InvalidDataException(
                    $"Readback of {partition.Name} is {readbackInfo.Length} bytes, " +
                    $"expected {partition.SizeBytes}.");

            var sourceHash = await HashPrefixAsync(image, size, ct);
            var readHash = await HashPrefixAsync(readback, size, ct);
            if (!sourceHash.SequenceEqual(readHash))
                throw new InvalidDataException(
                    $"Readback verification failed for {partition.Name}: SHA256 mismatch. " +
                    $"The original is backed up at {original}.");
            if (size < partition.SizeBytes && !await TailEqualsAsync(readback, original, size, ct))
                throw new InvalidDataException(
                    $"Readback verification failed for {partition.Name}: bytes after the image changed. " +
                    $"The original is backed up at {original}.");
            _log.Success("edl",
                $"Readback verification passed for {partition.Name}; original saved to {original}");
        }
        finally
        {
            try { File.Delete(readback); } catch { }
        }
    }

    private static async Task<bool> TailEqualsAsync(string left, string right, long offset,
        CancellationToken ct)
    {
        await using var a = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, useAsync: true);
        await using var b = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, useAsync: true);
        if (a.Length != b.Length) return false;
        a.Seek(offset, SeekOrigin.Begin);
        b.Seek(offset, SeekOrigin.Begin);
        var leftBuffer = new byte[1024 * 1024];
        var rightBuffer = new byte[1024 * 1024];
        while (true)
        {
            var read = await a.ReadAsync(leftBuffer, ct);
            if (read == 0) return true;
            var other = await b.ReadAsync(rightBuffer.AsMemory(0, read), ct);
            if (other != read
                || !leftBuffer.AsSpan(0, read).SequenceEqual(rightBuffer.AsSpan(0, other)))
                return false;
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
        ValidateZeroFillImage(empty, frp);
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
        ValidateZeroFillImage(empty, efisp);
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

        if (knownCodes is not null
            && (string.IsNullOrWhiteSpace(previous)
                || !knownCodes.Any(c => c.Equals(previous, StringComparison.OrdinalIgnoreCase))))
            throw new UnknownVariantException(
                string.IsNullOrWhiteSpace(previous) ? "(empty/zero)" : previous, backup);

        progress?.Report(new BackupProgress(70, "Writing the new variant flag..."));
        VariantFlagService.WriteFlag(workImage, target);

        progress?.Report(new BackupProgress(80, "Flashing the ztecfg partition..."));
        await WritePartitionAsync(session, ztecfg, workImage, ct);
        _log.Success("variant", $"Variant changed: '{previous}' -> '{target.Code}'.");

        progress?.Report(new BackupProgress(100, "Variant written. Reboot the phone."));
        return new VariantChangeResult(previous, target.Code, backup);
    }

    public async Task ApplyWipeDataFlagAsync(EdlSession session, ToolboxModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        var tables = await ReadPartitionMapAsync(session, ct);
        var misc = FindPartition(tables, "misc")
                   ?? throw new InvalidOperationException("No misc partition was found.");
        var wipe = Path.Combine(_paths.AndroidDirectory, "misc_wipedata.img");
        if (!File.Exists(wipe)) throw new FileNotFoundException("misc_wipedata.img is missing.", wipe);
        var wipeSize = new FileInfo(wipe).Length;
        if (wipeSize != misc.SizeBytes)
            throw new InvalidOperationException(
                $"misc_wipedata.img is {wipeSize} bytes, but the misc partition is {misc.SizeBytes} bytes. " +
                "Refusing a partial wipe-flag write.");
        var wipeSha = await ComputeSha256Async(wipe, ct);

        var folder = Path.Combine(_paths.BackupRoot, "wipe-backups");
        Directory.CreateDirectory(folder);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var backup = Path.Combine(folder, $"misc_before_wipe_{stamp}.img");
        await _edl.ReadPartitionAsync(session.Port, session.Memory, misc.Name, misc.Lun,
            misc.StartSector, misc.SectorCount, backup, session.WorkDirectory, ct);
        var backupInfo = new FileInfo(backup);
        if (backupInfo.Length != misc.SizeBytes)
            throw new InvalidDataException(
                $"misc backup is {backupInfo.Length} bytes, expected {misc.SizeBytes}. Nothing was written.");
        var backupSha = await ComputeSha256Async(backup, ct);
        var manifest = new UserPartitionBackupManifest
        {
            Product = model.Product,
            Memory = session.Memory,
            Partition = misc.Name,
            Lun = misc.Lun,
            StartSector = misc.StartSector,
            SectorCount = misc.SectorCount,
            SectorSize = misc.SectorSize,
            SizeBytes = misc.SizeBytes,
            BackupFile = Path.GetFileName(backup),
            Sha256 = backupSha,
            ImageFile = wipe,
            ImageSha256 = wipeSha
        };
        await File.WriteAllTextAsync(Path.Combine(folder, $"misc_before_wipe_{stamp}.json"),
            JsonSerializer.Serialize(manifest, JsonOptions), ct);
        await File.WriteAllTextAsync(backup + ".sha256", backupSha + Environment.NewLine, ct);
        _log.Info("tools", "misc saved before the data-wipe flag: " + backup);

        await WritePartitionAsync(session, misc, wipe, ct);
        var verify = Path.Combine(session.WorkDirectory,
            "wipe_verify_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await _edl.ReadPartitionAsync(session.Port, session.Memory, misc.Name, misc.Lun,
                misc.StartSector, misc.SectorCount, verify, session.WorkDirectory, ct);
            var verifySha = await ComputeSha256Async(verify, ct);
            if (!verifySha.Equals(wipeSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The misc readback does not match misc_wipedata.img. The original is saved at " + backup);
        }
        finally
        {
            try { if (File.Exists(verify)) File.Delete(verify); } catch { }
        }
        _log.Success("tools", "Factory reset flag written to misc and verified.");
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

    public PendingRestoreState GetPendingRestoreState()
    {
        var file = Path.Combine(_paths.BackupRoot, "pending-restore.json");
        if (!File.Exists(file)) return PendingRestoreState.Missing;
        try
        {
            var info = new FileInfo(file);
            if (info.Length <= 0 || info.Length > 64 * 1024)
                return Corrupt("pending-restore.json has an invalid size.");
            var marker = JsonSerializer.Deserialize<PendingRestoreMarker>(
                File.ReadAllText(file), JsonOptions);
            if (marker is null
                || marker.FormatVersion != 1
                || string.IsNullOrWhiteSpace(marker.Product)
                || string.IsNullOrWhiteSpace(marker.BackupFolder)
                || string.IsNullOrWhiteSpace(marker.Created))
                return Corrupt("pending-restore.json is incomplete or has an unknown format version.");
            if (!Directory.Exists(marker.BackupFolder)
                || !File.Exists(Path.Combine(marker.BackupFolder, "unlock-backup.json")))
                return Corrupt("pending-restore.json points to a missing backup folder or manifest.");
            return new PendingRestoreState(PendingRestoreStatus.Valid, marker, "");
        }
        catch (Exception ex)
        {
            _log.Error("unlock", "Could not read pending-restore.json: " + ex.Message);
            return Corrupt("pending-restore.json is corrupt: " + ex.Message);
        }
    }

    public PendingRestoreMarker? GetPendingRestore()
    {
        var state = GetPendingRestoreState();
        return state.Status == PendingRestoreStatus.Valid ? state.Marker : null;
    }

    public void EnsureNoDestructiveRecovery(bool allowPendingUnlock = false)
    {
        var state = GetPendingRestoreState();
        if (state.Status == PendingRestoreStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt unlock recovery marker exists. Destructive operations are blocked. " +
                "Keep " + Path.Combine(_paths.BackupRoot, "pending-restore.json") +
                " and restore the matching backup manually. " + state.Error);
        if (state.Status == PendingRestoreStatus.Valid && !allowPendingUnlock)
            throw new InvalidOperationException(
                "An unfinished unlock recovery is pending. Restore " + state.Marker!.BackupFolder +
                " before any other write operation.");

        var gpt = GetGptRecoveryState();
        if (gpt.Status == PendingRestoreStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt GPT recovery marker exists. Destructive operations are blocked. " +
                "Keep " + Path.Combine(_paths.BackupRoot, "gpt-recovery-required.json") + ". " + gpt.Error);
        if (gpt.Status == PendingRestoreStatus.Valid)
            throw new InvalidOperationException(
                "A failed GPT slot rollback is pending. Restore " + gpt.Marker!.BackupFolder +
                " before any other write operation.");
    }

    public PendingRestoreState GetGptRecoveryState()
    {
        var file = Path.Combine(_paths.BackupRoot, "gpt-recovery-required.json");
        if (!File.Exists(file)) return PendingRestoreState.Missing;
        try
        {
            var marker = JsonSerializer.Deserialize<GptRecoveryMarker>(File.ReadAllText(file), JsonOptions);
            if (marker is null || marker.FormatVersion != 1
                || string.IsNullOrWhiteSpace(marker.Product)
                || string.IsNullOrWhiteSpace(marker.BackupFolder)
                || string.IsNullOrWhiteSpace(marker.Created))
                return Corrupt("gpt-recovery-required.json is incomplete or has an unknown format version.");
            return new PendingRestoreState(PendingRestoreStatus.Valid,
                new PendingRestoreMarker
                {
                    Product = marker.Product,
                    BackupFolder = marker.BackupFolder,
                    Created = marker.Created
                }, "");
        }
        catch (Exception ex)
        {
            return Corrupt("gpt-recovery-required.json is corrupt: " + ex.Message);
        }
    }

    public void ClearPendingRestore(string? backupFolder = null)
    {
        var file = Path.Combine(_paths.BackupRoot, "pending-restore.json");
        if (!File.Exists(file)) return;
        var state = GetPendingRestoreState();
        if (state.Status != PendingRestoreStatus.Valid)
            throw new InvalidOperationException(
                "A corrupt pending restore marker must not be removed automatically. " + state.Error);
        if (!string.IsNullOrWhiteSpace(backupFolder)
            && !PathsEqual(state.Marker!.BackupFolder, backupFolder))
            return;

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

    private PendingRestoreState Corrupt(string error)
    {
        _log.Error("recovery", error);
        return new PendingRestoreState(PendingRestoreStatus.Corrupt, null, error);
    }

    private void WriteGptRecoveryMarker(string product, string backupFolder, string reason)
    {
        var marker = new GptRecoveryMarker
        {
            Product = product,
            BackupFolder = backupFolder,
            Reason = reason
        };
        WriteJsonAtomic(Path.Combine(_paths.BackupRoot, "gpt-recovery-required.json"), marker);
    }

    private void WritePendingRestore(UnlockBackupManifest manifest)
    {
        var marker = new PendingRestoreMarker
        {
            FormatVersion = 1,
            Product = manifest.Product,
            BackupFolder = manifest.BackupFolder,
            Created = manifest.Created
        };
        WriteJsonAtomic(Path.Combine(_paths.BackupRoot, "pending-restore.json"), marker);
    }

    private static void ValidateZeroFillImage(string file, PartitionLocation partition)
    {
        var info = new FileInfo(file);
        if (!info.Exists) throw new FileNotFoundException("Empty-image filler is missing.", file);
        if (info.Length != partition.SizeBytes)
            throw new InvalidOperationException(
                $"{Path.GetFileName(file)} is {info.Length} bytes, but partition {partition.Name} " +
                $"is {partition.SizeBytes} bytes. Refusing a partial erase.");
        using var stream = File.OpenRead(file);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
                if (buffer[i] != 0)
                    throw new InvalidDataException(
                        $"{Path.GetFileName(file)} is not zero-filled. Refusing to write it to {partition.Name}.");
        }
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

    public FullBackupManifest? FindLatestCompleteBackup(string product, string memory)
    {
        if (!Directory.Exists(_paths.BackupRoot)) return null;
        FullBackupManifest? best = null;
        var bestCreated = DateTimeOffset.MinValue;
        foreach (var folder in Directory.EnumerateDirectories(_paths.BackupRoot))
        {
            try
            {
                var manifest = LoadBackupManifest(folder);
                if (manifest is null
                    || !manifest.IsComplete
                    || manifest.Errors.Count > 0
                    || manifest.FormatVersion != FullBackupManifest.CurrentFormatVersion
                    || !manifest.Product.Equals(product, StringComparison.OrdinalIgnoreCase)
                    || !manifest.Memory.Equals(memory, StringComparison.OrdinalIgnoreCase)
                    || !PathsEqual(manifest.BackupFolder, folder))
                    continue;
                if (!DateTimeOffset.TryParse(manifest.Created, out var created)) created = DateTimeOffset.MinValue;
                if (best is null || created > bestCreated)
                {
                    best = manifest;
                    bestCreated = created;
                }
            }
            catch (Exception ex)
            {
                _log.Warn("backup", "Ignoring unreadable full backup manifest in " + folder + ": " + ex.Message);
            }
        }
        return best;
    }

    public async Task ValidateFullBackupForFlashAsync(FullBackupManifest backup,
        IReadOnlyList<PartitionTable> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (!backup.IsComplete || backup.Errors.Count > 0
            || backup.FormatVersion != FullBackupManifest.CurrentFormatVersion)
            throw new InvalidOperationException(
                "A complete full EDL backup is required before full flash. " + backup.BackupFolder +
                " is incomplete or unsupported.");
        if (tables.Count == 0)
            throw new InvalidOperationException(
                "No live GPT is available for the full-backup geometry check.");
        if (!Directory.Exists(backup.BackupFolder))
            throw new DirectoryNotFoundException(backup.BackupFolder);

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "last_parti", "mindowsesp", "mindowswin", "mindowsdat", "userdata"
        };
        var backupPartitions = backup.Partitions
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var live in tables.SelectMany(t => t.Partitions))
        {
            if (!excluded.Contains(live.Name) && !backupPartitions.Contains(live.Name))
                throw new InvalidOperationException(
                    "The full backup does not contain the live partition '" + live.Name +
                    "'. Create a new full backup before flashing.");
        }

        var sectorSize = EdlStorage.SectorSize(backup.Memory);
        foreach (var table in tables)
        {
            var name = "gpt_main" + table.Lun + ".bin";
            var entry = backup.GptFiles.FirstOrDefault(g =>
                g.File.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"The full backup has no {name}; refusing full flash.");
            var path = Path.Combine(backup.BackupFolder, entry.File);
            if (!File.Exists(path) || new FileInfo(path).Length != entry.SizeBytes)
                throw new InvalidDataException(
                    $"The full-backup GPT file is missing or has the wrong size: {entry.File}");
            if (!(await ComputeSha256Async(path, ct)).Equals(entry.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"The full-backup GPT file was modified: {entry.File}");
            var saved = GptParser.Parse(await File.ReadAllBytesAsync(path, ct), sectorSize, table.Lun);
            var live = GptParser.Parse(await File.ReadAllBytesAsync(table.GptFile, ct), sectorSize, table.Lun);
            if (!SameLayout(saved, live))
                throw new InvalidDataException(
                    $"The live GPT on LUN {table.Lun} does not match the full backup. " +
                    "Refusing to flash a package against an unexpected geometry.");
        }
    }
}
