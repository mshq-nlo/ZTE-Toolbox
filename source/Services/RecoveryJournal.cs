using System.IO;
using System.Text.Json;

namespace ZteToolbox.Services;

/// <summary>
/// Persistent per-partition EDL write journal. The file is written to disk before
/// the first Firehose write of a partition and is only closed after the full
/// readback has been verified. While it is in write-started or recovery-required
/// state no other destructive operation may start.
/// </summary>
public static class PartitionWriteJournalStates
{
    public const string Prepared = "prepared";
    public const string WriteStarted = "write-started";
    public const string Verified = "verified";
    public const string RecoveryRequired = "recovery-required";
}

public sealed class PartitionWriteJournal
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string OperationId { get; set; } = "";
    public string Product { get; set; } = "";
    public string Model { get; set; } = "";
    public string Memory { get; set; } = "";
    public int Lun { get; set; }
    public string Partition { get; set; } = "";
    public ulong StartSector { get; set; }
    public ulong SectorCount { get; set; }
    public int SectorSize { get; set; }
    public long SizeBytes { get; set; }
    public string BackupFile { get; set; } = "";
    public long BackupSizeBytes { get; set; }
    public string BackupSha256 { get; set; } = "";
    public string ImageFile { get; set; } = "";
    public long ImageSizeBytes { get; set; }
    public ulong ImageSectorCount { get; set; }
    public string ImageSha256 { get; set; } = "";
    public string State { get; set; } = PartitionWriteJournalStates.Prepared;
    public string Created { get; set; } = DateTimeOffset.Now.ToString("O");
    public string Updated { get; set; } = DateTimeOffset.Now.ToString("O");
    public string? Error { get; set; }
}

public enum PartitionWriteJournalStatus
{
    Missing,
    Prepared,
    WriteStarted,
    Verified,
    RecoveryRequired,
    Corrupt
}

public sealed record PartitionWriteJournalState(
    PartitionWriteJournalStatus Status, PartitionWriteJournal? Journal, string Error)
{
    public static PartitionWriteJournalState Missing { get; } =
        new(PartitionWriteJournalStatus.Missing, null, "");

    /// <summary>Only these states must stop every other destructive operation.</summary>
    public bool BlocksDestructiveWrites => Status is
        PartitionWriteJournalStatus.WriteStarted
        or PartitionWriteJournalStatus.RecoveryRequired
        or PartitionWriteJournalStatus.Corrupt;
}

/// <summary>
/// Atomic store for the single active partition write journal. There can only be
/// one destructive partition write at a time in the application.
/// </summary>
public sealed class PartitionWriteJournalStore
{
    public const string JournalFileName = "partition-write-journal.json";
    private const long MaxJournalBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string BackupRoot { get; }
    public string JournalPath { get; }

    public PartitionWriteJournalStore(string backupRoot)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("A backup root is required for the write journal.", nameof(backupRoot));
        BackupRoot = Path.GetFullPath(backupRoot);
        JournalPath = Path.Combine(BackupRoot, JournalFileName);
    }

    public PartitionWriteJournalState GetState()
    {
        if (!File.Exists(JournalPath)) return PartitionWriteJournalState.Missing;
        try
        {
            var info = new FileInfo(JournalPath);
            if (info.Length <= 0 || info.Length > MaxJournalBytes)
                return Corrupt("The partition write journal has an invalid size.");
            var journal = JsonSerializer.Deserialize<PartitionWriteJournal>(
                File.ReadAllText(JournalPath), JsonOptions);
            var error = Validate(journal);
            if (error is not null) return Corrupt(error);
            return new PartitionWriteJournalState(ToStatus(journal!.State), journal, "");
        }
        catch (Exception ex)
        {
            return Corrupt("The partition write journal is corrupt: " + ex.Message);
        }
    }

    public void Save(PartitionWriteJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var error = Validate(journal);
        if (error is not null)
            throw new InvalidDataException("Refusing to save an invalid partition write journal: " + error);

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

    private static string? Validate(PartitionWriteJournal? journal)
    {
        if (journal is null) return "The journal JSON is empty.";
        if (journal.FormatVersion != PartitionWriteJournal.CurrentFormatVersion)
            return $"Unknown journal format version {journal.FormatVersion}.";
        if (string.IsNullOrWhiteSpace(journal.OperationId))
            return "The journal has no operation id.";
        if (string.IsNullOrWhiteSpace(journal.Partition))
            return "The journal has no partition name.";
        if (journal.Lun < 0 || journal.Lun > 5)
            return $"The journal has an invalid LUN {journal.Lun}.";
        if (journal.SectorSize <= 0)
            return "The journal has an invalid sector size.";
        if (journal.SectorCount == 0)
            return "The journal has a zero sector count.";
        if (!EdlStorage.IsSupported(journal.Memory))
            return $"The journal has an unsupported storage type '{journal.Memory}'.";
        if (string.IsNullOrWhiteSpace(journal.BackupFile))
            return "The journal has no backup path.";
        if (journal.BackupSizeBytes <= 0)
            return "The journal has an invalid backup size.";
        if (!IsSha256(journal.BackupSha256))
            return "The journal has an invalid backup SHA-256.";
        if (journal.SizeBytes <= 0)
            return "The journal has an invalid partition size.";
        long expected;
        try
        {
            expected = checked((long)journal.SectorCount * journal.SectorSize);
            _ = checked(journal.StartSector + journal.SectorCount);
        }
        catch (OverflowException)
        {
            return "The journal sector range overflows.";
        }
        if (journal.SizeBytes != expected || journal.BackupSizeBytes != expected)
            return "The journal geometry does not match its declared size.";
        if (journal.State is not (PartitionWriteJournalStates.Prepared
            or PartitionWriteJournalStates.WriteStarted
            or PartitionWriteJournalStates.Verified
            or PartitionWriteJournalStates.RecoveryRequired))
            return $"The journal has an unknown state '{journal.State}'.";
        if (string.IsNullOrWhiteSpace(journal.Created) || string.IsNullOrWhiteSpace(journal.Updated))
            return "The journal has no creation/update timestamp.";
        return null;
    }

    private static PartitionWriteJournalStatus ToStatus(string state) => state switch
    {
        PartitionWriteJournalStates.Prepared => PartitionWriteJournalStatus.Prepared,
        PartitionWriteJournalStates.WriteStarted => PartitionWriteJournalStatus.WriteStarted,
        PartitionWriteJournalStates.Verified => PartitionWriteJournalStatus.Verified,
        PartitionWriteJournalStates.RecoveryRequired => PartitionWriteJournalStatus.RecoveryRequired,
        _ => PartitionWriteJournalStatus.Corrupt
    };

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(c =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    private static PartitionWriteJournalState Corrupt(string error) =>
        new(PartitionWriteJournalStatus.Corrupt, null, error);
}
