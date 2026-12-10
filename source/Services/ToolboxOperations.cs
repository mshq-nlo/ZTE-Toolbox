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
    public const int CurrentFormatVersion = 4;
    public const string PolicyCompletenessScope = "policy-permitted-partitions";
    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public bool IsComplete { get; set; }
    public int ExpectedPartitions { get; set; }
    /// <summary>
    /// Live partitions that this backup intentionally does not contain. The list is
    /// written by BackupAllAsync; the flash preflight requires it to explain every
    /// live partition missing from <see cref="Partitions"/> instead of guessing.
    /// </summary>
    public List<string> ExcludedPartitions { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public string Product { get; set; } = "";
    public string Name { get; set; } = "";
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public string Memory { get; set; } = "";
    public string Slot { get; set; } = "";
    public string BackupFolder { get; set; } = "";
    /// <summary>Hashed, versioned physical-device identity captured for this backup.</summary>
    public DestructiveOperationIdentity? DeviceIdentity { get; set; }
    /// <summary>Device-specific NV/calibration partitions intentionally included.</summary>
    public List<string> DeviceSpecificPartitions { get; set; } = [];
    /// <summary>Device-specific partitions omitted because no verified identity was available.</summary>
    public List<string> ExcludedDeviceSpecificPartitions { get; set; } = [];
    /// <summary>
    /// IsComplete means every policy-permitted live partition was saved. It does not
    /// mean that userdata or intentionally excluded metadata was saved.
    /// </summary>
    public string CompletenessScope { get; set; } = PolicyCompletenessScope;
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
        WriteSessionMetadata(work, model, port, memory, programmer, "preparing");
        try
        {
            var resolved = await _edl.PrepareAsync(port, programmer, memory, model.EdlConfigurePlan, work, ct);
            WriteSessionMetadata(work, model, port, resolved, programmer, "ready");
            return new EdlSession(port, resolved, work, programmer);
        }
        catch (OperationCanceledException)
        {
            WriteSessionMetadata(work, model, port, memory, programmer, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            WriteSessionMetadata(work, model, port, memory, programmer, "failed",
                ex.GetType().Name + ": " + ex.Message);
            throw;
        }
    }

    public async Task SendProgrammerOnlyAsync(ToolboxModel model, int port, CancellationToken ct)
    {
        var programmer = _paths.ProgrammerPath(model.Product)
                         ?? throw new FileNotFoundException($"EDL programmer for {model.Product} is missing.");
        var work = _paths.NewWorkDirectory("edl-firehose-" + model.Product);
        var memory = EdlStorage.Normalize(model.StorageType);
        WriteSessionMetadata(work, model, port, memory, programmer, "preparing");
        try
        {
            var handoff = await _edl.SendProgrammerAsync(port, programmer, ct, work);
            if (!EdlStorage.IsSupported(memory))
                throw new InvalidOperationException(
                    "Storage type is not fixed for this model. Open the EDL session instead of using Send Firehose only.");
            await _edl.VerifyFirehoseAsync(port, memory, model.EdlConfigurePlan, work, handoff, ct);
            WriteSessionMetadata(work, model, port, memory, programmer, "ready");
        }
        catch (OperationCanceledException)
        {
            WriteSessionMetadata(work, model, port, memory, programmer, "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            WriteSessionMetadata(work, model, port, memory, programmer, "failed",
                ex.GetType().Name + ": " + ex.Message);
            throw;
        }
    }

    private void WriteSessionMetadata(string work, ToolboxModel model, int port, string memory,
        string programmer, string status, string? error = null)
    {
        try
        {
            var metadata = new
            {
                schemaVersion = 2,
                createdAt = DateTimeOffset.Now.ToString("O"),
                appVersion = typeof(ToolboxOperations).Assembly.GetName().Version?.ToString(),
                status,
                error,
                product = model.Product,
                model = model.EnglishName,
                comPort = port,
                storage = memory,
                sectorSize = EdlStorage.IsSupported(memory) ? EdlStorage.SectorSize(memory) : (int?)null,
                edlConfigurePlan = model.EdlConfigurePlan,
                programmerFile = Path.GetFileName(programmer),
                programmerSha256 = TryHashFile(programmer)
            };
            var path = Path.Combine(work, "session.json");
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp,
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        catch (Exception ex)
        {
            _log.Warn("edl", "Could not write session metadata: " + ex.Message);
        }
    }

    private static string? TryHashFile(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn("edl", $"LUN {lun} is unavailable or could not be read: {ex.Message}");
                continue;
            }

            List<GptPartition> parsed;
            GptHeaderInfo primaryInfo;
            try
            {
                primaryInfo = GptParser.ReadHeader(raw, sectorSize, 0);
                parsed = GptParser.ParseValidated(raw, sectorSize, lun, 0);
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

            LogGptDiagnostics(session, lun, "primary", primaryInfo, 0,
                (ulong)(raw.Length / sectorSize), raw.Length);

            var backupHeaderLba = primaryInfo.AlternateLba;
            if (backupHeaderLba == 0 || backupHeaderLba == primaryInfo.CurrentLba)
                throw new InvalidDataException($"LUN {lun} GPT has no usable backup header location.");

            var entryBytes = checked((long)primaryInfo.EntryCount * primaryInfo.EntrySize);
            var entrySectors = checked((ulong)((entryBytes + sectorSize - 1) / sectorSize));
            var backupHeaderFile = Path.Combine(session.WorkDirectory, $"gpt_backup_header{lun}.bin");
            var backupFile = Path.Combine(session.WorkDirectory, $"gpt_backup{lun}.bin");
            ulong backupStart;
            ulong backupSectors;
            try
            {
                // Read just the backup header first. Its PartitionEntryLBA is the
                // authoritative location of the entry array and is not always
                // immediately before the header on vendor layouts.
                await _edl.ReadSectorsAsync(session.Port, session.Memory, lun, backupHeaderLba,
                    1, backupHeaderFile, session.WorkDirectory, ct);
                var headerRaw = await File.ReadAllBytesAsync(backupHeaderFile, ct);
                var backupHeader = GptParser.ReadHeader(headerRaw, sectorSize, (long)backupHeaderLba);
                if (!backupHeader.HeaderCrcValid)
                    throw new InvalidDataException(
                        $"Backup GPT header CRC is invalid (stored 0x{backupHeader.StoredHeaderCrc:x8}, " +
                        $"computed 0x{backupHeader.ComputedHeaderCrc:x8}).");
                if (backupHeader.CurrentLba != backupHeaderLba)
                    throw new InvalidDataException(
                        $"Backup GPT header is at LBA {backupHeaderLba}, but its CurrentLBA is " +
                        $"{backupHeader.CurrentLba}.");
                if (backupHeader.EntryCount != primaryInfo.EntryCount
                    || backupHeader.EntrySize != primaryInfo.EntrySize)
                    throw new InvalidDataException(
                        "Primary and backup GPT entry counts/sizes do not match.");
                if (backupHeader.PartitionEntryLba == 0)
                    throw new InvalidDataException("Backup GPT PartitionEntryLBA is zero.");

                var entryEnd = checked(backupHeader.PartitionEntryLba + entrySectors);
                var headerEnd = checked(backupHeaderLba + 1);
                backupStart = Math.Min(backupHeader.PartitionEntryLba, backupHeaderLba);
                var backupEnd = Math.Max(entryEnd, headerEnd);
                if (backupStart == 0 || backupEnd <= backupStart)
                    throw new InvalidDataException("Backup GPT range is invalid.");
                backupSectors = checked(backupEnd - backupStart);
                var maxBackupSectors = checked((ulong)(4L * 1024 * 1024 / sectorSize + 1));
                if (backupSectors > maxBackupSectors)
                    throw new InvalidDataException(
                        $"Backup GPT read range is unexpectedly large: {backupSectors} sectors.");

                await _edl.ReadSectorsAsync(session.Port, session.Memory, lun, backupStart,
                    checked((int)backupSectors), backupFile, session.WorkDirectory, ct);
                var backupRaw = await File.ReadAllBytesAsync(backupFile, ct);
                var backupInfo = GptParser.ReadHeader(backupRaw, sectorSize, (long)backupStart);
                var backupParsed = GptParser.ParseValidated(backupRaw, sectorSize, lun, (long)backupStart);
                GptParser.ValidateBackupAgainstPrimary(primaryInfo, backupInfo, backupStart, backupSectors);
                if (!SameLayout(parsed, backupParsed))
                    throw new InvalidDataException(
                        $"LUN {lun}: primary and backup GPT layouts do not match.");
                LogGptDiagnostics(session, lun, "backup", backupInfo, backupStart, backupSectors, backupRaw.Length);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (requireValidGpt)
                    throw new InvalidDataException(
                        $"LUN {lun}: the backup GPT could not be validated: {ex.Message}", ex);
                _log.Warn("edl", $"LUN {lun}: backup GPT was not validated: {ex.Message}");
                backupFile = "";
                backupStart = 0;
                backupSectors = 0;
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

    private void LogGptDiagnostics(EdlSession session, int lun, string copy, GptHeaderInfo info,
        ulong readStartLba, ulong readSectors, long fileBytes)
    {
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        var entriesEnd = info.PartitionEntryLba + (ulong)Math.Max(info.EntrySectors, 0);
        var readEnd = readStartLba + readSectors;
        var summary =
            $"storage={session.Memory}; sectorSize={sectorSize}; lun={lun}; copy={copy}; " +
            $"fileBytes={fileBytes}; readLba={readStartLba}..{readEnd - 1}; " +
            $"headerLba={info.CurrentLba}; alternateLba={info.AlternateLba}; " +
            $"entryLba={info.PartitionEntryLba}..{entriesEnd - 1}; entries={info.EntryCount}x{info.EntrySize}; " +
            $"headerOffset={info.HeaderOffset}; entriesOffset={info.EntriesOffset}; " +
            $"bufferStartLba={info.BufferStartLba}; " +
            $"headerCrc=0x{info.StoredHeaderCrc:x8}/0x{info.ComputedHeaderCrc:x8}; " +
            $"entriesCrc=0x{info.StoredEntriesCrc:x8}/0x{info.ComputedEntriesCrc:x8}";
        _log.Info("edl-gpt", summary);
        try
        {
            var trace = Path.Combine(session.WorkDirectory, "port_trace.txt");
            var block = $"[ZTE-TOOLBOX-GPT]{Environment.NewLine}" +
                        $"time={DateTime.UtcNow:O}{Environment.NewLine}" +
                        summary.Replace("; ", Environment.NewLine, StringComparison.Ordinal) +
                        Environment.NewLine;
            File.AppendAllText(trace, block);
        }
        catch (Exception ex)
        {
            _log.Trace("edl-gpt", "Could not append GPT diagnostics to port_trace.txt: " + ex.Message);
        }
    }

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
        PartitionLocation partition, string image, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(partition);
        EnsureNoDestructiveRecovery();
        EnsureNoPartitionRecovery();
        if (PartitionSafetyPolicy.IsGptMetadata(partition.Name))
            throw new InvalidOperationException(
                "Writing the GPT through the selected-partition flow is not allowed. " +
                "Use the dedicated GPT/slot transaction flow.");
        if (!File.Exists(image)) throw new FileNotFoundException("Image not found", image);
        PartitionWriteGuard.EnsureWritableImage(image, allowSparse: false);
        var fileSize = new FileInfo(image).Length;
        if (fileSize != partition.SizeBytes)
            throw new InvalidOperationException(
                $"Image size {fileSize} does not match partition {partition.Name} " +
                $"({partition.SizeBytes} bytes). Refusing a partial or over-sized write.");
        if (PartitionSafetyPolicy.RequiresDeviceIdentity(partition.Name)
            && (identity is null || !identity.Verified))
            throw new InvalidOperationException(
                $"Partition {partition.Name} contains device-specific calibration/NV data. " +
                "A verified physical-device identity is required before writing it.");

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

        var journalStore = new PartitionWriteJournalStore(_paths.BackupRoot);
        var journal = new PartitionWriteJournal
        {
            OperationId = Guid.NewGuid().ToString("N"),
            Product = model.Product,
            Model = model.Name,
            Memory = EdlStorage.Normalize(session.Memory),
            Lun = partition.Lun,
            Partition = partition.Name,
            StartSector = partition.StartSector,
            SectorCount = partition.SectorCount,
            SectorSize = partition.SectorSize,
            SizeBytes = partition.SizeBytes,
            BackupFile = backupFile,
            BackupSizeBytes = backupInfo.Length,
            BackupSha256 = backupSha,
            ImageFile = Path.GetFullPath(image),
            ImageSizeBytes = fileSize,
            ImageSha256 = imageSha,
            State = PartitionWriteJournalStates.Prepared
        };
        journalStore.Save(journal);
        journal.State = PartitionWriteJournalStates.WriteStarted;
        journal.Updated = DateTimeOffset.Now.ToString("O");
        journalStore.Save(journal);

        try
        {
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

            journal.State = PartitionWriteJournalStates.Verified;
            journal.Updated = DateTimeOffset.Now.ToString("O");
            journal.Error = null;
            journalStore.Save(journal);
            _log.Success("partition", $"{partition.Name} written and verified against the image SHA-256.");
        }
        catch (OperationCanceledException ex)
        {
            MarkPartitionRecoveryRequired(journalStore, journal, ex.Message);
            throw new OperationCanceledException(
                $"The write of {partition.Name} was cancelled after it started and requires recovery. " +
                $"Original backup: {backupFile}. Journal: {journalStore.JournalPath}.", ex, ct);
        }
        catch (Exception ex)
        {
            MarkPartitionRecoveryRequired(journalStore, journal, ex.Message);
            throw new InvalidOperationException(
                $"The write of {partition.Name} failed after it started and requires recovery. " +
                $"Original backup: {backupFile}. Journal: {journalStore.JournalPath}. " + ex.Message, ex);
        }
    }

    public async Task WriteManualPartitionAsync(EdlSession session, ToolboxModel model,
        PartitionLocation partition, string image, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(partition);
        EnsureNoDestructiveRecovery();
        EnsureNoPartitionRecovery();
        if (PartitionSafetyPolicy.IsGptMetadata(partition.Name))
            throw new InvalidOperationException(
                "Writing the GPT or GPT metadata through the manual partition flow is not allowed. " +
                "Use the dedicated GPT/slot tools so both GPT copies stay consistent.");
        var current = await ResolveCurrentPartitionAsync(session, partition, ct);
        string? expanded = null;
        try
        {
            PartitionWriteGuard.EnsureWritableImage(image, allowSparse: true);
            if (EdlService.IsSparse(image))
            {
                var declaredSize = SparseImage.GetDeclaredExpandedSize(image);
                if (declaredSize > current.SizeBytes)
                    throw new InvalidOperationException(
                        $"Sparse image declares {declaredSize} expanded bytes, but partition " +
                        $"{current.Name} is only {current.SizeBytes} bytes. Refusing to expand it.");
                var sparseInfo = await Task.Run(
                    () => SparseImage.Validate(image, ct, current.SizeBytes), ct);
                if (sparseInfo.ExpandedSize > current.SizeBytes)
                    throw new InvalidOperationException(
                        $"Sparse image expands to {sparseInfo.ExpandedSize} bytes, but partition " +
                        $"{current.Name} is only {current.SizeBytes} bytes. Refusing to expand it.");
                var expandedImage = Path.Combine(session.WorkDirectory, $"manual_{Guid.NewGuid():N}.img");
                expanded = expandedImage;
                var source = image;
                await Task.Run(() => SparseImage.ExpandToFile(source, expandedImage, ct,
                    current.SizeBytes, sparseInfo), ct);
                image = expandedImage;
                PartitionWriteGuard.EnsureWritableImage(image, allowSparse: false);
            }

            var imageSize = new FileInfo(image).Length;
            if (PartitionSafetyPolicy.RequiresFullSizeImage(partition.Name)
                && imageSize != partition.SizeBytes)
                throw new InvalidOperationException(
                    $"Partition {partition.Name} is a sensitive boot-chain or device-specific " +
                    $"partition. It requires a full-size image of exactly {partition.SizeBytes} bytes; " +
                    $"the selected image is {imageSize} bytes. Partial writes are refused.");
            if (PartitionSafetyPolicy.RequiresDeviceIdentity(partition.Name)
                && (identity is null || !identity.Verified))
                throw new InvalidOperationException(
                    $"Partition {partition.Name} contains device-specific calibration/NV data. " +
                    "A verified physical-device identity is required before writing it.");

            await WritePartitionAsync(session, current, image, ct, model);
        }
        finally
        {
            if (expanded is not null)
            {
                try { File.Delete(expanded); } catch { }
            }
        }
    }

    public static FlashXmlPlan BuildFlashPlan(string folder, string memory, bool requireAllLuns) =>
        FlashXmlPlanner.Build(folder, memory, requireAllLuns);

    public async Task FlashXmlFolderAsync(EdlSession session, FlashXmlPlan plan,
        FlashPlanSnapshot snapshot, FullBackupManifest requiredBackup, bool abLayout,
        CancellationToken ct, IProgress<BackupProgress>? progress = null, ToolboxModel? model = null,
        DestructiveOperationIdentity? identity = null)
    {
        EnsureNoDestructiveRecovery();
        EnsureNoPartitionRecovery();
        plan.ValidateForMemory(session.Memory);
        foreach (var ignored in plan.Ignored)
            _log.Info("flash", "Ignoring: " + ignored);

        var tables = await ReadPartitionMapAsync(session, ct, progress);
        plan.ValidateAgainstGpt(tables, session.Memory);
        await ValidateFullBackupForFlashAsync(requiredBackup, model?.Product, session.Memory,
            tables, ct, identity);

        // Rehash the exact XML and image bytes immediately before Firehose. This is
        // the last gate against a package changed during EDL connect/wait.
        await plan.VerifySnapshotAsync(snapshot, ct);
        var imageHashes = await plan.ComputeImageHashesAsync(ct, tables);
        var journalStore = new DestructiveOperationJournalStore(_paths.BackupRoot);
        var journal = new DestructiveOperationJournal
        {
            OperationType = DestructiveOperationTypes.FullFlash,
            Product = model?.Product ?? requiredBackup.Product,
            Model = model?.Name ?? "",
            Memory = EdlStorage.Normalize(session.Memory),
            SectorSize = EdlStorage.SectorSize(session.Memory),
            DeviceIdentity = identity,
            SourceFolder = Path.GetFullPath(plan.Folder),
            RollbackBackupFolder = Path.GetFullPath(requiredBackup.BackupFolder),
            State = DestructiveOperationStates.Prepared
        };
        foreach (var input in snapshot.XmlFiles.Concat(snapshot.Images))
        {
            var path = Path.GetFullPath(Path.Combine(plan.Folder,
                input.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            journal.Inputs.Add(new DestructiveOperationInput
            {
                File = path,
                SizeBytes = input.Length,
                Sha256 = input.Sha256
            });
        }
        foreach (var image in imageHashes)
        {
            var path = Path.GetFullPath(Path.Combine(plan.Folder,
                image.FileName.Replace('/', Path.DirectorySeparatorChar)));
            journal.Steps.Add(new DestructiveOperationStep
            {
                Id = image.Lun.ToString(CultureInfo.InvariantCulture) + "|" + image.Label,
                Kind = "partition",
                Name = image.Label,
                Lun = image.Lun,
                StartSector = image.StartSector,
                SectorCount = image.SectorCount,
                SectorSize = image.SectorSize,
                Sparse = image.Sparse,
                SourceFile = path,
                SourceSizeBytes = image.Length,
                SourceSha256 = image.Sha256,
                Sensitive = PartitionSafetyPolicy.IsSensitive(image.Label)
            });
        }
        if (journal.Steps.Count == 0)
            throw new InvalidDataException("The firmware package has no image programs to journal.");
        journalStore.Save(journal);

        try
        {
            journal.State = DestructiveOperationStates.WriteStarted;
            journalStore.Save(journal);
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
            journal.State = DestructiveOperationStates.CompletedToolReported;
            journal.CurrentStepIndex = journal.Steps.Count;
            journal.LastConfirmedStepIndex = journal.Steps.Count - 1;
            journal.Error = null;
            journalStore.Save(journal);
            progress?.Report(new BackupProgress(100,
                "Flashing complete; tool reported success and GPT was verified."));
        }
        catch (OperationCanceledException ex)
        {
            MarkDestructiveRecoveryRequired(journalStore, journal,
                "Full flash was cancelled after writing started: " + ex.Message);
            throw new OperationCanceledException(
                "The full flash was cancelled after writing started. Recovery is required. " +
                "Journal: " + journalStore.JournalPath + ". " + ex.Message, ex, ct);
        }
        catch (Exception ex)
        {
            MarkDestructiveRecoveryRequired(journalStore, journal,
                "Full flash failed after writing started: " + ex.Message);
            throw new InvalidOperationException(
                "The full flash failed after writing started. Recovery is required. " +
                "Journal: " + journalStore.JournalPath + ". " + ex.Message, ex);
        }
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
        bool includeUserData, IProgress<BackupProgress>? progress, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        var tables = await ReadPartitionMapAsync(session, ct, progress);
        if (tables.Count == 0) throw new InvalidOperationException("No GPT partitions were readable.");
        var folder = _paths.CreateBackupFolder(model.Product);
        var images = Path.Combine(folder, "images");
        Directory.CreateDirectory(images);
        _log.Info("backup", "Backup folder: " + folder);

        if (identity is not null)
        {
            var identityError = DeviceIdentityService.Validate(identity);
            if (identityError is not null)
                throw new InvalidOperationException(
                    "The full backup device identity is not usable: " + identityError);
        }
        var manifest = new FullBackupManifest
        {
            Product = model.Product,
            Name = model.Name,
            Memory = session.Memory,
            Slot = slot,
            BackupFolder = folder,
            DeviceIdentity = identity
        };
        var usedImageFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "last_parti", "mindowsesp", "mindowswin", "mindowsdat"
        };
        if (!includeUserData) excluded.Add("userdata");

        if (identity is null || !identity.Verified)
        {
            foreach (var partition in tables.SelectMany(t => t.Partitions))
            {
                if (PartitionSafetyPolicy.RequiresDeviceIdentity(partition.Name)
                    && excluded.Add(partition.Name))
                    manifest.ExcludedDeviceSpecificPartitions.Add(partition.Name);
            }
        }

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
            var primaryGptBytes = checked((long)PrimaryGptSectors(session.Memory) *
                                          EdlStorage.SectorSize(session.Memory));
            var primarySource = new FileInfo(table.GptFile);
            if (!primarySource.Exists || primarySource.Length < primaryGptBytes)
                throw new InvalidDataException(
                    $"The primary GPT read for LUN {table.Lun} is shorter than " +
                    $"{primaryGptBytes} bytes. Backup is blocked.");
            File.Copy(table.GptFile, gptTarget, overwrite: true);
            using (var stream = new FileStream(gptTarget, FileMode.Open, FileAccess.Write,
                       FileShare.None))
                stream.SetLength(primaryGptBytes);
            manifest.GptFiles.Add(new BackupFileEntry
            {
                File = gptName,
                SizeBytes = primaryGptBytes,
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
                catch (OperationCanceledException)
                {
                    throw;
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
        manifest.ExcludedPartitions = tables.SelectMany(t => t.Partitions)
            .Where(p => excluded.Contains(p.Name))
            .Select(p => p.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        manifest.DeviceSpecificPartitions = tables.SelectMany(t => t.Partitions)
            .Where(p => !excluded.Contains(p.Name)
                        && PartitionSafetyPolicy.RequiresDeviceIdentity(p.Name))
            .Select(p => p.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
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
        bool abLayout, IProgress<BackupProgress>? progress, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        EnsureNoDestructiveRecovery();
        EnsureNoPartitionRecovery();
        var plan = await PrepareRestorePlanAsync(session, backupFolder, model, abLayout, identity,
            allowSavedGptExtras: true, ct);
        var store = new DestructiveOperationJournalStore(_paths.BackupRoot);
        var journal = plan.Journal;
        store.Save(journal);
        await ExecuteRestoreAsync(session, model, abLayout, journal, store, progress, ct);
    }

    /// <summary>
    /// Safe continuation of the exact Full Restore recorded in the operation
    /// journal. Every input hash, the live GPT geometry and the device identity are
    /// revalidated first. Steps whose current content already matches the target
    /// SHA-256 are skipped; every other step is written and read back.
    /// </summary>
    public async Task ResumeFullRestoreAsync(EdlSession session, ToolboxModel model,
        bool abLayout, IProgress<BackupProgress>? progress, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var store = new DestructiveOperationJournalStore(_paths.BackupRoot);
        var state = store.GetState();
        if (state.Status == DestructiveOperationStatus.Missing)
            throw new InvalidOperationException("No destructive operation recovery is required.");
        if (state.Status == DestructiveOperationStatus.Corrupt)
            throw new InvalidOperationException(
                "The destructive operation journal is corrupt. Automatic resume is blocked. " +
                "Keep " + store.JournalPath + ". " + state.Error);
        if (state.Status is DestructiveOperationStatus.Verified
            or DestructiveOperationStatus.CompletedToolReported)
            throw new InvalidOperationException(
                $"The {state.Journal!.OperationType} operation is already in terminal state " +
                $"'{state.Journal.State}'. No recovery is required.");
        var existing = state.Journal!;
        if (existing.OperationType != DestructiveOperationTypes.FullRestore)
            throw new InvalidOperationException(
                "The pending destructive operation is not a Full Restore; it cannot be resumed here.");
        if (!DeviceIdentityService.IsSameVerifiedDevice(existing.DeviceIdentity, identity))
            throw new InvalidOperationException(
                "The current physical-device identity does not match the identity recorded for " +
                "this restore. Refusing to resume on a different phone.");

        await VerifyJournalInputsAsync(existing, ct);
        var gptIndex = existing.Steps.FindIndex(step => step.Kind == "gpt");
        var gptStepPending = gptIndex >= 0
            && existing.LastConfirmedStepIndex < gptIndex
            && existing.CurrentStepIndex >= gptIndex;
        if (gptStepPending)
        {
            await RecoverUnconfirmedGptStepAsync(session, existing, store, progress, ct);
        }

        var plan = await PrepareRestorePlanAsync(session, existing.SourceFolder, model, abLayout,
            identity, allowSavedGptExtras: true, ct);
        if (!JournalStepsMatch(existing, plan.Journal))
            throw new InvalidDataException(
                "The live GPT, backup manifest or input hashes no longer match the recorded " +
                "operation steps. Automatic resume is blocked.");
        await VerifyJournalInputsAsync(existing, ct);
        var start = existing.CurrentStepIndex;
        if (start < 0 || start > existing.Steps.Count)
            throw new InvalidDataException("The operation journal has an invalid resume step.");
        await ExecuteRestoreAsync(session, model, abLayout, existing, store, progress, ct,
            startIndex: start, skipAlreadyVerified: true);
    }

    public const string FullFlashRollbackJournalFileName = "full-flash-rollback-journal.json";

    /// <summary>
    /// Restores the pre-flash backup after an interrupted Full Flash. The rollback
    /// plan is built only from the verified backup manifest and its GPT files, not
    /// from the live GPT, because the flash may have left the live GPT torn. The
    /// original Full Flash journal is not marked rolled back until the child
    /// rollback journal has verified every partition and both GPT copies.
    /// </summary>
    public async Task RollbackInterruptedFlashAsync(EdlSession session, ToolboxModel model,
        bool abLayout, IProgress<BackupProgress>? progress, CancellationToken ct,
        DestructiveOperationIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var store = new DestructiveOperationJournalStore(_paths.BackupRoot);
        var state = store.GetState();
        if (state.Status == DestructiveOperationStatus.Missing)
            throw new InvalidOperationException("No destructive operation recovery is required.");
        if (state.Status == DestructiveOperationStatus.Corrupt)
            throw new InvalidOperationException(
                "The destructive operation journal is corrupt. Automatic rollback is blocked. " +
                "Keep " + store.JournalPath + ". " + state.Error);
        var original = state.Journal!;
        if (original.OperationType != DestructiveOperationTypes.FullFlash)
            throw new InvalidOperationException(
                "The pending destructive operation is not a Full Flash; it cannot be rolled back here.");
        if (state.Status == DestructiveOperationStatus.RolledBack)
        {
            _log.Info("rollback", "The interrupted full flash has already been rolled back.");
            return;
        }
        if (state.Status is not (DestructiveOperationStatus.WriteStarted
            or DestructiveOperationStatus.RecoveryRequired))
            throw new InvalidOperationException(
                $"The full flash is in state '{original.State}' and did not start writing. " +
                "No rollback is required.");
        if (string.IsNullOrWhiteSpace(original.RollbackBackupFolder)
            || !Directory.Exists(original.RollbackBackupFolder))
            throw new DirectoryNotFoundException(
                "The pre-flash rollback backup folder recorded in the journal is missing: " +
                original.RollbackBackupFolder);
        if (!DeviceIdentityService.IsSameVerifiedDevice(original.DeviceIdentity, identity))
            throw new InvalidOperationException(
                "The current physical-device identity does not match the identity recorded for " +
                "this flash. Refusing to roll back a different phone.");

        var plan = await BuildRollbackPlanAsync(session, original.RollbackBackupFolder, model,
            abLayout, identity, ct);
        var rollbackStore = new DestructiveOperationJournalStore(_paths.BackupRoot,
            FullFlashRollbackJournalFileName);
        var childState = rollbackStore.GetState();
        if (childState.Status == DestructiveOperationStatus.Corrupt)
            throw new InvalidDataException(
                "The full-flash rollback journal is corrupt. Automatic rollback is blocked. " +
                "Keep " + rollbackStore.JournalPath + ". " + childState.Error);

        DestructiveOperationJournal child;
        if (childState.Journal is { } existing)
        {
            if (existing.OperationType != DestructiveOperationTypes.FullFlashRollback
                || !string.Equals(existing.ParentOperationId, original.OperationId,
                    StringComparison.Ordinal))
                throw new InvalidDataException(
                    "The full-flash rollback journal does not belong to the pending full flash.");
            if (childState.Status is DestructiveOperationStatus.Verified
                or DestructiveOperationStatus.CompletedToolReported)
            {
                original.State = DestructiveOperationStates.RolledBack;
                original.Error = null;
                store.Save(original);
                _log.Info("rollback", "The full-flash rollback was already completed and verified.");
                return;
            }
            if (childState.Status is not (DestructiveOperationStatus.Prepared
                or DestructiveOperationStatus.WriteStarted
                or DestructiveOperationStatus.RecoveryRequired))
                throw new InvalidDataException(
                    $"The full-flash rollback journal has an unexpected state '{existing.State}'.");
            if (!JournalStepsMatch(existing, plan.Journal))
                throw new InvalidDataException(
                    "The rollback backup manifest or its GPT files changed after the rollback " +
                    "plan was recorded. Automatic rollback is blocked.");
            await VerifyJournalInputsAsync(existing, ct);
            var gptIndex = existing.Steps.FindIndex(step => step.Kind == "gpt");
            if (gptIndex >= 0
                && existing.LastConfirmedStepIndex < gptIndex
                && existing.CurrentStepIndex >= gptIndex)
            {
                await RecoverUnconfirmedGptStepAsync(session, existing, rollbackStore, progress, ct);
            }
            child = existing;
        }
        else
        {
            child = plan.Journal;
            child.OperationType = DestructiveOperationTypes.FullFlashRollback;
            child.ParentOperationId = original.OperationId;
            child.State = DestructiveOperationStates.Prepared;
            rollbackStore.Save(child);
        }

        var start = Math.Clamp(child.CurrentStepIndex, 0, child.Steps.Count);
        await ExecuteRestoreAsync(session, model, abLayout, child, rollbackStore, progress, ct,
            startIndex: start, skipAlreadyVerified: true);

        original.State = DestructiveOperationStates.RolledBack;
        original.Error = null;
        original.CurrentStepIndex = original.Steps.Count;
        if (original.Steps.Count > 0)
            original.LastConfirmedStepIndex = original.Steps.Count - 1;
        store.Save(original);
        _log.Success("rollback",
            "Interrupted full flash rolled back from the pre-flash backup; every partition " +
            "and both GPT copies were read back and verified.");
        progress?.Report(new BackupProgress(100,
            "Rollback complete: every partition and both GPT copies were verified."));
    }

    /// <summary>
    /// Builds the rollback journal from the backup manifest and the backup's own
    /// primary/backup GPT files. It deliberately never reads the live GPT: the
    /// interrupted flash is exactly what may have made it invalid. Each manifest
    /// partition is proven to exist in the backed-up GPT layout before a step is
    /// created.
    /// </summary>
    private async Task<RollbackPlan> BuildRollbackPlanAsync(EdlSession session,
        string backupFolder, ToolboxModel model, bool abLayout,
        DestructiveOperationIdentity? identity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(backupFolder) || !Directory.Exists(backupFolder))
            throw new DirectoryNotFoundException(
                "The pre-flash rollback backup folder does not exist: " + backupFolder);
        var folder = Path.GetFullPath(backupFolder);
        var manifest = LoadBackupManifest(folder)
                       ?? throw new InvalidDataException(
                           "backup.json is missing. The pre-flash rollback backup cannot be used.");
        if (manifest.FormatVersion != FullBackupManifest.CurrentFormatVersion)
            throw new InvalidOperationException(
                $"The rollback backup uses format {manifest.FormatVersion}; this version " +
                $"requires format {FullBackupManifest.CurrentFormatVersion}. Rollback is blocked.");
        if (string.IsNullOrWhiteSpace(manifest.Product)
            || !manifest.Product.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The rollback backup is for '{manifest.Product}', not '{model.Product}'. " +
                "Rollback is blocked.");
        if (string.IsNullOrWhiteSpace(manifest.Memory)
            || !EdlStorage.Normalize(manifest.Memory).Equals(EdlStorage.Normalize(session.Memory),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The rollback backup is for {manifest.Memory} storage, but this session is " +
                $"{session.Memory}. Rollback is blocked.");
        if (!manifest.IsComplete || manifest.Errors.Count > 0)
            throw new InvalidDataException(
                "The rollback backup is marked incomplete. Rollback is blocked: " +
                string.Join(" | ", manifest.Errors));
        if (manifest.Partitions.Count == 0
            || manifest.ExpectedPartitions != manifest.Partitions.Count)
            throw new InvalidDataException(
                "The rollback backup manifest does not contain the expected partition set.");
        if (abLayout && manifest.Slot is not ("a" or "b"))
            throw new InvalidDataException(
                "The rollback backup does not identify a valid A/B slot. Rollback is blocked.");
        var identityError = DeviceIdentityService.Validate(identity);
        if (identityError is not null)
            throw new InvalidOperationException(
                "The current physical-device identity could not be verified. Rollback is blocked. " +
                identityError);
        var backupIdentityError = DeviceIdentityService.Validate(manifest.DeviceIdentity);
        if (backupIdentityError is not null)
            throw new InvalidOperationException(
                "The rollback backup has no usable physical-device identity. " + backupIdentityError);
        if (!DeviceIdentityService.IsSameVerifiedDevice(manifest.DeviceIdentity, identity))
            throw new InvalidOperationException(
                "The rollback backup belongs to a different physical device (token " +
                DeviceIdentityService.ShortToken(manifest.DeviceIdentity) + " vs " +
                DeviceIdentityService.ShortToken(identity) + "). Rollback is blocked.");

        var sectorSize = EdlStorage.SectorSize(session.Memory);
        if (manifest.Partitions.Any(p => p.SectorSize != sectorSize))
            throw new InvalidDataException(
                "The rollback backup uses a different sector size. Rollback is blocked.");

        var gptByLun = new Dictionary<int, (BackupFileEntry Primary, BackupFileEntry Backup,
            List<GptPartition> Layout)>();
        foreach (var group in manifest.GptFiles.GroupBy(g => GptLun(g.File)))
        {
            var lun = group.Key;
            var primaryEntry = group.FirstOrDefault(g =>
                Regex.IsMatch(Path.GetFileName(g.File), @"^gpt_main\d+\.bin$",
                    RegexOptions.IgnoreCase));
            var backupEntry = group.FirstOrDefault(g =>
                Regex.IsMatch(Path.GetFileName(g.File), @"^gpt_backup\d+\.bin$",
                    RegexOptions.IgnoreCase));
            if (primaryEntry is null || backupEntry is null)
                throw new InvalidDataException(
                    $"The rollback backup has no complete GPT pair for LUN {lun}. Rollback is blocked.");
            if (gptByLun.ContainsKey(lun))
                throw new InvalidDataException(
                    $"The rollback backup has duplicate GPT data for LUN {lun}.");
            var primarySectors = PrimaryGptSectors(session.Memory);
            var primaryBytesExpected = checked((long)primarySectors * sectorSize);
            var primaryPath = ResolveBackupPath(folder, primaryEntry.File, "Rollback primary GPT");
            var backupPath = ResolveBackupPath(folder, backupEntry.File, "Rollback backup GPT");
            await VerifyBackupFileAsync(primaryPath, primaryBytesExpected, primaryEntry.Sha256,
                $"Rollback primary GPT LUN {lun}", ct);

            var backupInfo = new FileInfo(backupPath);
            if (!backupInfo.Exists || backupInfo.Length <= 0
                || backupInfo.Length % sectorSize != 0)
                throw new InvalidDataException(
                    $"The rollback backup GPT LUN {lun} has an invalid size. Rollback is blocked.");
            var backupSectors = checked((ulong)(backupInfo.Length / sectorSize));
            await VerifyBackupFileAsync(backupPath, backupInfo.Length, backupEntry.Sha256,
                $"Rollback backup GPT LUN {lun}", ct);

            var primaryBytes = await File.ReadAllBytesAsync(primaryPath, ct);
            var backupBytes = await File.ReadAllBytesAsync(backupPath, ct);
            List<GptPartition> primaryLayout;
            List<GptPartition> backupLayout;
            try
            {
                primaryLayout = GptParser.Parse(primaryBytes, sectorSize, lun);
                backupLayout = GptParser.Parse(backupBytes, sectorSize, lun);
            }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            {
                throw new InvalidDataException(
                    $"The rollback backup GPT LUN {lun} cannot be parsed. " + ex.Message, ex);
            }
            if (!SameLayout(primaryLayout, backupLayout))
                throw new InvalidDataException(
                    $"The rollback backup primary and backup GPT for LUN {lun} differ.");
            var alternateLba = GptParser.ReadAlternateLba(primaryBytes, sectorSize);
            if (alternateLba == 0 || backupSectors == 0
                || alternateLba + 1 < backupSectors
                || alternateLba + 1 - backupSectors == 0)
                throw new InvalidDataException(
                    $"The rollback backup GPT LUN {lun} has invalid backup coordinates.");
            gptByLun[lun] = (primaryEntry, backupEntry, primaryLayout);
        }
        if (gptByLun.Count == 0)
            throw new InvalidDataException(
                "The rollback backup contains no GPT files. Rollback is blocked.");

        var journal = new DestructiveOperationJournal
        {
            OperationType = DestructiveOperationTypes.FullFlashRollback,
            Product = manifest.Product,
            Model = model.Name,
            Memory = EdlStorage.Normalize(session.Memory),
            SectorSize = sectorSize,
            DeviceIdentity = identity,
            SourceFolder = folder,
            ManifestFile = Path.Combine(folder, "backup.json"),
            ManifestSha256 = await ComputeSha256Async(Path.Combine(folder, "backup.json"), ct),
            RollbackBackupFolder = folder,
            State = DestructiveOperationStates.Prepared
        };
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            journal.ManifestFile
        };
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Partitions)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Name) || !seenNames.Add(entry.Name))
                throw new InvalidDataException(
                    "The rollback backup has an empty or duplicate partition name.");
            if (entry.Lun < 0 || entry.Lun > 5
                || entry.SectorCount == 0
                || entry.SectorSize != sectorSize
                || !gptByLun.TryGetValue(entry.Lun, out var gpt)
                || !gpt.Layout.Any(p =>
                    p.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)
                    && p.FirstLba == entry.StartSector
                    && p.SectorCount == entry.SectorCount))
                throw new InvalidDataException(
                    $"Rollback partition {entry.Name} does not match the backed-up GPT layout. " +
                    "Rollback is blocked.");
            var expectedSize = checked((long)entry.SectorCount * sectorSize);
            var path = ResolveBackupPath(folder, entry.File, "Rollback partition " + entry.Name);
            await VerifyBackupFileAsync(path, expectedSize, entry.Sha256,
                "Rollback partition " + entry.Name, ct);
            journal.Steps.Add(new DestructiveOperationStep
            {
                Id = $"partition|{entry.Lun}|{entry.Name}",
                Kind = "partition",
                Name = entry.Name,
                Lun = entry.Lun,
                StartSector = entry.StartSector,
                SectorCount = entry.SectorCount,
                SectorSize = sectorSize,
                SourceFile = path,
                SourceSizeBytes = expectedSize,
                SourceSha256 = entry.Sha256 ?? "",
                Sensitive = PartitionSafetyPolicy.IsSensitive(entry.Name)
            });
            if (inputs.Add(path))
            {
                journal.Inputs.Add(new DestructiveOperationInput
                {
                    File = path,
                    SizeBytes = expectedSize,
                    Sha256 = entry.Sha256 ?? ""
                });
            }
        }

        foreach (var pair in gptByLun.OrderBy(p => p.Key))
        {
            var lun = pair.Key;
            var primaryPath = ResolveBackupPath(folder, pair.Value.Primary.File, "Rollback primary GPT");
            var backupPath = ResolveBackupPath(folder, pair.Value.Backup.File, "Rollback backup GPT");
            var primarySectors = PrimaryGptSectors(session.Memory);
            var backupSectors = checked((ulong)(new FileInfo(backupPath).Length / sectorSize));
            var backupStart = GptParser.ReadAlternateLba(
                await File.ReadAllBytesAsync(primaryPath, ct), sectorSize) + 1 - backupSectors;
            journal.Steps.Add(new DestructiveOperationStep
            {
                Id = $"gpt|{lun}",
                Kind = "gpt",
                Name = "GPT LUN " + lun,
                Lun = lun,
                StartSector = 0,
                SectorCount = primarySectors,
                SectorSize = sectorSize,
                SourceFile = primaryPath,
                SourceSizeBytes = checked((long)primarySectors * sectorSize),
                SourceSha256 = pair.Value.Primary.Sha256 ?? "",
                SecondarySourceFile = backupPath,
                SecondarySizeBytes = checked((long)backupSectors * sectorSize),
                SecondarySha256 = pair.Value.Backup.Sha256,
                SecondaryStartSector = backupStart,
                SecondarySectorCount = backupSectors,
                Sensitive = true
            });
            foreach (var path in new[] { primaryPath, backupPath })
            {
                var size = new FileInfo(path).Length;
                if (inputs.Add(path))
                {
                    journal.Inputs.Add(new DestructiveOperationInput
                    {
                        File = path,
                        SizeBytes = size,
                        Sha256 = await ComputeSha256Async(path, ct)
                    });
                }
            }
        }

        journal.Steps.Add(new DestructiveOperationStep
        {
            Id = "bootable-drive",
            Kind = "bootable-drive",
            Name = "Restore bootable storage drive",
            Lun = 0,
            SectorSize = sectorSize,
            Verification = "tool-reported"
        });
        journal.Inputs.Add(new DestructiveOperationInput
        {
            File = journal.ManifestFile,
            SizeBytes = new FileInfo(journal.ManifestFile).Length,
            Sha256 = journal.ManifestSha256!
        });
        return new RollbackPlan(folder, manifest, journal);
    }

    private static int GptLun(string file)
    {
        var name = Path.GetFileName(file);
        var match = Regex.Match(name, @"^gpt_(?:main|backup)(\d+)\.bin$", RegexOptions.IgnoreCase);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, out var lun)
            || lun < 0 || lun > 5)
            throw new InvalidDataException(
                $"The rollback backup contains an unexpected GPT file: {name}.");
        return lun;
    }

    private sealed record RollbackPlan(string Folder, FullBackupManifest Manifest,
        DestructiveOperationJournal Journal);

    /// <summary>
    /// Recovery for a Full Restore that stopped while the PrimaryGPT/BackupGPT
    /// transaction was incomplete. The live GPT may be inconsistent, so the
    /// coordinates come from the trusted journal step and are proven against the
    /// original GPT files before anything is written. Both copies are always
    /// rewritten together and read back together; one matching copy is never
    /// enough to confirm the step.
    /// </summary>
    private async Task RecoverUnconfirmedGptStepAsync(EdlSession session,
        DestructiveOperationJournal journal, DestructiveOperationJournalStore store,
        IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var gptIndex = journal.Steps.FindIndex(step => step.Kind == "gpt");
        if (gptIndex < 0)
            throw new InvalidDataException("The restore journal has no GPT step to recover.");
        var step = journal.Steps[gptIndex];
        if (step.Lun < 0 || step.Lun > 5)
            throw new InvalidDataException("The restore journal has an invalid GPT LUN.");
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        if (step.SectorSize != sectorSize)
            throw new InvalidDataException(
                $"The restore journal uses {step.SectorSize}-byte sectors, but this session is " +
                $"{sectorSize}-byte. GPT recovery is blocked.");
        if (!File.Exists(step.SourceFile)
            || string.IsNullOrWhiteSpace(step.SecondarySourceFile)
            || !File.Exists(step.SecondarySourceFile))
            throw new InvalidDataException(
                "The original GPT files recorded in the restore journal are missing. " +
                "GPT recovery is blocked.");

        var primaryBytes = await File.ReadAllBytesAsync(step.SourceFile, ct);
        var backupBytes = await File.ReadAllBytesAsync(step.SecondarySourceFile, ct);
        var expectedPrimaryBytes = checked((long)step.SectorCount * sectorSize);
        var expectedBackupBytes = checked((long)step.SecondarySectorCount * sectorSize);
        if (primaryBytes.LongLength != expectedPrimaryBytes
            || backupBytes.LongLength != expectedBackupBytes)
            throw new InvalidDataException(
                "The original GPT file size does not match the journal geometry. GPT recovery is blocked.");
        if (step.SourceSizeBytes != primaryBytes.LongLength
            || step.SecondarySizeBytes != backupBytes.LongLength)
            throw new InvalidDataException(
                "The original GPT file size changed after the restore plan was recorded. " +
                "GPT recovery is blocked.");

        List<GptPartition> primaryLayout;
        List<GptPartition> backupLayout;
        try
        {
            primaryLayout = GptParser.Parse(primaryBytes, sectorSize, step.Lun);
            backupLayout = GptParser.Parse(backupBytes, sectorSize, step.Lun);
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            throw new InvalidDataException(
                "The original GPT backup cannot be validated. GPT recovery is blocked. " + ex.Message, ex);
        }
        if (!SameLayout(primaryLayout, backupLayout))
            throw new InvalidDataException(
                "The original primary and backup GPT layouts differ. GPT recovery is blocked.");
        var alternateLba = GptParser.ReadAlternateLba(primaryBytes, sectorSize);
        if (alternateLba == 0
            || step.SecondaryStartSector + step.SecondarySectorCount - 1 != alternateLba)
            throw new InvalidDataException(
                "The original GPT backup coordinates do not match the recorded journal geometry. " +
                "GPT recovery is blocked.");
        if (step.SecondaryStartSector < step.SecondarySectorCount
            || step.SecondarySectorCount == 0)
            throw new InvalidDataException(
                "The original GPT backup range is invalid. GPT recovery is blocked.");

        // These reads prove that this LUN exposes at least the recorded sectors. They
        // deliberately do not parse the live GPT: it is exactly what may be torn.
        var primarySha = await ReadRangeShaAsync(session, step.Lun, 0, step.SectorCount, ct);
        var backupSha = await ReadRangeShaAsync(session, step.Lun, step.SecondaryStartSector,
            step.SecondarySectorCount, ct);
        var primaryMatches = primarySha.Equals(step.SourceSha256, StringComparison.OrdinalIgnoreCase);
        var backupMatches = backupSha.Equals(step.SecondarySha256, StringComparison.OrdinalIgnoreCase);
        progress?.Report(new BackupProgress(0, "Checking both GPT copies against the backup..."));
        if (!primaryMatches || !backupMatches)
        {
            _log.Warn("restore",
                $"GPT LUN {step.Lun} is incomplete (primary match: {primaryMatches}, " +
                $"backup match: {backupMatches}); rewriting both copies from the backup.");
            await WriteRawRangeAsync(session, "PrimaryGPT", step.Lun, 0, step.SectorCount,
                step.SourceFile, null, ct, allowPartitionRecovery: true);
            await WriteRawRangeAsync(session, "BackupGPT", step.Lun, step.SecondaryStartSector,
                step.SecondarySectorCount, step.SecondarySourceFile!, null, ct,
                allowPartitionRecovery: true);
            primarySha = await ReadRangeShaAsync(session, step.Lun, 0, step.SectorCount, ct);
            backupSha = await ReadRangeShaAsync(session, step.Lun, step.SecondaryStartSector,
                step.SecondarySectorCount, ct);
            if (!primarySha.Equals(step.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !backupSha.Equals(step.SecondarySha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "GPT recovery readback does not match both original copies. " +
                    "The journal remains recovery-required.");
        }

        journal.LastConfirmedStepIndex = Math.Max(journal.LastConfirmedStepIndex, gptIndex);
        journal.CurrentStepIndex = gptIndex + 1;
        journal.State = DestructiveOperationStates.WriteStarted;
        journal.Error = null;
        store.Save(journal);
        _log.Success("restore",
            $"GPT LUN {step.Lun} recovered: both PrimaryGPT and BackupGPT match the backup SHA-256.");
        progress?.Report(new BackupProgress(5, "Both GPT copies verified; resuming remaining steps..."));
    }

    private async Task<string> ReadRangeShaAsync(EdlSession session, int lun, ulong start,
        ulong sectors, CancellationToken ct)
    {
        if (sectors == 0 || sectors > int.MaxValue)
            throw new InvalidDataException("The GPT range cannot be read back.");
        var temp = Path.Combine(session.WorkDirectory,
            "gpt_main_recovery_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await _edl.ReadSectorsAsync(session.Port, session.Memory, lun, start,
                checked((int)sectors), temp, session.WorkDirectory, ct);
            var expected = checked((long)sectors * EdlStorage.SectorSize(session.Memory));
            var info = new FileInfo(temp);
            if (!info.Exists || info.Length != expected)
                throw new InvalidDataException(
                    $"GPT readback is {info.Length} bytes, expected {expected}. GPT recovery is blocked.");
            return await ComputeSha256Async(temp, ct);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private async Task<RestorePlan> PrepareRestorePlanAsync(EdlSession session, string backupFolder,
        ToolboxModel model, bool abLayout, DestructiveOperationIdentity? identity,
        bool allowSavedGptExtras, CancellationToken ct)
    {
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
        var identityError = DeviceIdentityService.Validate(identity);
        if (identityError is not null)
            throw new InvalidOperationException(
                "The current physical-device identity could not be verified. Restore is blocked. " +
                identityError);
        var backupIdentityError = DeviceIdentityService.Validate(manifest.DeviceIdentity);
        if (backupIdentityError is not null)
            throw new InvalidOperationException(
                "The full backup has no usable physical-device identity. A backup restored on " +
                "this phone must be proven to come from this exact phone. " + backupIdentityError);
        if (!DeviceIdentityService.IsSameVerifiedDevice(manifest.DeviceIdentity, identity))
            throw new InvalidOperationException(
                "The full backup belongs to a different physical device (token " +
                DeviceIdentityService.ShortToken(manifest.DeviceIdentity) + " vs " +
                DeviceIdentityService.ShortToken(identity) + "). Restore is blocked.");

        var tables = await ReadPartitionMapAsync(session, ct);
        if (tables.Count == 0)
            throw new InvalidOperationException("No valid GPT was readable; restore is blocked.");
        var validated = await ValidateFullBackupCoreAsync(folder, manifest, model.Product,
            session.Memory, tables, allowSavedGptExtras, ct, identity);

        var journal = new DestructiveOperationJournal
        {
            OperationType = DestructiveOperationTypes.FullRestore,
            Product = manifest.Product,
            Model = model.Name,
            Memory = EdlStorage.Normalize(session.Memory),
            SectorSize = EdlStorage.SectorSize(session.Memory),
            DeviceIdentity = identity,
            SourceFolder = folder,
            ManifestFile = Path.Combine(folder, "backup.json"),
            ManifestSha256 = await ComputeSha256Async(Path.Combine(folder, "backup.json"), ct),
            RollbackBackupFolder = folder,
            State = DestructiveOperationStates.Prepared
        };
        var inputFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            journal.ManifestFile
        };
        foreach (var item in validated.Partitions)
        {
            journal.Steps.Add(new DestructiveOperationStep
            {
                Id = $"partition|{item.Entry.Lun}|{item.Entry.Name}",
                Kind = "partition",
                Name = item.Entry.Name,
                Lun = item.Entry.Lun,
                StartSector = item.Target.StartSector,
                SectorCount = item.Target.SectorCount,
                SectorSize = item.Target.SectorSize,
                SourceFile = Path.GetFullPath(item.File),
                SourceSizeBytes = new FileInfo(item.File).Length,
                SourceSha256 = item.Entry.Sha256 ?? "",
                Sensitive = PartitionSafetyPolicy.IsSensitive(item.Entry.Name)
            });
            inputFiles.Add(Path.GetFullPath(item.File));
        }
        foreach (var table in tables.OrderBy(t => t.Lun))
        {
            var gpt = validated.GptByLun[table.Lun];
            var primaryEntry = gpt.Primary ?? throw new InvalidDataException(
                $"The full backup has no primary GPT for LUN {table.Lun}. Restore is blocked.");
            var backupEntry = gpt.Backup ?? throw new InvalidDataException(
                $"The full backup has no backup GPT for LUN {table.Lun}. Restore is blocked.");
            var primaryPath = Path.GetFullPath(Path.Combine(folder, primaryEntry.File));
            var backupPath = Path.GetFullPath(Path.Combine(folder, backupEntry.File));
            var primarySectors = session.Memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase)
                ? 34ul : 6ul;
            journal.Steps.Add(new DestructiveOperationStep
            {
                Id = $"gpt|{table.Lun}",
                Kind = "gpt",
                Name = "GPT LUN " + table.Lun,
                Lun = table.Lun,
                StartSector = 0,
                SectorCount = primarySectors,
                SectorSize = EdlStorage.SectorSize(session.Memory),
                SourceFile = primaryPath,
                SourceSizeBytes = new FileInfo(primaryPath).Length,
                SourceSha256 = primaryEntry.Sha256 ?? "",
                SecondarySourceFile = backupPath,
                SecondarySizeBytes = new FileInfo(backupPath).Length,
                SecondarySha256 = backupEntry.Sha256,
                SecondaryStartSector = table.BackupGptStart,
                SecondarySectorCount = table.BackupGptSectors,
                Sensitive = true
            });
            inputFiles.Add(primaryPath);
            inputFiles.Add(backupPath);
        }
        journal.Steps.Add(new DestructiveOperationStep
        {
            Id = "bootable-drive",
            Kind = "bootable-drive",
            Name = "Set bootable storage drive",
            Lun = 0,
            SectorSize = EdlStorage.SectorSize(session.Memory),
            Verification = "tool-reported"
        });
        var allInputs = validated.Partitions.Select(p => p.Entry.File)
            .Concat(manifest.GptFiles.Select(g => g.File))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in allInputs)
        {
            var full = ResolveBackupPath(folder, relative, relative);
            if (!inputFiles.Add(full)) continue;
            journal.Inputs.Add(new DestructiveOperationInput
            {
                File = full,
                SizeBytes = new FileInfo(full).Length,
                Sha256 = await ComputeSha256Async(full, ct)
            });
        }
        journal.Inputs.Add(new DestructiveOperationInput
        {
            File = journal.ManifestFile,
            SizeBytes = new FileInfo(journal.ManifestFile).Length,
            Sha256 = journal.ManifestSha256
        });
        return new RestorePlan(folder, manifest, validated, journal);
    }

    private sealed record RestorePlan(string Folder, FullBackupManifest Manifest,
        ValidatedFullBackup Validated, DestructiveOperationJournal Journal);

    private static bool JournalStepsMatch(DestructiveOperationJournal left,
        DestructiveOperationJournal right)
    {
        if (left.Steps.Count != right.Steps.Count) return false;
        for (var i = 0; i < left.Steps.Count; i++)
        {
            var a = left.Steps[i];
            var b = right.Steps[i];
            if (!a.Id.Equals(b.Id, StringComparison.Ordinal)
                || a.Kind != b.Kind
                || a.Lun != b.Lun
                || a.StartSector != b.StartSector
                || a.SectorCount != b.SectorCount
                || a.SectorSize != b.SectorSize
                || !a.SourceSha256.Equals(b.SourceSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.SecondarySha256, b.SecondarySha256,
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private async Task VerifyJournalInputsAsync(DestructiveOperationJournal journal, CancellationToken ct)
    {
        if (journal.ManifestFile is null || journal.ManifestSha256 is null)
            throw new InvalidDataException("The operation journal has no manifest hash.");
        foreach (var input in journal.Inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(input.File))
                throw new FileNotFoundException(
                    "A file recorded in the operation journal is missing.", input.File);
            var info = new FileInfo(input.File);
            if (info.Length != input.SizeBytes)
                throw new InvalidDataException(
                    $"Journal input size changed: {input.File}.");
            var sha = await ComputeSha256Async(input.File, ct);
            if (!sha.Equals(input.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Journal input SHA-256 changed: {input.File}. Resume is blocked.");
        }
    }

    private async Task ExecuteRestoreAsync(EdlSession session, ToolboxModel model, bool abLayout,
        DestructiveOperationJournal journal, DestructiveOperationJournalStore store,
        IProgress<BackupProgress>? progress, CancellationToken ct,
        int startIndex = 0, bool skipAlreadyVerified = false)
    {
        if (journal.State == DestructiveOperationStates.Prepared)
        {
            journal.State = DestructiveOperationStates.WriteStarted;
            journal.CurrentStepIndex = 0;
            store.Save(journal);
        }
        var total = journal.Steps.Count;
        try
        {
            for (var index = startIndex; index < total; index++)
            {
                ct.ThrowIfCancellationRequested();
                journal.CurrentStepIndex = index;
                store.Save(journal);
                var step = journal.Steps[index];
                progress?.Report(new BackupProgress(index * 100.0 / Math.Max(1, total),
                    $"[{index + 1}/{total}] Restoring {step.Name}..."));

                if (step.Kind == "partition")
                {
                    var target = new PartitionLocation(step.Name, step.Lun, step.StartSector,
                        step.SectorCount, step.SectorSize);
                    if (skipAlreadyVerified && await RangeMatchesAsync(session, step.Name, step.Lun,
                            step.StartSector, step.SectorCount, step.SourceSha256, ct))
                    {
                        // The content is proven correct; a per-partition journal left by
                        // an earlier failed attempt no longer describes an unknown state.
                        new PartitionWriteJournalStore(_paths.BackupRoot).Delete();
                        _log.Info("restore", $"{step.Name} already matches the backup SHA-256; skipped.");
                    }
                    else
                    {
                        await WritePartitionAsync(session, target, step.SourceFile, ct, model,
                            allowPartitionRecovery: true);
                        if (!await RangeMatchesAsync(session, step.Name, step.Lun,
                                step.StartSector, step.SectorCount, step.SourceSha256, ct))
                            throw new InvalidDataException(
                                $"{step.Name} full readback does not match the backup SHA-256.");
                    }
                }
                else if (step.Kind == "gpt")
                {
                    var primaryMatches = await RangeMatchesAsync(session, "PrimaryGPT", step.Lun,
                        0, step.SectorCount, step.SourceSha256, ct);
                    var backupMatches = await RangeMatchesAsync(session, "BackupGPT", step.Lun,
                        step.SecondaryStartSector, step.SecondarySectorCount,
                        step.SecondarySha256 ?? "", ct);
                    if (skipAlreadyVerified && primaryMatches && backupMatches)
                    {
                        _log.Info("restore", $"{step.Name} already matches the backup; skipped.");
                    }
                    else
                    {
                        // Primary and backup GPT are one transaction: if either copy is
                        // stale, rewrite both copies and verify both before confirming.
                        await WriteRawRangeAsync(session, "PrimaryGPT", step.Lun, 0,
                            step.SectorCount, step.SourceFile, model, ct,
                            allowPartitionRecovery: true);
                        await WriteRawRangeAsync(session, "BackupGPT", step.Lun,
                            step.SecondaryStartSector, step.SecondarySectorCount,
                            step.SecondarySourceFile!, model, ct,
                            allowPartitionRecovery: true);
                        if (!await RangeMatchesAsync(session, "PrimaryGPT", step.Lun, 0,
                                step.SectorCount, step.SourceSha256, ct)
                            || !await RangeMatchesAsync(session, "BackupGPT", step.Lun,
                                step.SecondaryStartSector, step.SecondarySectorCount,
                                step.SecondarySha256 ?? "", ct))
                            throw new InvalidDataException(
                                $"{step.Name} verification failed after writing both copies.");
                    }
                }
                else if (step.Kind == "bootable-drive")
                {
                    await SetBootableStorageDriveAsync(session, abLayout, ct);
                }
                else
                {
                    throw new InvalidDataException("Unknown restore step kind: " + step.Kind);
                }

                journal.LastConfirmedStepIndex = index;
                journal.CurrentStepIndex = index + 1;
                journal.Error = null;
                store.Save(journal);
            }

            var toolReported = journal.Steps.Any(s =>
                !string.Equals(s.Verification, "sha256", StringComparison.Ordinal));
            journal.State = toolReported
                ? DestructiveOperationStates.CompletedToolReported
                : DestructiveOperationStates.Verified;
            journal.CurrentStepIndex = total;
            journal.LastConfirmedStepIndex = total - 1;
            journal.Error = null;
            store.Save(journal);
            progress?.Report(new BackupProgress(100, toolReported
                ? "Restore complete: partition and GPT data was read back and verified; " +
                  "the bootable-drive setting was reported by the tool and was not read back."
                : "Restore complete and verified."));
        }
        catch (OperationCanceledException ex)
        {
            MarkDestructiveRecoveryRequired(store, journal,
                "Full restore was cancelled after writing started: " + ex.Message);
            throw new OperationCanceledException(
                "The full restore was cancelled after writing started and requires recovery. " +
                "Journal: " + store.JournalPath + ". " + ex.Message, ex, ct);
        }
        catch (Exception ex)
        {
            MarkDestructiveRecoveryRequired(store, journal,
                "Full restore failed after writing started: " + ex.Message);
            throw new InvalidOperationException(
                "The full restore failed after writing started and requires recovery. " +
                "Journal: " + store.JournalPath + ". " + ex.Message, ex);
        }
    }

    private async Task<bool> RangeMatchesAsync(EdlSession session, string label, int lun,
        ulong start, ulong sectors, string expectedSha256, CancellationToken ct)
    {
        if (sectors == 0 || sectors > int.MaxValue) return false;
        var temp = Path.Combine(session.WorkDirectory,
            "restore_check_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await _edl.ReadSectorsAsync(session.Port, session.Memory, lun, start,
                checked((int)sectors), temp, session.WorkDirectory, ct);
            var info = new FileInfo(temp);
            var expected = checked((long)sectors * EdlStorage.SectorSize(session.Memory));
            if (!info.Exists || info.Length != expected) return false;
            var sha = await ComputeSha256Async(temp, ct);
            return sha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private async Task WriteRawRangeAsync(EdlSession session, string label, int lun, ulong start,
        ulong sectors, string sourceFile, ToolboxModel? model, CancellationToken ct,
        bool allowPartitionRecovery = false)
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
                new PartitionLocation(label, lun, start, sectors, sectorSize), work, ct, model,
                allowPartitionRecovery);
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
        EnsureNoPartitionRecovery();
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
            await WritePartitionAsync(session, partition, image, ct, model);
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

        // A failed unlock write leaves both a pending-restore marker and a partition
        // write journal. The unlock backup covers the journaled partition, so this
        // verified restore is allowed to repair it; the journal is removed only after
        // every manifest partition has been written back and readback-verified.
        var journalStore = new PartitionWriteJournalStore(_paths.BackupRoot);
        var journalState = journalStore.GetState();
        var unlockCoversJournal = false;
        if (journalState.BlocksDestructiveWrites)
        {
            if (journalState.Status == PartitionWriteJournalStatus.Corrupt)
                throw new InvalidOperationException(
                    "A corrupt partition write journal exists. Restore is blocked. Keep " +
                    journalStore.JournalPath + " and restore the partition manually. " + journalState.Error);
            var journal = journalState.Journal!;
            unlockCoversJournal = manifest.Partitions.Any(e =>
                e.Name.Equals(journal.Partition, StringComparison.OrdinalIgnoreCase)
                && e.Lun == journal.Lun
                && e.StartSector == journal.StartSector
                && e.SectorCount == journal.SectorCount
                && e.SectorSize == journal.SectorSize);
            if (!unlockCoversJournal)
                throw new InvalidOperationException(
                    $"The partition write journal for {journal.Partition} (LUN {journal.Lun}) " +
                    "is not covered by this unlock backup. Restore that partition first. Journal: " +
                    journalStore.JournalPath + ".");
        }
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

        if (unlockCoversJournal)
        {
            journalStore.Delete();
            _log.Info("unlock",
                "Partition write journal cleared after all unlock backup partitions were restored and verified.");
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

            await WritePartitionAsync(session, misc, wipeFile, ct, model);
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
        EnsureNoPartitionRecovery();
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
        EnsureNoPartitionRecovery();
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
            await WritePartitionAsync(session, boot, patched, ct, model);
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
            await WritePartitionAsync(session, boot, patched, ct, model);
            return;
        }

        var original = Path.Combine(_paths.BackupRoot,
            $"{model.Product}_{recovery.Name}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        await BackupPartitionAsync(session, recovery, Path.GetDirectoryName(original)!,
            Path.GetFileName(original), null, ct);
        await WritePartitionAsync(session, recovery, recoveryImage, ct, model);
    }

    public async Task FlashBootAsync(EdlSession session, ToolboxModel model, string bootImage,
        string? slot, CancellationToken ct)
    {
        EnsureNoPartitionRecovery();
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

        await WritePartitionAsync(session, boot, bootImage, ct, model);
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
        string image, CancellationToken ct, ToolboxModel? model = null,
        bool allowPartitionRecovery = false)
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
        if (partition.SectorSize <= 0 || size % partition.SectorSize != 0)
            throw new InvalidDataException(
                $"Image '{Path.GetFileName(image)}' is {size} bytes and is not aligned to the " +
                $"{partition.SectorSize}-byte sector size. Refusing a partial-sector write.");
        var writeSectors = checked((ulong)(size / partition.SectorSize));
        if (writeSectors == 0 || writeSectors > partition.SectorCount)
            throw new InvalidDataException(
                $"Image '{Path.GetFileName(image)}' does not describe a valid sector range for " +
                $"{partition.Name}.");

        if (!allowPartitionRecovery) EnsureNoPartitionRecovery();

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

        // GPT slot/raw ranges are protected by the unlock/slot recovery journals; the
        // per-partition journal covers real partitions so its recovery can verify the
        // live GPT geometry before writing the original image back.
        var isRawGptRange = partition.Name.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase)
                            || partition.Name.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase);
        PartitionWriteJournalStore? journalStore = null;
        PartitionWriteJournal? journal = null;
        if (!isRawGptRange)
        {
            var imageSha = await ComputeSha256Async(image, ct);
            journalStore = new PartitionWriteJournalStore(_paths.BackupRoot);
            journal = new PartitionWriteJournal
            {
                OperationId = Guid.NewGuid().ToString("N"),
                Product = model?.Product ?? "",
                Model = model?.Name ?? "",
                Memory = EdlStorage.Normalize(session.Memory),
                Lun = partition.Lun,
                Partition = partition.Name,
                StartSector = partition.StartSector,
                SectorCount = partition.SectorCount,
                SectorSize = partition.SectorSize,
                SizeBytes = partition.SizeBytes,
                BackupFile = original,
                BackupSizeBytes = originalInfo.Length,
                BackupSha256 = originalSha,
                ImageFile = Path.GetFullPath(image),
                ImageSizeBytes = size,
                ImageSectorCount = writeSectors,
                ImageSha256 = imageSha,
                State = PartitionWriteJournalStates.Prepared
            };
            journalStore.Save(journal);
            journal.State = PartitionWriteJournalStates.WriteStarted;
            journal.Updated = DateTimeOffset.Now.ToString("O");
            journalStore.Save(journal);
        }

        try
        {
            await _edl.WritePartitionAsync(session.Port, session.Memory, partition.Name,
                partition.StartSector, writeSectors, image, partition.Lun, session.WorkDirectory, ct);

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
            }
            finally
            {
                try { if (File.Exists(readback)) File.Delete(readback); } catch { }
            }

            if (journal is not null && journalStore is not null)
            {
                journal.State = PartitionWriteJournalStates.Verified;
                journal.Updated = DateTimeOffset.Now.ToString("O");
                journal.Error = null;
                journalStore.Save(journal);
            }
            _log.Success("edl",
                $"Readback verification passed for {partition.Name}; original saved to {original}");
        }
        catch (OperationCanceledException ex) when (journal is not null && journalStore is not null)
        {
            MarkPartitionRecoveryRequired(journalStore, journal, ex.Message);
            throw new OperationCanceledException(
                $"The write of {partition.Name} was cancelled after it started and requires recovery. " +
                $"Original backup: {original}. Journal: {journalStore.JournalPath}.", ex, ct);
        }
        catch (Exception ex) when (journal is not null && journalStore is not null)
        {
            MarkPartitionRecoveryRequired(journalStore, journal, ex.Message);
            throw new InvalidOperationException(
                $"The write of {partition.Name} failed after it started and requires recovery. " +
                $"Original backup: {original}. Journal: {journalStore.JournalPath}. " + ex.Message, ex);
        }
    }

    private void MarkPartitionRecoveryRequired(PartitionWriteJournalStore store,
        PartitionWriteJournal journal, string error)
    {
        try
        {
            journal.State = PartitionWriteJournalStates.RecoveryRequired;
            journal.Updated = DateTimeOffset.Now.ToString("O");
            journal.Error = error;
            store.Save(journal);
            _log.Error("partition",
                $"Write of {journal.Partition} (LUN {journal.Lun}) requires recovery. " +
                $"Original backup: {journal.BackupFile}. Journal: {store.JournalPath}");
        }
        catch (Exception ex)
        {
            _log.Error("partition",
                "Could not persist the recovery journal at " + store.JournalPath + ": " + ex.Message);
            throw new InvalidOperationException(
                "The partition write failed and the recovery journal could not be saved. " +
                "Keep the original backup at " + journal.BackupFile + ".", ex);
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

    public async Task ClearFrpAsync(EdlSession session, CancellationToken ct,
        ToolboxModel? model = null)
    {
        EnsureNoPartitionRecovery();
        var tables = await ReadPartitionMapAsync(session, ct);
        var frp = FindPartition(tables, "frp")
                  ?? throw new InvalidOperationException("No frp partition was found.");
        var backupFolder = _paths.CreateBackupFolder("frp");
        await BackupPartitionAsync(session, frp, backupFolder, "frp.img", null, ct);
        var empty = Path.Combine(_paths.OtherDirectory, "frp_empty.img");
        if (!File.Exists(empty)) throw new FileNotFoundException("frp_empty.img is missing.", empty);
        ValidateZeroFillImage(empty, frp);
        await WritePartitionAsync(session, frp, empty, ct, model);
        _log.Success("tools", "FRP partition cleared.");
    }

    public async Task ClearEfispAsync(EdlSession session, CancellationToken ct,
        ToolboxModel? model = null)
    {
        EnsureNoPartitionRecovery();
        var tables = await ReadPartitionMapAsync(session, ct);
        var efisp = FindPartition(tables, "efisp")
                    ?? throw new InvalidOperationException("No efisp partition was found.");
        var backupFolder = _paths.CreateBackupFolder("efisp");
        await BackupPartitionAsync(session, efisp, backupFolder, "efisp.img", null, ct);
        var empty = Path.Combine(_paths.OtherDirectory, "8e5gbl", "efisp_empty.img");
        if (!File.Exists(empty)) throw new FileNotFoundException("efisp_empty.img is missing.", empty);
        ValidateZeroFillImage(empty, efisp);
        await WritePartitionAsync(session, efisp, empty, ct, model);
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
        EnsureNoPartitionRecovery();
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
        await WritePartitionAsync(session, ztecfg, workImage, ct, model);
        _log.Success("variant", $"Variant changed: '{previous}' -> '{target.Code}'.");

        progress?.Report(new BackupProgress(100, "Variant written. Reboot the phone."));
        return new VariantChangeResult(previous, target.Code, backup);
    }

    public async Task ApplyWipeDataFlagAsync(EdlSession session, ToolboxModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        EnsureNoPartitionRecovery();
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

        await WritePartitionAsync(session, misc, wipe, ct, model);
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

    private static ulong PrimaryGptSectors(string memory) =>
        EdlStorage.Normalize(memory).Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase)
            ? 34ul
            : 6ul;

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

    public string QcnOperationJournalPath =>
        new QcnOperationJournalStore(_paths.BackupRoot).JournalPath;

    public QcnOperationState GetQcnOperationState() =>
        new QcnOperationJournalStore(_paths.BackupRoot).GetState();

    public string PartitionWriteJournalPath =>
        new PartitionWriteJournalStore(_paths.BackupRoot).JournalPath;

    public PartitionWriteJournalState GetPartitionWriteJournalState() =>
        new PartitionWriteJournalStore(_paths.BackupRoot).GetState();

    public PartitionWriteJournal? GetPartitionWriteJournal() =>
        GetPartitionWriteJournalState().Journal;

    /// <summary>
    /// Fails closed while a partition write journal exists in a state that may
    /// mean the phone holds a partially written partition or an unverified image.
    /// </summary>
    public void EnsureNoPartitionRecovery()
    {
        var state = GetPartitionWriteJournalState();
        if (!state.BlocksDestructiveWrites) return;
        if (state.Status == PartitionWriteJournalStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt partition write journal exists. Destructive operations are blocked. " +
                "Keep " + PartitionWriteJournalPath +
                " and restore the original partition manually. " + state.Error);
        var journal = state.Journal!;
        throw new InvalidOperationException(
            $"The partition write journal is in state '{journal.State}' for {journal.Partition} " +
            $"(LUN {journal.Lun}, {journal.StartSector}+{journal.SectorCount}). " +
            "Destructive operations are blocked. Restore the original image from " +
            journal.BackupFile + " and verify the phone before clearing " +
            PartitionWriteJournalPath + ". " + (journal.Error ?? ""));
    }

    /// <summary>
    /// Restores the original partition recorded in the write journal, verifies the
    /// full readback and clears the marker only after verification has passed.
    /// The backup and the live GPT geometry are re-verified before any write.
    /// </summary>
    public async Task RecoverPartitionWriteAsync(EdlSession session, ToolboxModel model,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(model);
        var store = new PartitionWriteJournalStore(_paths.BackupRoot);
        var state = store.GetState();
        if (state.Status == PartitionWriteJournalStatus.Missing)
            throw new InvalidOperationException("No partition write recovery is required.");
        if (state.Status == PartitionWriteJournalStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt partition write journal exists. Automatic recovery is blocked. " +
                "Keep " + store.JournalPath + " and restore the original partition manually. " + state.Error);
        var journal = state.Journal!;
        if (state.Status == PartitionWriteJournalStatus.Verified
            || state.Status == PartitionWriteJournalStatus.Prepared)
        {
            store.Delete();
            _log.Info("partition", "Removed a stale partition write journal that never started a write.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(journal.Product)
            && !journal.Product.Equals(model.Product, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The write journal belongs to {journal.Product}, but this phone is {model.Product}. " +
                "Recovery is blocked.");
        var memory = EdlStorage.Normalize(session.Memory);
        if (!memory.Equals(EdlStorage.Normalize(journal.Memory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The write journal is for {journal.Memory} storage, but this session is {session.Memory}. " +
                "Recovery is blocked.");
        var sectorSize = EdlStorage.SectorSize(session.Memory);
        if (journal.SectorSize != sectorSize)
            throw new InvalidOperationException(
                $"The write journal sector size {journal.SectorSize} does not match {sectorSize}. " +
                "Recovery is blocked.");

        var relative = Path.GetRelativePath(_paths.BackupRoot, journal.BackupFile);
        if (Path.IsPathRooted(relative)
            || relative.Equals("..", StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException(
                "The journal backup path escapes the backup root. Recovery is blocked.");
        var backup = ResolveBackupPath(_paths.BackupRoot, relative, "Recovery backup");
        if (!PathsEqual(backup, journal.BackupFile))
            throw new InvalidDataException(
                "The journal backup path is not canonical. Recovery is blocked.");
        await VerifyBackupFileAsync(backup, journal.BackupSizeBytes, journal.BackupSha256,
            "Recovery backup", ct);

        var tables = await ReadPartitionMapAsync(session, ct);
        var table = tables.FirstOrDefault(t => t.Lun == journal.Lun)
                    ?? throw new InvalidOperationException(
                        $"LUN {journal.Lun} is not readable. Recovery is blocked.");
        var matches = table.Partitions.Where(p =>
            p.Name.Equals(journal.Partition, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException(
                $"Partition {journal.Partition} is not uniquely present on LUN {journal.Lun}. " +
                "Recovery is blocked.");
        var target = matches[0];
        if (target.StartSector != journal.StartSector
            || target.SectorCount != journal.SectorCount
            || target.SectorSize != journal.SectorSize
            || target.SizeBytes != journal.SizeBytes)
            throw new InvalidOperationException(
                $"Partition {journal.Partition} changed since the failed write " +
                $"(journal {journal.StartSector}+{journal.SectorCount}, live " +
                $"{target.StartSector}+{target.SectorCount}). Recovery is blocked.");

        journal.State = PartitionWriteJournalStates.RecoveryRequired;
        journal.Updated = DateTimeOffset.Now.ToString("O");
        journal.Error = "Recovery write in progress.";
        store.Save(journal);
        _log.Info("partition",
            $"Restoring {target.Name} from {backup} (journal {store.JournalPath}).");

        try
        {
            await _edl.WritePartitionAsync(session.Port, session.Memory, target.Name,
                target.StartSector, target.SectorCount, backup, target.Lun, session.WorkDirectory, ct);
            var readback = Path.Combine(session.WorkDirectory,
                "recover_verify_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                await _edl.ReadPartitionAsync(session.Port, session.Memory, target.Name, target.Lun,
                    target.StartSector, target.SectorCount, readback, session.WorkDirectory, ct);
                var info = new FileInfo(readback);
                if (!info.Exists || info.Length != target.SizeBytes)
                    throw new InvalidDataException(
                        $"Recovery readback of {target.Name} is {info.Length} bytes, " +
                        $"expected {target.SizeBytes}.");
                var actual = await ComputeSha256Async(readback, ct);
                if (!actual.Equals(journal.BackupSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Recovery readback of {target.Name} does not match the original SHA-256.");
            }
            finally
            {
                try { if (File.Exists(readback)) File.Delete(readback); } catch { }
            }
            store.Delete();
            _log.Success("partition",
                $"{target.Name} restored from the journal backup and verified; recovery marker cleared.");
        }
        catch (OperationCanceledException ex)
        {
            UpdatePartitionRecoveryError(store, journal, ex.Message);
            throw new OperationCanceledException(
                $"Recovery of {target.Name} was cancelled and is still required. " +
                $"Backup: {backup}. Journal: {store.JournalPath}.", ex, ct);
        }
        catch (Exception ex)
        {
            UpdatePartitionRecoveryError(store, journal, ex.Message);
            throw new InvalidOperationException(
                $"Recovery of {target.Name} failed and is still required. " +
                $"Backup: {backup}. Journal: {store.JournalPath}. " + ex.Message, ex);
        }
    }

    private void MarkDestructiveRecoveryRequired(DestructiveOperationJournalStore store,
        DestructiveOperationJournal journal, string error)
    {
        try
        {
            journal.State = DestructiveOperationStates.RecoveryRequired;
            journal.Error = error;
            store.Save(journal);
            _log.Error("operation",
                $"Operation {journal.OperationId} requires recovery. Journal: {store.JournalPath}");
        }
        catch (Exception ex)
        {
            _log.Error("operation",
                "Could not persist the destructive operation journal at " +
                store.JournalPath + ": " + ex.Message);
            throw new InvalidOperationException(
                "The destructive operation failed and its recovery journal could not be saved. " +
                "Do not disconnect the phone. " + ex.Message, ex);
        }
    }

    private void UpdatePartitionRecoveryError(PartitionWriteJournalStore store,
        PartitionWriteJournal journal, string error)
    {
        try
        {
            journal.State = PartitionWriteJournalStates.RecoveryRequired;
            journal.Updated = DateTimeOffset.Now.ToString("O");
            journal.Error = error;
            store.Save(journal);
        }
        catch (Exception ex)
        {
            _log.Error("partition",
                "Could not update the recovery journal at " + store.JournalPath + ": " + ex.Message);
        }
    }

    public string DestructiveOperationJournalPath =>
        new DestructiveOperationJournalStore(_paths.BackupRoot).JournalPath;

    public DestructiveOperationState GetDestructiveOperationState() =>
        new DestructiveOperationJournalStore(_paths.BackupRoot).GetState();

    public void EnsureNoDestructiveOperationRecovery()
    {
        var state = GetDestructiveOperationState();
        if (state.Status == DestructiveOperationStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt destructive operation journal exists. Destructive operations are blocked. " +
                "Keep " + DestructiveOperationJournalPath + ". " + state.Error);
        if (!state.BlocksDestructiveWrites) return;
        var journal = state.Journal!;
        throw new InvalidOperationException(
            $"The {journal.OperationType} operation {journal.OperationId} is in state " +
            $"'{journal.State}' for {journal.Product} ({journal.Memory}). New destructive " +
            "operations are blocked until it is recovered or safely verified. Journal: " +
            DestructiveOperationJournalPath + ". " + (journal.Error ?? ""));
    }

    public void EnsureNoDestructiveRecovery(bool allowPendingUnlock = false,
        bool allowDestructiveOperationRecovery = false, bool allowQcnRecovery = false)
    {
        if (!allowDestructiveOperationRecovery)
            EnsureNoDestructiveOperationRecovery();
        else
        {
            var pending = GetDestructiveOperationState();
            if (pending.Status == DestructiveOperationStatus.Corrupt)
                throw new InvalidOperationException(
                    "A corrupt destructive operation journal exists. Destructive operations are blocked. " +
                    "Keep " + DestructiveOperationJournalPath + ". " + pending.Error);
        }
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

        var qcn = GetQcnOperationState();
        if (qcn.Status == QcnOperationStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt QCN operation journal exists. Destructive operations are blocked. " +
                "Keep " + QcnOperationJournalPath + ". " + qcn.Error);
        if (qcn.BlocksDestructiveWrites && !allowQcnRecovery)
        {
            var item = qcn.Journal!;
            throw new InvalidOperationException(
                "A QCN write requires recovery. Restore the pre-restore QCN backup from " +
                (string.IsNullOrWhiteSpace(item.RollbackFile)
                    ? "(no rollback file was recorded)"
                    : item.RollbackFile) +
                " and verify the modem before clearing " + QcnOperationJournalPath + ". " +
                (item.Error ?? ""));
        }

        var journal = GetPartitionWriteJournalState();
        if (journal.Status == PartitionWriteJournalStatus.Corrupt)
            throw new InvalidOperationException(
                "A corrupt partition write journal exists. Destructive operations are blocked. " +
                "Keep " + PartitionWriteJournalPath +
                " and restore the original partition manually. " + journal.Error);
        if (journal.Status is PartitionWriteJournalStatus.WriteStarted
            or PartitionWriteJournalStatus.RecoveryRequired)
        {
            if (allowPendingUnlock) return;
            var item = journal.Journal!;
            throw new InvalidOperationException(
                $"A partition write of {item.Partition} (LUN {item.Lun}) requires recovery. " +
                "Restore the original image from " + item.BackupFile +
                " before any other write operation. Journal: " + PartitionWriteJournalPath + ".");
        }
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

    public FullBackupManifest? FindLatestCompleteBackup(string product, string memory,
        DestructiveOperationIdentity? currentIdentity = null)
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
                    || !PathsEqual(manifest.BackupFolder, folder)
                    || !manifest.CompletenessScope.Equals(
                        FullBackupManifest.PolicyCompletenessScope, StringComparison.Ordinal)
                    || !DeviceIdentityService.IsSameVerifiedDevice(
                        manifest.DeviceIdentity, currentIdentity))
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

    private sealed record ResolvedBackupPartition(
        BackupPartitionEntry Entry, PartitionLocation Target, string File);

    private sealed record ValidatedFullBackup(
        List<ResolvedBackupPartition> Partitions,
        Dictionary<int, (BackupFileEntry Primary, BackupFileEntry Backup)> GptByLun);

    public async Task ValidateFullBackupForFlashAsync(FullBackupManifest backup,
        IReadOnlyList<PartitionTable> tables, CancellationToken ct,
        DestructiveOperationIdentity? currentIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var memory = EdlStorage.Normalize(backup.Memory);
        if (!EdlStorage.IsSupported(memory))
            throw new InvalidOperationException(
                $"The full backup has unsupported storage '{backup.Memory}'. Refusing full flash.");
        await ValidateFullBackupForFlashAsync(backup, null, memory, tables, ct, currentIdentity);
    }

    public async Task ValidateFullBackupForFlashAsync(FullBackupManifest backup, string? expectedProduct,
        string memory, IReadOnlyList<PartitionTable> tables, CancellationToken ct,
        DestructiveOperationIdentity? currentIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (tables.Count == 0)
            throw new InvalidOperationException(
                "No live GPT is available for the full-backup geometry check. Refusing full flash.");
        if (string.IsNullOrWhiteSpace(backup.BackupFolder))
            throw new InvalidDataException(
                "The full backup manifest has no backup folder. Refusing full flash.");
        var folder = Path.GetFullPath(backup.BackupFolder);
        await ValidateFullBackupCoreAsync(folder, backup, expectedProduct, memory, tables,
            allowSavedGptExtras: false, ct, currentIdentity);
    }

    /// <summary>
    /// Shared, read-only preflight for both the mandatory full-flash rollback backup and
    /// the full restore path. Nothing here may send a Firehose write command.
    /// </summary>
    private async Task<ValidatedFullBackup> ValidateFullBackupCoreAsync(string folder,
        FullBackupManifest manifest, string? expectedProduct, string memory,
        IReadOnlyList<PartitionTable> tables, bool allowSavedGptExtras, CancellationToken ct,
        DestructiveOperationIdentity? currentIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(tables);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            throw new DirectoryNotFoundException("The full backup folder does not exist: " + folder);
        folder = Path.GetFullPath(folder);

        if (string.IsNullOrWhiteSpace(manifest.BackupFolder)
            || !PathsEqual(manifest.BackupFolder, folder))
            throw new InvalidDataException(
                "The full backup manifest points to a different folder. Refusing to use it.");
        if (manifest.FormatVersion != FullBackupManifest.CurrentFormatVersion)
            throw new InvalidOperationException(
                $"The full backup uses format {manifest.FormatVersion}; this version requires " +
                $"format {FullBackupManifest.CurrentFormatVersion}. Create a new full backup.");
        if (!manifest.IsComplete || (manifest.Errors?.Count ?? 0) > 0)
            throw new InvalidDataException(
                "The full backup is marked incomplete. Refusing full flash: " +
                string.Join(" | ", manifest.Errors ?? []));
        if (string.IsNullOrWhiteSpace(manifest.Product))
            throw new InvalidDataException("The full backup manifest has no product. Refusing full flash.");
        if (expectedProduct is not null
            && !manifest.Product.Equals(expectedProduct, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The full backup is for '{manifest.Product}', not '{expectedProduct}'. Refusing full flash.");
        if (!EdlStorage.IsSupported(manifest.Memory))
            throw new InvalidDataException(
                $"The full backup has unsupported storage '{manifest.Memory}'. Refusing full flash.");
        if (!EdlStorage.Normalize(manifest.Memory).Equals(EdlStorage.Normalize(memory),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"The full backup is for {manifest.Memory} storage, but this session is {memory}. " +
                "Refusing full flash.");
        var identityError = DeviceIdentityService.Validate(manifest.DeviceIdentity);
        if (identityError is not null)
            throw new InvalidDataException(
                "The full backup has no usable physical-device identity. " +
                "Create a new full backup with the target phone connected. " + identityError);
        var currentIdentityError = DeviceIdentityService.Validate(currentIdentity);
        if (currentIdentityError is not null)
            throw new InvalidOperationException(
                "The current physical-device identity could not be verified. " +
                "Same-device rollback cannot be proven. " + currentIdentityError);
        if (!DeviceIdentityService.IsSameVerifiedDevice(manifest.DeviceIdentity, currentIdentity))
            throw new InvalidOperationException(
                "The full backup belongs to a different physical device (token " +
                DeviceIdentityService.ShortToken(manifest.DeviceIdentity) + " vs " +
                DeviceIdentityService.ShortToken(currentIdentity) + "). Refusing full flash.");
        if (!manifest.CompletenessScope.Equals(FullBackupManifest.PolicyCompletenessScope,
                StringComparison.Ordinal))
            throw new InvalidDataException(
                $"The full backup has unknown completeness scope '{manifest.CompletenessScope}'.");

        var onDisk = LoadBackupManifest(folder)
                     ?? throw new InvalidDataException(
                         "backup.json is missing from the full backup folder. Refusing full flash.");
        if (!JsonSerializer.Serialize(onDisk, JsonOptions)
                .Equals(JsonSerializer.Serialize(manifest, JsonOptions), StringComparison.Ordinal))
            throw new InvalidDataException(
                "The full backup manifest in memory does not match backup.json on disk. " +
                "Refusing full flash.");

        if (tables.Count == 0)
            throw new InvalidOperationException("No live GPT is available. Refusing full flash.");
        var sectorSize = EdlStorage.SectorSize(memory);
        var livePartitions = tables.SelectMany(t => t.Partitions).ToList();
        if (livePartitions.Count == 0)
            throw new InvalidDataException("The live GPT contains no partitions. Refusing full flash.");

        var xmlFiles = manifest.XmlFiles
                       ?? throw new InvalidDataException("The full backup has no XML records.");
        var gptFiles = manifest.GptFiles
                       ?? throw new InvalidDataException("The full backup has no GPT records.");
        var entries = manifest.Partitions
                      ?? throw new InvalidDataException("The full backup has no partition records.");
        var excludedRecords = manifest.ExcludedPartitions
                              ?? throw new InvalidDataException(
                                  "The full backup manifest has no explicit excluded-partition list.");
        if (entries.Count == 0 || manifest.ExpectedPartitions != entries.Count)
            throw new InvalidDataException(
                "The full backup manifest does not contain the expected partition set. " +
                "Refusing full flash.");

        // 1. XML records: exact set, exact names, exact size and SHA-256.
        var expectedXmlNames = tables.Select(t => $"rawprogram{t.Lun}.xml")
            .Append("partition.xml")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seenXmlNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var xml in xmlFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (xml is null || xml.SizeBytes <= 0 || string.IsNullOrWhiteSpace(xml.Sha256))
                throw new InvalidDataException(
                    "The full backup has no integrity data for an XML file. Refusing full flash.");
            var name = Path.GetFileName(xml.File);
            if (string.IsNullOrWhiteSpace(name) || !name.Equals(xml.File, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The full backup XML path is not a top-level file name: '{xml.File}'.");
            if (!(FlashXmlPlanner.IsRawProgramName(name)
                  || name.Equals("partition.xml", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    $"The full backup contains an unexpected XML record: {xml.File}.");
            if (!seenXmlNames.Add(name))
                throw new InvalidDataException(
                    $"The full backup contains a duplicate XML record: {xml.File}.");
            var path = ResolveBackupPath(folder, xml.File, "XML " + name);
            await VerifyBackupFileAsync(path, xml.SizeBytes, xml.Sha256, "XML " + name, ct);
        }
        if (!seenXmlNames.SetEquals(expectedXmlNames))
        {
            var missing = expectedXmlNames.Except(seenXmlNames, StringComparer.OrdinalIgnoreCase);
            var extra = seenXmlNames.Except(expectedXmlNames, StringComparer.OrdinalIgnoreCase);
            throw new InvalidDataException(
                "The full backup XML set does not match the live GPT. Missing: " +
                string.Join(", ", missing) + "; unexpected: " + string.Join(", ", extra) + ".");
        }

        // 2. GPT files: primary and backup for exactly the live LUNs, exact size/SHA.
        var nullableGpt = new Dictionary<int, (BackupFileEntry? Primary, BackupFileEntry? Backup)>();
        var seenGptFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gpt in gptFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (gpt is null || gpt.SizeBytes <= 0 || string.IsNullOrWhiteSpace(gpt.Sha256))
                throw new InvalidDataException(
                    "The full backup has no integrity data for a GPT file. Refusing full flash.");
            var name = Path.GetFileName(gpt.File);
            if (string.IsNullOrWhiteSpace(name) || !name.Equals(gpt.File, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The full backup GPT path is invalid: '{gpt.File}'.");
            var primary = Regex.Match(name, @"^gpt_main(\d+)\.bin$", RegexOptions.IgnoreCase);
            var backup = Regex.Match(name, @"^gpt_backup(\d+)\.bin$", RegexOptions.IgnoreCase);
            if (!primary.Success && !backup.Success)
                throw new InvalidDataException(
                    $"The full backup contains an unexpected GPT file: {name}.");
            var lun = int.Parse(primary.Success ? primary.Groups[1].Value : backup.Groups[1].Value);
            if (lun < 0 || lun > 5)
                throw new InvalidDataException($"The full backup GPT file has invalid LUN {lun}.");
            var table = tables.FirstOrDefault(t => t.Lun == lun)
                        ?? throw new InvalidDataException(
                            $"The full backup contains a GPT for LUN {lun}, which is not live.");
            var expectedSize = primary.Success
                ? checked((long)PrimaryGptSectors(memory) * sectorSize)
                : checked((long)table.BackupGptSectors * sectorSize);
            if (gpt.SizeBytes != expectedSize)
                throw new InvalidDataException(
                    $"{name}: the manifest size {gpt.SizeBytes} does not match the expected " +
                    $"{expectedSize} bytes for LUN {lun}.");
            var path = ResolveBackupPath(folder, gpt.File, "GPT " + name);
            if (!seenGptFiles.Add(path))
                throw new InvalidDataException(
                    $"Two full-backup GPT records point to the same file: {gpt.File}.");
            await VerifyBackupFileAsync(path, expectedSize, gpt.Sha256, "GPT " + name, ct);
            if (primary.Success)
            {
                if (nullableGpt.TryGetValue(lun, out var existing) && existing.Primary is not null)
                    throw new InvalidDataException(
                        $"The full backup has duplicate primary GPT data for LUN {lun}.");
                nullableGpt[lun] = (gpt, existing.Backup);
            }
            else
            {
                if (nullableGpt.TryGetValue(lun, out var existing) && existing.Backup is not null)
                    throw new InvalidDataException(
                        $"The full backup has duplicate backup GPT data for LUN {lun}.");
                nullableGpt[lun] = (existing.Primary, gpt);
            }
        }

        var gptByLun = new Dictionary<int, (BackupFileEntry Primary, BackupFileEntry Backup)>();
        foreach (var table in tables)
        {
            if (!nullableGpt.TryGetValue(table.Lun, out var gpt) || gpt.Primary is null)
                throw new InvalidDataException(
                    $"The full backup has no primary GPT for LUN {table.Lun}.");
            if (gpt.Backup is null)
                throw new InvalidDataException(
                    $"The full backup has no backup GPT for LUN {table.Lun}.");
            gptByLun[table.Lun] = (gpt.Primary, gpt.Backup);
        }
        foreach (var lun in nullableGpt.Keys)
        {
            if (!tables.Any(t => t.Lun == lun))
                throw new InvalidDataException(
                    $"The full backup has a GPT for LUN {lun}, which is not live.");
        }

        foreach (var table in tables)
        {
            ct.ThrowIfCancellationRequested();
            var gpt = gptByLun[table.Lun];
            var primaryBytes = await File.ReadAllBytesAsync(
                ResolveBackupPath(folder, gpt.Primary.File, "GPT " + gpt.Primary.File), ct);
            var backupBytes = await File.ReadAllBytesAsync(
                ResolveBackupPath(folder, gpt.Backup.File, "GPT " + gpt.Backup.File), ct);
            var savedPrimary = GptParser.Parse(primaryBytes, sectorSize, table.Lun);
            var savedBackup = GptParser.Parse(backupBytes, sectorSize, table.Lun);
            if (!SameLayout(savedPrimary, savedBackup))
                throw new InvalidDataException(
                    $"The full backup primary and backup GPT differ on LUN {table.Lun}.");
            var live = GptParser.Parse(
                await File.ReadAllBytesAsync(table.GptFile, ct), sectorSize, table.Lun);
            var liveByName = live.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            if (liveByName.Count != live.Count)
                throw new InvalidDataException(
                    $"The live GPT on LUN {table.Lun} contains duplicate partition names.");
            foreach (var saved in savedPrimary)
            {
                if (!liveByName.TryGetValue(saved.Name, out var current)
                    || current.FirstLba != saved.FirstLba
                    || current.SectorCount != saved.SectorCount
                    || (!allowSavedGptExtras
                        && (current.TypeGuid != saved.TypeGuid
                            || current.UniqueGuid != saved.UniqueGuid
                            || current.Attributes != saved.Attributes)))
                    throw new InvalidDataException(
                        $"The saved GPT on LUN {table.Lun} does not match the live partition " +
                        $"{saved.Name}. Refusing full flash.");
            }
            if (!allowSavedGptExtras)
            {
                var savedNames = savedPrimary.Select(p => p.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = live.Where(p => !savedNames.Contains(p.Name))
                    .Select(p => p.Name).ToList();
                if (missing.Count > 0)
                    throw new InvalidDataException(
                        $"The full backup GPT for LUN {table.Lun} is missing live partitions: " +
                        string.Join(", ", missing) + ".");
            }
            else
            {
                var allowedExtras = new[] { "vbmeta_a", "vbmeta_b", "pvmfw_a", "pvmfw_b" };
                foreach (var saved in savedPrimary)
                {
                    if (liveByName.ContainsKey(saved.Name)) continue;
                    if (!allowedExtras.Contains(saved.Name, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidDataException(
                            $"The full backup GPT for LUN {table.Lun} adds unexpected partition " +
                            $"{saved.Name}. Restore is blocked.");
                }
            }
        }

        // 3. Reject duplicate records and duplicate/aliased files.
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry is null)
                throw new InvalidDataException("The full backup contains an empty partition record.");
            ValidateBackupEntry(entry, sectorSize);
            if (string.IsNullOrWhiteSpace(entry.File))
                throw new InvalidDataException(
                    $"Partition {entry.Name}: empty backup file path.");
            if (string.IsNullOrWhiteSpace(entry.Sha256))
                throw new InvalidDataException(
                    $"Partition {entry.Name}: the manifest has no SHA-256.");
            var key = entry.Lun.ToString(CultureInfo.InvariantCulture) + "|" + entry.Name;
            if (!seenNames.Add(key))
                throw new InvalidDataException(
                    $"The full backup contains a duplicate partition record: " +
                    $"{entry.Name} (LUN {entry.Lun}).");
            // Resolve early so traversal/symlink errors name this partition.
            var file = ResolveBackupPath(folder, entry.File, entry.Name);
            if (!seenFiles.Add(file))
                throw new InvalidDataException(
                    $"Two full-backup partition records point to the same file: {entry.File}.");
        }

        // 4. Every manifest entry must match exactly one live partition.
        var resolvedPartitions = new List<ResolvedBackupPartition>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var table = tables.FirstOrDefault(t => t.Lun == entry.Lun)
                        ?? throw new InvalidDataException(
                            $"LUN {entry.Lun} from the full backup is not live. Refusing full flash.");
            var matches = table.Partitions
                .Where(p => p.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count != 1)
                throw new InvalidDataException(
                    $"Partition {entry.Name} from the full backup must match exactly one live " +
                    $"partition on LUN {entry.Lun}, found {matches.Count}.");
            var target = matches[0];
            if (target.Lun != entry.Lun
                || target.StartSector != entry.StartSector
                || target.SectorCount != entry.SectorCount
                || target.SectorSize != entry.SectorSize)
                throw new InvalidDataException(
                    $"Partition {entry.Name} geometry changed since the full backup. " +
                    "Refusing full flash.");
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
            resolvedPartitions.Add(new ResolvedBackupPartition(entry, target, file));
        }

        // 5. Explicit exclusions: no guessed "missing" partitions.
        var allowedExclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "last_parti", "mindowsesp", "mindowswin", "mindowsdat", "userdata"
        };
        var excludedDeviceSpecific = manifest.ExcludedDeviceSpecificPartitions
            ?? throw new InvalidDataException(
                "The full backup manifest has no explicit device-specific exclusion list.");
        var excludedDeviceSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in excludedDeviceSpecific)
        {
            if (string.IsNullOrWhiteSpace(name) || !name.Trim().Equals(name, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The full backup has an invalid device-specific exclusion '{name}'.");
            if (!excludedDeviceSet.Add(name))
                throw new InvalidDataException(
                    $"The full backup has a duplicate device-specific exclusion: {name}.");
            if (!PartitionSafetyPolicy.RequiresDeviceIdentity(name))
                throw new InvalidDataException(
                    $"The full backup marks '{name}' as device-specific, but it is not a " +
                    "device-specific NV/calibration partition.");
            if (manifest.DeviceIdentity is { Verified: true })
                throw new InvalidDataException(
                    $"The full backup has a verified device identity but excludes {name}. " +
                    "Create a complete same-device backup instead of reusing an incomplete one.");
            if (!livePartitions.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    $"The full backup excludes device-specific partition '{name}', but it is not live.");
        }
        var savedDeviceSpecific = manifest.DeviceSpecificPartitions
            ?? throw new InvalidDataException(
                "The full backup manifest has no device-specific partition list.");
        var savedDeviceSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in savedDeviceSpecific)
        {
            if (string.IsNullOrWhiteSpace(name) || !name.Trim().Equals(name, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The full backup has an invalid device-specific partition '{name}'.");
            if (!savedDeviceSet.Add(name))
                throw new InvalidDataException(
                    $"The full backup has a duplicate device-specific partition: {name}.");
            if (!PartitionSafetyPolicy.RequiresDeviceIdentity(name))
                throw new InvalidDataException(
                    $"The full backup marks '{name}' as device-specific, but it is not a " +
                    "device-specific NV/calibration partition.");
            if (!entries.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    $"The full backup lists device-specific partition '{name}', but its image is missing.");
            if (excludedDeviceSet.Contains(name))
                throw new InvalidDataException(
                    $"The full backup lists '{name}' as both saved and excluded.");
        }
        var excludedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in excludedRecords)
        {
            if (string.IsNullOrWhiteSpace(name) || !name.Trim().Equals(name, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"The full backup excluded-partition list contains an invalid name: '{name}'.");
            if (!allowedExclusions.Contains(name) && !excludedDeviceSet.Contains(name))
                throw new InvalidDataException(
                    $"The full backup excludes partition '{name}', which is not a known safe " +
                    "exclusion. Refusing full flash.");
            if (!excludedNames.Add(name))
                throw new InvalidDataException(
                    $"The full backup excluded-partition list contains a duplicate: {name}.");
            if (!livePartitions.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    $"The full backup excludes partition '{name}', but it is not live.");
        }
        foreach (var name in excludedDeviceSet)
        {
            if (!excludedNames.Contains(name))
                throw new InvalidDataException(
                    $"The full backup device-specific exclusion '{name}' is missing from the " +
                    "excluded-partition list.");
        }
        foreach (var entry in entries)
        {
            var deviceSpecific = PartitionSafetyPolicy.RequiresDeviceIdentity(entry.Name);
            if (deviceSpecific && !savedDeviceSet.Contains(entry.Name))
                throw new InvalidDataException(
                    $"The full backup contains device-specific partition {entry.Name} without " +
                    "declaring it in DeviceSpecificPartitions.");
            if (!deviceSpecific && savedDeviceSet.Contains(entry.Name))
                throw new InvalidDataException(
                    $"The full backup declares non-device-specific partition {entry.Name} as " +
                    "device-specific.");
        }
        var coveredNames = resolvedPartitions.Select(p => p.Entry.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var live in livePartitions)
        {
            if (excludedNames.Contains(live.Name))
            {
                if (coveredNames.Contains(live.Name))
                    throw new InvalidDataException(
                        $"Partition {live.Name} is both excluded and present in the full backup.");
                continue;
            }
            if (!coveredNames.Contains(live.Name))
                throw new InvalidDataException(
                    $"The full backup does not contain the live partition '{live.Name}' and does " +
                    "not explicitly exclude it. Create a new full backup before flashing.");
        }
        var expectedPartitionCount = livePartitions
            .Count(p => !excludedNames.Contains(p.Name));
        if (manifest.ExpectedPartitions != expectedPartitionCount
            || resolvedPartitions.Count != expectedPartitionCount)
            throw new InvalidDataException(
                $"The full backup contains {resolvedPartitions.Count} partitions, but " +
                $"{expectedPartitionCount} live partitions must be covered. Refusing full flash.");

        // 6. The backup's own XML must match its manifest and the live GPT exactly.
        // FlashXmlPlanner is intentionally not used here: its firmware rules validate a
        // complete rawprogram set, while this XML is generated from the backup records
        // (which may omit excluded data partitions). The backup XML is therefore checked
        // structurally against the manifest, the backup files and the live GPT instead.
        var expectedOnDiskXml = tables.Select(t => $"rawprogram{t.Lun}.xml")
            .Append("partition.xml")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualOnDiskXml = Directory.GetFiles(folder, "*.xml", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualOnDiskXml.SetEquals(expectedOnDiskXml))
            throw new InvalidDataException(
                "The full-backup XML files on disk do not match the expected rawprogram " +
                "and partition.xml set.");
        ValidateBackupXmlContent(folder, tables, resolvedPartitions, gptByLun);

        return new ValidatedFullBackup(resolvedPartitions, gptByLun);
    }

    private static void ValidateBackupXmlContent(string folder, IReadOnlyList<PartitionTable> tables,
        IReadOnlyList<ResolvedBackupPartition> partitions,
        IReadOnlyDictionary<int, (BackupFileEntry Primary, BackupFileEntry Backup)> gptByLun)
    {
        var byLun = partitions
            .GroupBy(p => p.Entry.Lun)
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var table in tables)
        {
            var xmlName = $"rawprogram{table.Lun}.xml";
            var file = ResolveBackupPath(folder, xmlName, "XML " + xmlName);
            var document = FlashXmlPlan.Load(file);
            var programs = document.Descendants("program").ToList();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var expected = byLun.TryGetValue(table.Lun, out var list)
                ? list
                : [];
            var gpt = gptByLun[table.Lun];
            var expectedSectorSize = checked((int)(gpt.Backup.SizeBytes /
                                                  (long)table.BackupGptSectors));
            var expectedPrimarySectors = table.BackupGptSectors + 1;
            var primarySeen = false;
            var backupSeen = false;
            foreach (var program in programs)
            {
                var label = (string?)program.Attribute("label");
                if (string.IsNullOrWhiteSpace(label))
                    throw new InvalidDataException(
                        $"{xmlName}: a <program> has no label.");
                var name = (string?)program.Attribute("filename");
                if (string.IsNullOrWhiteSpace(name))
                    throw new InvalidDataException(
                        $"{xmlName}: <program {label}> has no filename.");
                var lunAttribute = (string?)program.Attribute("physical_partition_number");
                if (!int.TryParse(lunAttribute, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var programLun) || programLun != table.Lun)
                    throw new InvalidDataException(
                        $"{xmlName}: <program {label}> does not target LUN {table.Lun}.");
                var sectorSize = FlashXmlPlanner.ExpectedSectorSize(program, file);
                if (sectorSize != expectedSectorSize)
                    throw new InvalidDataException(
                        $"{xmlName}: <program {label}> sector size does not match the live GPT.");
                var startText = (string?)program.Attribute("start_sector") ?? "";
                var countText = (string?)program.Attribute("num_partition_sectors");
                if (!ulong.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var count))
                    throw new InvalidDataException(
                        $"{xmlName}: <program {label}> has an invalid sector count.");

                if (label.Equals("PrimaryGPT", StringComparison.OrdinalIgnoreCase))
                {
                    if (primarySeen)
                        throw new InvalidDataException($"{xmlName}: duplicate PrimaryGPT program.");
                    primarySeen = true;
                    if (!name.Equals(gpt.Primary.File, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            $"{xmlName}: PrimaryGPT does not use the backed-up " +
                            $"primary GPT file {gpt.Primary.File}.");
                    if (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out var primaryStart) || primaryStart != 0)
                        throw new InvalidDataException(
                            $"{xmlName}: PrimaryGPT does not start at sector 0.");
                    if (count != expectedPrimarySectors)
                        throw new InvalidDataException(
                            $"{xmlName}: PrimaryGPT sector count does not match the live GPT.");
                    continue;
                }
                if (label.Equals("BackupGPT", StringComparison.OrdinalIgnoreCase))
                {
                    if (backupSeen)
                        throw new InvalidDataException($"{xmlName}: duplicate BackupGPT program.");
                    backupSeen = true;
                    if (!name.Equals(gpt.Backup.File, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            $"{xmlName}: BackupGPT does not use the backed-up " +
                            $"backup GPT file {gpt.Backup.File}.");
                    if (!FlashXmlPlan.TryReadSymbolicStart(startText, out var offset)
                        || offset != table.BackupGptSectors || count != table.BackupGptSectors)
                        throw new InvalidDataException(
                            $"{xmlName}: BackupGPT geometry does not match the live GPT.");
                    continue;
                }

                if (!seen.Add(label))
                    throw new InvalidDataException(
                        $"{xmlName}: duplicate <program> for {label}.");
                var match = expected
                    .Where(p => p.Entry.Name.Equals(label, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (match.Count != 1)
                    throw new InvalidDataException(
                        $"{xmlName}: XML partition {label} does not match " +
                        "exactly one full-backup record.");
                var entry = match[0].Entry;
                if (!name.Equals(entry.File, StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"{xmlName}: {label} points to '{name}' instead of " +
                        $"the backed-up image '{entry.File}'.");
                if (!ulong.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var recordStart) || recordStart != entry.StartSector)
                    throw new InvalidDataException(
                        $"{xmlName}: {label} start sector does not match " +
                        "the full-backup record.");
                if (count != entry.SectorCount)
                    throw new InvalidDataException(
                        $"{xmlName}: {label} sector count does not match " +
                        "the full-backup record.");
                if (sectorSize != entry.SectorSize)
                    throw new InvalidDataException(
                        $"{xmlName}: {label} sector size does not match " +
                        "the full-backup record.");
            }
            if (!primarySeen || !backupSeen)
                throw new InvalidDataException(
                    $"{xmlName}: both PrimaryGPT and BackupGPT programs are required.");
            foreach (var item in expected)
            {
                if (!seen.Contains(item.Entry.Name))
                    throw new InvalidDataException(
                        $"{xmlName}: the full-backup partition " +
                        $"{item.Entry.Name} is missing from its rawprogram XML.");
            }
        }
    }
}
