using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZteToolbox.Services;

public sealed record QcnDeviceIdentity(string Product, string Serial, string UsbContainer = "", string UsbInstanceId = "");

public sealed record QcnVerifiedTarget(int DiagPort, QcnDeviceIdentity Identity);

public delegate Task<QcnVerifiedTarget> QcnTargetVerifier(int requestedDiagPort,
    QcnDeviceIdentity expected, CancellationToken ct);

public sealed record QcnRestoreOptions(QcnDeviceIdentity? Identity, bool AllowUnverifiedImport,
    string? RollbackFile, QcnTargetVerifier? TargetVerifier = null);

public sealed record QcnRestoreResult(bool FileHashVerified, bool IdentityVerified,
    bool ContentVerified);

public sealed class QcnService
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public QcnService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public async Task BackupAsync(int diagPort, string outputFile, QcnDeviceIdentity? identity = null,
        CancellationToken ct = default)
    {
        if (diagPort <= 0) throw new ArgumentOutOfRangeException(nameof(diagPort));
        var folder = Path.GetDirectoryName(outputFile);
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Output folder is required.", nameof(outputFile));
        Directory.CreateDirectory(folder);
        var name = Path.GetFileName(outputFile);
        var tempName = Path.GetFileNameWithoutExtension(name)
                       + ".tmp-" + Guid.NewGuid().ToString("N") + ".qcn";
        var tempPath = Path.Combine(folder, tempName);
        _log.Info("qcn", $"Reading QCN from COM{diagPort} to {outputFile}...");
        try
        {
            var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
                ["-r", "-p", diagPort.ToString(), "-f", folder, "-n", tempName],
                folder, "qcn", TimeSpan.FromMinutes(30), ct);
            var marker = result.Combined.Contains("Reading QCN from phone... OK",
                StringComparison.OrdinalIgnoreCase);
            if (!result.Success || !marker)
                throw new InvalidOperationException("QCN read failed.\n" + result.Combined);
            if (!File.Exists(tempPath))
                throw new InvalidOperationException(
                    "QCNTool reported success but did not create a fresh temporary file.");
            if (new FileInfo(tempPath).Length == 0)
                throw new InvalidDataException("QCNTool created an empty QCN file.");
            File.Move(tempPath, outputFile, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }

        var hash = await ComputeSha256Async(outputFile, ct);
        var serial = string.IsNullOrWhiteSpace(identity?.Serial) ? "" : identity!.Serial.Trim();
        var manifest = new
        {
            FormatVersion = 2,
            File = Path.GetFileName(outputFile),
            SizeBytes = new FileInfo(outputFile).Length,
            Sha256 = hash,
            Created = DateTimeOffset.Now.ToString("O"),
            Product = identity?.Product ?? "",
            SerialHash = serial.Length == 0 ? "" : HashToken(serial),
            IdentityAvailable = serial.Length > 0
        };
        await File.WriteAllTextAsync(outputFile + ".sha256", hash + Environment.NewLine, ct);
        await File.WriteAllTextAsync(Path.ChangeExtension(outputFile, ".json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), ct);
        _log.Success("qcn", "QCN backup finished: " + outputFile);
    }

    public async Task<QcnRestoreResult> RestoreAsync(int diagPort, string inputFile,
        QcnRestoreOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (diagPort <= 0) throw new ArgumentOutOfRangeException(nameof(diagPort));
        if (!File.Exists(inputFile)) throw new FileNotFoundException("QCN file not found", inputFile);

        var metadata = await ReadMetadataAsync(inputFile, ct);
        var fileHash = await ComputeSha256Async(inputFile, ct);
        if (metadata.Hash is not null
            && !fileHash.Equals(metadata.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The QCN SHA-256 does not match its sidecar. Refusing to write a modified file.");

        var identityVerified = false;
        if (metadata.Manifest is { } manifest)
        {
            if (manifest.FormatVersion is < 1 or > 2)
                throw new InvalidDataException(
                    $"Unsupported QCN manifest format {manifest.FormatVersion}. Refusing to guess.");
            if (!manifest.File.Equals(Path.GetFileName(inputFile), StringComparison.OrdinalIgnoreCase)
                || manifest.SizeBytes != new FileInfo(inputFile).Length)
                throw new InvalidDataException(
                    "The QCN file name or size does not match its manifest. Refusing to write.");
            if (manifest.FormatVersion >= 2 && manifest.IdentityAvailable)
            {
                var currentSerial = options.Identity?.Serial?.Trim();
                if (currentSerial is { Length: > 0 }
                    && manifest.Product.Equals(options.Identity!.Product, StringComparison.OrdinalIgnoreCase)
                    && manifest.SerialHash.Equals(HashToken(currentSerial), StringComparison.OrdinalIgnoreCase))
                    identityVerified = true;
            }
        }

        if (!identityVerified && !options.AllowUnverifiedImport)
            throw new InvalidOperationException(
                "This QCN file is not proven to come from the connected phone. " +
                "Use a backup created from this exact device, or explicitly allow an unverified import.");

        var current = options.Identity;
        if (current is null || string.IsNullOrWhiteSpace(current.Serial))
            throw new InvalidOperationException(
                "A current physical-device identity (ADB serial) is required before writing QCN data. " +
                "Reconnect in Android with USB debugging enabled so the diagnostic port can be tied " +
                "to the same phone; refusing to guess.");
        var targetVerifier = options.TargetVerifier;
        if (targetVerifier is null)
            throw new InvalidOperationException(
                "A live ADB/DIAG target verifier is required before writing QCN data. " +
                "The port and physical-device mapping must be rechecked immediately before the write.");

        var journalStore = new QcnOperationJournalStore(_paths.BackupRoot);
        var prior = journalStore.GetState();
        if (prior.BlocksDestructiveWrites)
            throw new InvalidOperationException(
                "An unfinished QCN write requires recovery. Restore the pre-restore QCN backup " +
                "and verify the modem, then remove " + journalStore.JournalPath +
                " before any new write. " + prior.Error);

        var rollbackFile = options.RollbackFile ?? "";
        if (string.IsNullOrWhiteSpace(rollbackFile) || !File.Exists(rollbackFile))
            throw new InvalidOperationException(
                "A pre-restore QCN backup from this exact phone is required before writing QCN data. " +
                "The rollback file is missing or was not created.");
        var rollbackInfo = new FileInfo(rollbackFile);
        if (rollbackInfo.Length == 0)
            throw new InvalidDataException("The pre-restore QCN backup is empty. Refusing to write.");
        var rollbackHash = await ComputeSha256Async(rollbackFile, ct);
        var rollbackMetadata = await ReadMetadataAsync(rollbackFile, ct);
        if (rollbackMetadata.Hash is null
            || !rollbackHash.Equals(rollbackMetadata.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The pre-restore QCN backup has no verified SHA-256 sidecar/manifest. " +
                "Refusing to write QCN data without a verifiable rollback point.");
        if (rollbackMetadata.Manifest is not { FormatVersion: >= 2, IdentityAvailable: true } rollbackManifest
            || !rollbackManifest.Product.Equals(current.Product, StringComparison.OrdinalIgnoreCase)
            || !rollbackManifest.SerialHash.Equals(HashToken(current.Serial.Trim()),
                StringComparison.OrdinalIgnoreCase)
            || rollbackManifest.SizeBytes != rollbackInfo.Length)
            throw new InvalidOperationException(
                "The pre-restore QCN backup is not bound to this exact physical phone. " +
                "Refusing to write QCN data with an unproven rollback point.");
        var rollbackSize = rollbackInfo.Length;

        var verified = await VerifyTargetAsync(targetVerifier, diagPort, current, ct);
        diagPort = verified.DiagPort;
        current = verified.Identity;
        var identity = DeviceIdentityService.FromSerial(current.Product, current.Serial,
            current.UsbContainer, "qcn-adb-diag");

        var journal = new QcnOperationJournal
        {
            OperationId = Guid.NewGuid().ToString("N"),
            CreatedUtc = DateTimeOffset.UtcNow.ToString("O"),
            State = QcnOperationStates.Prepared,
            Product = current.Product,
            InputFile = Path.GetFullPath(inputFile),
            InputSizeBytes = new FileInfo(inputFile).Length,
            InputSha256 = fileHash,
            RollbackFile = string.IsNullOrWhiteSpace(rollbackFile) ? "" : Path.GetFullPath(rollbackFile),
            RollbackSizeBytes = rollbackSize,
            RollbackSha256 = rollbackHash,
            FileHashVerified = metadata.Hash is not null,
            IdentityVerified = identityVerified,
            AllowUnverifiedImport = options.AllowUnverifiedImport,
            DiagPort = diagPort.ToString(),
            DiagInstanceId = current.UsbInstanceId,
            DiagContainerId = current.UsbContainer,
            Identity = identity
        };

        journalStore.Save(journal);

        if (!identityVerified)
            _log.Warn("qcn", "Restoring an unverified QCN import. Only the file hash was checked, " +
                             "not the backup device identity.");

        var live = await VerifyTargetAsync(targetVerifier, diagPort, current, ct);
        diagPort = live.DiagPort;
        journal.DiagPort = diagPort.ToString();
        journal.DiagInstanceId = live.Identity.UsbInstanceId;
        journal.DiagContainerId = live.Identity.UsbContainer;
        journal.Identity = DeviceIdentityService.FromSerial(live.Identity.Product,
            live.Identity.Serial, live.Identity.UsbContainer, "qcn-adb-diag");

        try
        {
            journal.State = QcnOperationStates.WriteStarted;
            journal.Error = "";
            journalStore.Save(journal);
            _log.Info("qcn", $"Writing QCN to COM{diagPort} (journal {journalStore.JournalPath})...");

            var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
                ["-w", "-p", diagPort.ToString(), "-f", inputFile],
                Path.GetDirectoryName(inputFile), "qcn", TimeSpan.FromMinutes(30), ct);
            var marker = result.Combined.Contains("Writing Data File to phone... OK",
                StringComparison.OrdinalIgnoreCase);
            if (!result.Success || !marker)
                throw new InvalidOperationException("QCN write failed.\n" + result.Combined);

            journal.State = QcnOperationStates.CompletedToolReported;
            journal.Error = "";
            journalStore.Save(journal);
        }
        catch (OperationCanceledException ex)
        {
            MarkRecoveryRequired(journalStore, journal, "The QCN write was cancelled: " + ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            MarkRecoveryRequired(journalStore, journal, ex.Message);
            throw;
        }

        var restoreManifest = new
        {
            FormatVersion = 1,
            Created = DateTimeOffset.Now.ToString("O"),
            InputFile = Path.GetFileName(inputFile),
            InputSha256 = fileHash,
            FileHashVerified = metadata.Hash is not null,
            IdentityVerified = identityVerified,
            ContentReadbackVerified = false,
            RollbackFile = options.RollbackFile ?? ""
        };
        var manifestFolder = string.IsNullOrWhiteSpace(options.RollbackFile)
            ? Path.GetDirectoryName(inputFile)!
            : Path.GetDirectoryName(options.RollbackFile)!;
        Directory.CreateDirectory(manifestFolder);
        await File.WriteAllTextAsync(Path.Combine(manifestFolder,
            "qcn_restore_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json"),
            JsonSerializer.Serialize(restoreManifest, new JsonSerializerOptions { WriteIndented = true }), ct);

        _log.Success("qcn", "QCN restore finished (tool marker/exit code only; NV content was not read back).");
        return new QcnRestoreResult(metadata.Hash is not null, identityVerified, false);
    }

    private static async Task<QcnVerifiedTarget> VerifyTargetAsync(QcnTargetVerifier verifier,
        int requestedPort, QcnDeviceIdentity expected, CancellationToken ct)
    {
        var verified = await verifier(requestedPort, expected, ct);
        if (verified is null || verified.DiagPort <= 0)
            throw new InvalidOperationException(
                "The live ADB/DIAG target verifier returned an invalid diagnostic port. " +
                "The QCN write is blocked.");
        var live = verified.Identity;
        if (live is null
            || !live.Product.Equals(expected.Product, StringComparison.OrdinalIgnoreCase)
            || !live.Serial.Equals(expected.Serial, StringComparison.OrdinalIgnoreCase)
            || !live.UsbContainer.Equals(expected.UsbContainer, StringComparison.OrdinalIgnoreCase)
            || !live.UsbInstanceId.Equals(expected.UsbInstanceId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(live.Product)
            || string.IsNullOrWhiteSpace(live.Serial)
            || string.IsNullOrWhiteSpace(live.UsbContainer)
            || string.IsNullOrWhiteSpace(live.UsbInstanceId))
            throw new InvalidOperationException(
                "The ADB serial, product, DIAG PnP instance or USB container changed after the " +
                "pre-restore backup. The QCN write is blocked.");
        return verified;
    }

    private void MarkRecoveryRequired(QcnOperationJournalStore store,
        QcnOperationJournal journal, string error)
    {
        journal.State = QcnOperationStates.RecoveryRequired;
        journal.Error = error.Length > 2000 ? error[..2000] : error;
        try
        {
            store.Save(journal);
        }
        catch (Exception saveError)
        {
            _log.Error("qcn", "Could not persist the QCN recovery journal: " + saveError);
        }
    }

    private static async Task<QcnMetadata> ReadMetadataAsync(string inputFile, CancellationToken ct)
    {
        string? hash = null;
        var textFile = inputFile + ".sha256";
        if (File.Exists(textFile))
        {
            var text = (await File.ReadAllTextAsync(textFile, ct)).Trim();
            if (text.Length != 64 || !text.All(Uri.IsHexDigit))
                throw new InvalidDataException("The QCN .sha256 sidecar is malformed. Refusing to write.");
            hash = text;
        }

        QcnManifest? manifest = null;
        var jsonFile = Path.ChangeExtension(inputFile, ".json");
        if (File.Exists(jsonFile))
        {
            try
            {
                manifest = JsonSerializer.Deserialize<QcnManifest>(
                    await File.ReadAllTextAsync(jsonFile, ct),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    "The QCN manifest is corrupt. Refusing to write.", ex);
            }
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.File)
                || string.IsNullOrWhiteSpace(manifest.Sha256)
                || manifest.Sha256.Length != 64)
                throw new InvalidDataException(
                    "The QCN manifest is incomplete. Refusing to write.");
            if (hash is not null && !hash.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The QCN .sha256 and JSON manifest disagree. Refusing to write.");
            hash = manifest.Sha256;
        }
        return new QcnMetadata(hash, manifest);
    }

    /// <summary>
    /// Writes the pre-restore QCN backup recorded in a blocked QCN journal. The
    /// rollback file, its hash and its physical-device binding are revalidated
    /// before QCNTool is allowed to write. QCNTool still provides no NV readback,
    /// so a successful rollback is only "tool reported", never "verified".
    /// </summary>
    public async Task RecoverRollbackAsync(int diagPort, QcnOperationJournal journal,
        QcnDeviceIdentity current, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(current);
        if (diagPort <= 0) throw new ArgumentOutOfRangeException(nameof(diagPort));
        if (journal.FormatVersion != 1)
            throw new InvalidDataException(
                $"Unsupported QCN journal format {journal.FormatVersion}. Recovery is blocked.");
        if (string.IsNullOrWhiteSpace(current.Serial))
            throw new InvalidOperationException(
                "A current ADB serial is required before the recorded QCN rollback can be restored.");
        var currentIdentity = DeviceIdentityService.FromSerial(current.Product, current.Serial,
            current.UsbContainer, "qcn-rollback-adb-diag");
        if (!string.Equals(journal.DiagInstanceId, current.UsbInstanceId,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(journal.DiagContainerId, current.UsbContainer,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The diagnostic PnP instance/container no longer matches the QCN journal. " +
                "QCN rollback is blocked until the same DIAG port is restored.");
        if (!DeviceIdentityService.IsSameVerifiedDevice(journal.Identity, currentIdentity))
            throw new InvalidOperationException(
                "The connected physical phone does not match the QCN journal identity. " +
                "QCN rollback is blocked on this device.");

        var store = new QcnOperationJournalStore(_paths.BackupRoot);
        var live = store.GetState();
        if (live.Status is not (QcnOperationStatus.WriteStarted
                or QcnOperationStatus.RecoveryRequired)
            || live.Journal is null
            || !live.Journal.OperationId.Equals(journal.OperationId, StringComparison.Ordinal)
            || !string.Equals(live.Journal.RollbackFile, journal.RollbackFile,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(live.Journal.RollbackSha256, journal.RollbackSha256,
                StringComparison.OrdinalIgnoreCase)
            || live.Journal.RollbackSizeBytes != journal.RollbackSizeBytes
            || !string.Equals(live.Journal.DiagInstanceId, journal.DiagInstanceId,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(live.Journal.DiagContainerId, journal.DiagContainerId,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The QCN recovery journal changed or is no longer blocked. Reload the state before recovery.");
        if (string.IsNullOrWhiteSpace(journal.RollbackFile) || !File.Exists(journal.RollbackFile))
            throw new FileNotFoundException(
                "The pre-restore QCN rollback file recorded by the journal is missing. " +
                "Keep the journal and restore the file manually.", journal.RollbackFile);
        var rollbackInfo = new FileInfo(journal.RollbackFile);
        if (rollbackInfo.Length <= 0 || rollbackInfo.Length != journal.RollbackSizeBytes)
            throw new InvalidDataException(
                "The pre-restore QCN rollback file size does not match the journal. Recovery is blocked.");
        var rollbackHash = await ComputeSha256Async(journal.RollbackFile, ct);
        if (!rollbackHash.Equals(journal.RollbackSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The pre-restore QCN rollback SHA-256 does not match the journal. Recovery is blocked.");
        var rollbackMetadata = await ReadMetadataAsync(journal.RollbackFile, ct);
        if (rollbackMetadata.Hash is null
            || !rollbackHash.Equals(rollbackMetadata.Hash, StringComparison.OrdinalIgnoreCase)
            || rollbackMetadata.Manifest is not { FormatVersion: >= 2, IdentityAvailable: true } manifest
            || !manifest.File.Equals(Path.GetFileName(journal.RollbackFile),
                StringComparison.OrdinalIgnoreCase)
            || !manifest.Product.Equals(current.Product, StringComparison.OrdinalIgnoreCase)
            || !manifest.SerialHash.Equals(HashToken(current.Serial.Trim()),
                StringComparison.OrdinalIgnoreCase)
            || manifest.SizeBytes != rollbackInfo.Length)
            throw new InvalidOperationException(
                "The pre-restore QCN rollback is not bound to this exact physical phone. " +
                "Automatic rollback is blocked.");

        _log.Warn("qcn", $"Restoring the recorded pre-restore QCN rollback on COM{diagPort} " +
                          $"(journal {store.JournalPath}).");
        var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
            ["-w", "-p", diagPort.ToString(), "-f", journal.RollbackFile],
            Path.GetDirectoryName(journal.RollbackFile)!, "qcn", TimeSpan.FromMinutes(30), ct);
        var marker = result.Combined.Contains("Writing Data File to phone... OK",
            StringComparison.OrdinalIgnoreCase);
        if (!result.Success || !marker)
            throw new InvalidOperationException(
                "QCN rollback failed; the journal remains recovery-required.\n" + result.Combined);

        journal.State = QcnOperationStates.CompletedToolReported;
        journal.Error = "Pre-restore QCN rollback was reported successful by QCNTool; " +
                        "NV content was not read back.";
        store.Save(journal);
        _log.Success("qcn", "Pre-restore QCN rollback reported complete. NV content was not read back.");
    }

    private static string HashToken(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static async Task<string> ComputeSha256Async(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private sealed record QcnMetadata(string? Hash, QcnManifest? Manifest);

    private sealed class QcnManifest
    {
        public int FormatVersion { get; set; }
        public string File { get; set; } = "";
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public string Created { get; set; } = "";
        public string Product { get; set; } = "";
        public string SerialHash { get; set; } = "";
        public bool IdentityAvailable { get; set; }
    }
}
