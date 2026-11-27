using System.IO;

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
        _log.Info("qcn", $"Reading QCN from COM{diagPort} to {outputFile}...");
        var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
            ["-r", "-p", diagPort.ToString(), "-f", folder, "-n", name],
            folder, "qcn", TimeSpan.FromMinutes(30), ct);
        if (!result.Combined.Contains("Reading QCN from phone... OK", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(outputFile))
            throw new InvalidOperationException("QCN read failed.\n" + result.Combined);
        if (!File.Exists(outputFile))
            throw new InvalidOperationException("QCNTool reported success but the file was not created.");
        _log.Success("qcn", "QCN backup finished: " + outputFile);
    }

    public async Task RestoreAsync(int diagPort, string inputFile, CancellationToken ct = default)
    {
        if (diagPort <= 0) throw new ArgumentOutOfRangeException(nameof(diagPort));
        if (!File.Exists(inputFile)) throw new FileNotFoundException("QCN file not found", inputFile);
        _log.Info("qcn", $"Writing QCN to COM{diagPort}...");
        var result = await _process.RunAsync(_paths.Tool("QCNTool.exe"),
            ["-w", "-p", diagPort.ToString(), "-f", inputFile],
            Path.GetDirectoryName(inputFile), "qcn", TimeSpan.FromMinutes(30), ct);
        if (!result.Combined.Contains("Writing Data File to phone... OK", StringComparison.OrdinalIgnoreCase)
            && !result.Success)
            throw new InvalidOperationException("QCN write failed.\n" + result.Combined);
        _log.Success("qcn", "QCN restore finished.");
    }
}
