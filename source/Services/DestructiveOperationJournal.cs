using System.IO;
using System.Text.Json;

namespace ZteToolbox.Services;

/// <summary>
/// Persistent journal for one whole destructive operation (Full Flash or Full
/// Restore). It is deliberately separate from the per-partition journal: the
/// per-partition journal describes the last single write, while this journal
/// describes the complete multi-step operation and survives between steps.
/// </summary>
public static class DestructiveOperationStates
{
    public const string Prepared = "prepared";
    public const string WriteStarted = "write-started";
    public const string RecoveryRequired = "recovery-required";
    public const string CompletedToolReported = "completed-tool-reported";
    public const string Verified = "verified";
    public const string RolledBack = "rolled-back";
}

public static class DestructiveOperationTypes
{
    public const string FullFlash = "FullFlash";
    public const string FullRestore = "FullRestore";
    /// <summary>
    /// Child journal that restores the pre-flash backup after an interrupted
    /// Full Flash. It has its own file so the original Full Flash journal is
    /// never overwritten before the rollback is proven complete.
    /// </summary>
    public const string FullFlashRollback = "FullFlashRollback";
}

public sealed class DestructiveOperationIdentity
{
    public int SchemeVersion { get; set; } = DeviceIdentityService.CurrentSchemeVersion;
    public string TokenSha256 { get; set; } = "";
    public string SerialTokenSha256 { get; set; } = "";
    public string UsbContainerSha256 { get; set; } = "";
    public string Source { get; set; } = "";
    public string Confidence { get; set; } = "";
    public bool Verified { get; set; }
    public string Product { get; set; } = "";
    public string CapturedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed class DestructiveOperationInput
{
    public string File { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
}

/// <summary>
/// One planned step. A partition step has one source range. A GPT step has both
/// primary and backup sources and is always written/verified as one transaction.
/// </summary>
public sealed class DestructiveOperationStep
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "partition";
    public string Name { get; set; } = "";
    public int Lun { get; set; }
    public ulong StartSector { get; set; }
    public ulong SectorCount { get; set; }
    public int SectorSize { get; set; }
    public string SourceFile { get; set; } = "";
    public long SourceSizeBytes { get; set; }
    public string SourceSha256 { get; set; } = "";
    public string? SecondarySourceFile { get; set; }
    public long SecondarySizeBytes { get; set; }
    public string? SecondarySha256 { get; set; }
    public ulong SecondaryStartSector { get; set; }
    public ulong SecondarySectorCount { get; set; }
    public bool Sparse { get; set; }
    public bool Sensitive { get; set; }
    public string Verification { get; set; } = "sha256";
}

public sealed class DestructiveOperationJournal
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    public string OperationType { get; set; } = "";
    /// <summary>For a rollback journal: the interrupted operation it belongs to.</summary>
    public string? ParentOperationId { get; set; }
    public string Product { get; set; } = "";
    public string Model { get; set; } = "";
    public string Memory { get; set; } = "";
    public int SectorSize { get; set; }
    public DestructiveOperationIdentity? DeviceIdentity { get; set; }
    public string SourceFolder { get; set; } = "";
    public string? ManifestFile { get; set; }
    public string? ManifestSha256 { get; set; }
    public string? RollbackBackupFolder { get; set; }
    public List<DestructiveOperationInput> Inputs { get; set; } = [];
    public List<DestructiveOperationStep> Steps { get; set; } = [];
    public int CurrentStepIndex { get; set; }
    public int LastConfirmedStepIndex { get; set; } = -1;
    public string State { get; set; } = DestructiveOperationStates.Prepared;
    public string CreatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string UpdatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string? Error { get; set; }

    public bool WriteStarted => State is DestructiveOperationStates.WriteStarted
        or DestructiveOperationStates.RecoveryRequired
        or DestructiveOperationStates.CompletedToolReported
        or DestructiveOperationStates.Verified
        or DestructiveOperationStates.RolledBack;

    public void Touch()
    {
        UpdatedUtc = DateTimeOffset.UtcNow.ToString("O");
    }
}

