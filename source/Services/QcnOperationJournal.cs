using System.IO;
using System.Text.Json;

namespace ZteToolbox.Services;

public static class QcnOperationStates
{
    public const string Prepared = "prepared";
    public const string WriteStarted = "write-started";
    public const string RecoveryRequired = "recovery-required";
    public const string CompletedToolReported = "completed-tool-reported";
}

public enum QcnOperationStatus
{
    Missing,
    Prepared,
    WriteStarted,
    RecoveryRequired,
    CompletedToolReported,
    Corrupt
}

/// <summary>
/// Persistent marker for a QCN write. QCNTool has no NV readback, so the
/// terminal state is "completed-tool-reported", never "verified".
/// </summary>
public sealed class QcnOperationJournal
{
    public int FormatVersion { get; set; } = 1;
    public string OperationId { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    public string UpdatedUtc { get; set; } = "";
    public string State { get; set; } = QcnOperationStates.Prepared;
    public string Product { get; set; } = "";
    public string InputFile { get; set; } = "";
    public long InputSizeBytes { get; set; }
    public string InputSha256 { get; set; } = "";
    public string RollbackFile { get; set; } = "";
    public long RollbackSizeBytes { get; set; }
    public string RollbackSha256 { get; set; } = "";
    public bool FileHashVerified { get; set; }
    public bool IdentityVerified { get; set; }
    public bool AllowUnverifiedImport { get; set; }
    public string DiagPort { get; set; } = "";
    public string DiagInstanceId { get; set; } = "";
    public string DiagContainerId { get; set; } = "";
    public DestructiveOperationIdentity? Identity { get; set; }
    public string Error { get; set; } = "";
}

public sealed record QcnOperationState(
    QcnOperationStatus Status, QcnOperationJournal? Journal, string Error)
{
    public static QcnOperationState Missing { get; } = new(QcnOperationStatus.Missing, null, "");

    public bool BlocksDestructiveWrites => Status is
        QcnOperationStatus.WriteStarted
        or QcnOperationStatus.RecoveryRequired
        or QcnOperationStatus.Corrupt;
}

public sealed class QcnOperationJournalStore
{
    public const string JournalFileName = "qcn-restore-journal.json";
    private const long MaxJournalBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string BackupRoot { get; }
    public string JournalPath { get; }

    public QcnOperationJournalStore(string backupRoot)
    {
        if (string.IsNullOrWhiteSpace(backupRoot))
            throw new ArgumentException("A backup root is required for the QCN journal.",
                nameof(backupRoot));
        BackupRoot = Path.GetFullPath(backupRoot);
        JournalPath = Path.Combine(BackupRoot, JournalFileName);
    }

    public QcnOperationState GetState()
    {
        if (!File.Exists(JournalPath)) return QcnOperationState.Missing;
        try
        {
            var info = new FileInfo(JournalPath);
            if (info.Length <= 0 || info.Length > MaxJournalBytes)
                return Corrupt("The QCN operation journal has an invalid size.");
            var journal = JsonSerializer.Deserialize<QcnOperationJournal>(
                File.ReadAllText(JournalPath), JsonOptions);
            var error = Validate(journal);
            if (error is not null) return Corrupt(error);
            return new QcnOperationState(ToStatus(journal!.State), journal, "");
        }
        catch (Exception ex)
        {
            return Corrupt("The QCN operation journal is corrupt: " + ex.Message);
        }
    }

    public void Save(QcnOperationJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        journal.UpdatedUtc = DateTimeOffset.UtcNow.ToString("O");
        var error = Validate(journal);
        if (error is not null)
            throw new InvalidDataException("Refusing to save an invalid QCN journal: " + error);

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
        try { if (File.Exists(JournalPath)) File.Delete(JournalPath); } catch { }
    }

    private static string? Validate(QcnOperationJournal? journal)
    {
        if (journal is null) return "The QCN operation journal is empty.";
        if (journal.FormatVersion != 1)
            return $"Unsupported QCN journal format {journal.FormatVersion}.";
        if (string.IsNullOrWhiteSpace(journal.OperationId)
            || journal.OperationId.Length > 128)
            return "The QCN journal has no valid operation id.";
        if (ToStatus(journal.State) == QcnOperationStatus.Corrupt)
            return $"Unknown QCN journal state '{journal.State}'.";
        if (!IsTimestamp(journal.CreatedUtc) || !IsTimestamp(journal.UpdatedUtc))
            return "The QCN journal has invalid timestamps.";
        if (!string.IsNullOrWhiteSpace(journal.Product) && journal.Product.Length > 128)
            return "The QCN journal product is invalid.";
        if (!Enum.IsDefined(typeof(QcnOperationStatus), ToStatus(journal.State))
            || ToStatus(journal.State) == QcnOperationStatus.Missing)
            return "The QCN journal state is invalid.";

        if (ToStatus(journal.State) != QcnOperationStatus.Prepared)
        {
            if (string.IsNullOrWhiteSpace(journal.InputFile)
                || journal.InputSizeBytes <= 0
                || !DestructiveOperationJournalStore.IsSha256(journal.InputSha256))
                return "The QCN journal has an invalid input record.";
            if (!File.Exists(journal.InputFile))
                return "The QCN journal input file is missing.";
            if (string.IsNullOrWhiteSpace(journal.RollbackFile)
                || journal.RollbackSizeBytes <= 0
                || !DestructiveOperationJournalStore.IsSha256(journal.RollbackSha256))
                return "The QCN journal has no valid pre-restore rollback record.";
            if (!File.Exists(journal.RollbackFile))
                return "The QCN journal rollback file is missing.";
            if (string.IsNullOrWhiteSpace(journal.DiagPort)
                || !int.TryParse(journal.DiagPort, out var diagPort)
                || diagPort <= 0)
                return "The QCN journal has no valid diagnostic COM port.";
            if (string.IsNullOrWhiteSpace(journal.DiagInstanceId)
                || journal.DiagInstanceId.Length > 512
                || string.IsNullOrWhiteSpace(journal.DiagContainerId)
                || journal.DiagContainerId.Length > 128)
                return "The QCN journal has no valid diagnostic PnP mapping.";
            var identityError = DeviceIdentityService.Validate(journal.Identity);
            if (identityError is not null) return identityError;
        }
        return null;
    }

    private static bool IsTimestamp(string value) =>
        DateTimeOffset.TryParse(value, out _);

    private static QcnOperationStatus ToStatus(string state) => state switch
    {
        QcnOperationStates.Prepared => QcnOperationStatus.Prepared,
        QcnOperationStates.WriteStarted => QcnOperationStatus.WriteStarted,
        QcnOperationStates.RecoveryRequired => QcnOperationStatus.RecoveryRequired,
        QcnOperationStates.CompletedToolReported => QcnOperationStatus.CompletedToolReported,
        _ => QcnOperationStatus.Corrupt
    };

    private static QcnOperationState Corrupt(string error) =>
        new(QcnOperationStatus.Corrupt, null, error);
}
