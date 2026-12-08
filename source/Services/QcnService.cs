using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZteToolbox.Services;

public sealed record QcnDeviceIdentity(string Product, string Serial);

public sealed record QcnRestoreOptions(QcnDeviceIdentity? Identity, bool AllowUnverifiedImport,
    string? RollbackFile);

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

        if (!identityVerified)
            _log.Warn("qcn", "Restoring an unverified QCN import. Only the file hash was checked, " +
                             "not the device identity.");

        _log.Info("qcn", $"Writing QCN to COM{diagPort}...");
        var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
            ["-w", "-p", diagPort.ToString(), "-f", inputFile],
            Path.GetDirectoryName(inputFile), "qcn", TimeSpan.FromMinutes(30), ct);
        var marker = result.Combined.Contains("Writing Data File to phone... OK",
            StringComparison.OrdinalIgnoreCase);
        if (!result.Success || !marker)
            throw new InvalidOperationException("QCN write failed.\n" + result.Combined);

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