public enum DestructiveOperationStatus
{
    Missing,
    Prepared,
    WriteStarted,
    RecoveryRequired,
    CompletedToolReported,
    Verified,
    RolledBack,
    Corrupt
}

public sealed record DestructiveOperationState(
    DestructiveOperationStatus Status, DestructiveOperationJournal? Journal, string Error)
{
    public static DestructiveOperationState Missing { get; } =
        new(DestructiveOperationStatus.Missing, null, "");

    /// <summary>
    /// Only states that may leave the phone partially written block new
    /// destructive work. A prepared journal never issued a write, and terminal
    /// states have already passed the operation's post-write checks.
    /// </summary>
    public bool BlocksDestructiveWrites => Status is
        DestructiveOperationStatus.WriteStarted
        or DestructiveOperationStatus.RecoveryRequired
        or DestructiveOperationStatus.Corrupt;
}

public sealed class DestructiveOperationJournalStore
{
    public const string JournalFileName = "destructive-operation-journal.json";
    private const long MaxJournalBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string BackupRoot { get; }
    public string JournalPath { get; }

    public DestructiveOperationJournalStore(string backupRoot, string? journalFileName = null)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("A backup root is required for the operation journal.",
                nameof(backupRoot));
        var fileName = journalFileName ?? JournalFileName;
        if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName)
            throw new ArgumentException("The operation journal file name is invalid.",
                nameof(journalFileName));
        BackupRoot = Path.GetFullPath(backupRoot);
        JournalPath = Path.Combine(BackupRoot, fileName);
    }

    public DestructiveOperationState GetState()
    {
        if (!File.Exists(JournalPath)) return DestructiveOperationState.Missing;
        try
        {
            var info = new FileInfo(JournalPath);
            if (info.Length <= 0 || info.Length > MaxJournalBytes)
                return Corrupt("The destructive operation journal has an invalid size.");
            var journal = JsonSerializer.Deserialize<DestructiveOperationJournal>(
                File.ReadAllText(JournalPath), JsonOptions);
            var error = Validate(journal);
            if (error is not null) return Corrupt(error);
            return new DestructiveOperationState(ToStatus(journal!.State), journal, "");
        }
        catch (Exception ex)
        {
            return Corrupt("The destructive operation journal is corrupt: " + ex.Message);
        }
    }

    public void Save(DestructiveOperationJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        journal.Touch();
        var error = Validate(journal);
        if (error is not null)
            throw new InvalidDataException(
                "Refusing to save an invalid destructive operation journal: " + error);

        Directory.CreateDirectory(BackupRoot);
        var temp = Path.Combine(BackupRoot,
            JournalFileName + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var json = JsonSerializer.Serialize(journal, JsonOptions);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, JournalPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public void Delete()
    {
        if (File.Exists(JournalPath)) File.Delete(JournalPath);
    }

    private static string? Validate(DestructiveOperationJournal? journal)
    {
        if (journal is null) return "The operation journal JSON is empty.";
        if (journal.FormatVersion != DestructiveOperationJournal.CurrentFormatVersion)
            return $"Unknown operation journal format version {journal.FormatVersion}.";
        if (string.IsNullOrWhiteSpace(journal.OperationId))
            return "The operation journal has no operation id.";
        if (journal.OperationType is not (DestructiveOperationTypes.FullFlash
            or DestructiveOperationTypes.FullRestore
            or DestructiveOperationTypes.FullFlashRollback))
            return $"The operation journal has an unknown operation type '{journal.OperationType}'.";
        if (journal.OperationType == DestructiveOperationTypes.FullFlashRollback
            && string.IsNullOrWhiteSpace(journal.ParentOperationId))
            return "The rollback journal has no parent operation id.";
        if (journal.OperationType != DestructiveOperationTypes.FullFlashRollback
            && !string.IsNullOrWhiteSpace(journal.ParentOperationId))
            return "Only a rollback journal may have a parent operation id.";
        if (string.IsNullOrWhiteSpace(journal.Product))
            return "The operation journal has no product.";
        if (!EdlStorage.IsSupported(journal.Memory))
            return $"The operation journal has an unsupported storage type '{journal.Memory}'.";
        if (journal.SectorSize <= 0)
            return "The operation journal has an invalid sector size.";
        if (string.IsNullOrWhiteSpace(journal.SourceFolder))
            return "The operation journal has no source folder.";
        if (journal.Steps.Count == 0)
            return "The operation journal has no planned steps.";
        if (journal.CurrentStepIndex < 0 || journal.CurrentStepIndex > journal.Steps.Count)
            return "The operation journal has an invalid current step index.";
        if (journal.LastConfirmedStepIndex < -1
            || journal.LastConfirmedStepIndex >= journal.Steps.Count)
            return "The operation journal has an invalid last confirmed step index.";
        if (journal.State is not (DestructiveOperationStates.Prepared
            or DestructiveOperationStates.WriteStarted
            or DestructiveOperationStates.RecoveryRequired
            or DestructiveOperationStates.CompletedToolReported
            or DestructiveOperationStates.Verified
            or DestructiveOperationStates.RolledBack))
            return $"The operation journal has an unknown state '{journal.State}'.";
        if (string.IsNullOrWhiteSpace(journal.CreatedUtc)
            || string.IsNullOrWhiteSpace(journal.UpdatedUtc))
            return "The operation journal has no creation/update timestamp.";
        if (journal.DeviceIdentity is { } identity)
        {
            var identityError = DeviceIdentityService.Validate(identity);
            if (identityError is not null) return identityError;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in journal.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id))
                return "The operation journal contains an empty or duplicate step id.";
            if (step.Kind is not ("partition" or "gpt" or "bootable-drive"))
                return $"The operation journal contains an unknown step kind '{step.Kind}'.";
            if (string.IsNullOrWhiteSpace(step.Name))
                return "The operation journal contains a step without a name.";
            if (step.Lun < 0 || step.Lun > 5)
                return $"The operation journal contains an invalid LUN {step.Lun}.";
            if (step.SectorSize <= 0)
                return "The operation journal contains an invalid sector size.";
            if (step.Kind == "bootable-drive") continue;
            if (step.SectorCount == 0)
                return $"The operation journal step {step.Name} has a zero sector count.";
            if (string.IsNullOrWhiteSpace(step.SourceFile))
                return $"The operation journal step {step.Name} has no source file.";
            if (!IsSha256(step.SourceSha256))
                return $"The operation journal step {step.Name} has an invalid source SHA-256.";
            if (step.SourceSizeBytes <= 0)
                return $"The operation journal step {step.Name} has an invalid source size.";
            if (step.Kind == "gpt")
            {
                if (string.IsNullOrWhiteSpace(step.SecondarySourceFile)
                    || !IsSha256(step.SecondarySha256)
                    || step.SecondarySizeBytes <= 0
                    || step.SecondarySectorCount == 0)
                    return $"The operation journal GPT step {step.Name} is missing its backup copy.";
            }
        }

        foreach (var input in journal.Inputs)
        {
            if (string.IsNullOrWhiteSpace(input.File) || input.SizeBytes < 0
                || !IsSha256(input.Sha256))
                return "The operation journal contains an invalid input record.";
        }
        if (journal.ManifestSha256 is not null && !IsSha256(journal.ManifestSha256))
            return "The operation journal has an invalid manifest SHA-256.";
        return null;
    }

    private static DestructiveOperationStatus ToStatus(string state) => state switch
    {
        DestructiveOperationStates.Prepared => DestructiveOperationStatus.Prepared,
        DestructiveOperationStates.WriteStarted => DestructiveOperationStatus.WriteStarted,
        DestructiveOperationStates.RecoveryRequired => DestructiveOperationStatus.RecoveryRequired,
        DestructiveOperationStates.CompletedToolReported => DestructiveOperationStatus.CompletedToolReported,
        DestructiveOperationStates.Verified => DestructiveOperationStatus.Verified,
        DestructiveOperationStates.RolledBack => DestructiveOperationStatus.RolledBack,
        _ => DestructiveOperationStatus.Corrupt
    };

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    private static DestructiveOperationState Corrupt(string error) =>
        new(DestructiveOperationStatus.Corrupt, null, error);
}
