using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZteToolbox.Services;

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

    public async Task BackupAsync(int diagPort, string outputFile, CancellationToken ct = default)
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
        await File.WriteAllTextAsync(outputFile + ".sha256", hash + Environment.NewLine, ct);
        await File.WriteAllTextAsync(Path.ChangeExtension(outputFile, ".json"),
            JsonSerializer.Serialize(new
            {
                FormatVersion = 1,
                File = Path.GetFileName(outputFile),
                SizeBytes = new FileInfo(outputFile).Length,
                Sha256 = hash,
                Created = DateTimeOffset.Now.ToString("O")
            }, new JsonSerializerOptions { WriteIndented = true }), ct);
        _log.Success("qcn", "QCN backup finished: " + outputFile);
    }

    public async Task RestoreAsync(int diagPort, string inputFile, CancellationToken ct = default)
    {
        if (diagPort <= 0) throw new ArgumentOutOfRangeException(nameof(diagPort));
        if (!File.Exists(inputFile)) throw new FileNotFoundException("QCN file not found", inputFile);
        var expectedHash = await ReadExpectedHashAsync(inputFile, ct);
        if (expectedHash is not null)
        {
            var actual = await ComputeSha256Async(inputFile, ct);
            if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The QCN SHA-256 does not match its sidecar. Refusing to write a modified backup.");
        }
        _log.Info("qcn", $"Writing QCN to COM{diagPort}...");
        var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
            ["-w", "-p", diagPort.ToString(), "-f", inputFile],
            Path.GetDirectoryName(inputFile), "qcn", TimeSpan.FromMinutes(30), ct);
        var marker = result.Combined.Contains("Writing Data File to phone... OK",
            StringComparison.OrdinalIgnoreCase);
        if (!result.Success || !marker)
            throw new InvalidOperationException("QCN write failed.\n" + result.Combined);
        _log.Success("qcn", "QCN restore finished.");
    }

    private static async Task<string?> ReadExpectedHashAsync(string inputFile, CancellationToken ct)
    {
        var textFile = inputFile + ".sha256";
        if (File.Exists(textFile))
        {
            var text = (await File.ReadAllTextAsync(textFile, ct)).Trim();
            if (text.Length >= 32) return text;
        }
        var jsonFile = Path.ChangeExtension(inputFile, ".json");
        if (!File.Exists(jsonFile)) return null;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(jsonFile, ct));
            if (document.RootElement.TryGetProperty("Sha256", out var hash))
                return hash.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
        return null;
    }

    private static async Task<string> ComputeSha256Async(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
}
