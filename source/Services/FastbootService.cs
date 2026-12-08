using System.IO;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed class FastbootService
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public FastbootService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    private Task<ProcessResult> RunAsync(string serial, IEnumerable<string> args, string source = "fastboot",
        TimeSpan? timeout = null, CancellationToken ct = default, bool mirror = true)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            list.Add("-s");
            list.Add(serial);
        }
        list.AddRange(args);
        return _process.RunAsync(_paths.Tool("fastboot.exe"), list, source: source,
            timeout: timeout ?? TimeSpan.FromSeconds(60), cancellationToken: ct, mirrorOutput: mirror);
    }

    public async Task<IReadOnlyList<string>> DevicesAsync(CancellationToken ct = default)
    {
        var result = await RunAsync("", ["devices"], timeout: TimeSpan.FromSeconds(8), ct: ct, mirror: false);
        return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Split('\t', ' ')[0])
            .ToList();
    }

    public async Task<string> GetVarAsync(string serial, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["getvar", name], timeout: TimeSpan.FromSeconds(15),
            ct: ct, mirror: false);
        foreach (var raw in result.Combined.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                return line[(name.Length + 1)..].Trim();
        }
        return "";
    }

    public async Task FetchAsync(string serial, string partition, string outputFile,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(partition)) throw new ArgumentException("Partition is required.", nameof(partition));
        var folder = Path.GetDirectoryName(Path.GetFullPath(outputFile));
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Output folder is required.", nameof(outputFile));
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder,
            Path.GetFileNameWithoutExtension(outputFile) + ".tmp-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var result = await RunAsync(serial, ["fetch", partition, temp],
                timeout: TimeSpan.FromMinutes(10), ct: ct);
            if (!result.Success)
                throw new InvalidOperationException(
                    $"fastboot fetch {partition} failed. This device or bootloader cannot provide a " +
                    "verifiable partition backup; use the EDL or ADB method instead.\n" + result.Combined);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                throw new InvalidDataException(
                    $"fastboot reported success but returned no data for {partition}.");
            File.Move(temp, outputFile, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public async Task FlashAsync(string serial, string partition, string image, CancellationToken ct = default)
    {
        if (!File.Exists(image)) throw new FileNotFoundException("Image not found", image);
        var result = await RunAsync(serial, ["flash", partition, image], timeout: TimeSpan.FromMinutes(30), ct: ct);
        if (!result.Success) throw new InvalidOperationException($"fastboot flash {partition} failed: " + result.Combined);
    }

    private Task<ProcessResult> RunAsync(string serial, IEnumerable<string> args, string? workingDirectory,
        string source, TimeSpan? timeout, CancellationToken ct, bool mirror = true)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            list.Add("-s");
            list.Add(serial);
        }
        list.AddRange(args);
        return _process.RunAsync(_paths.Tool("fastboot.exe"), list, workingDirectory: workingDirectory,
            source: source, timeout: timeout ?? TimeSpan.FromSeconds(60), cancellationToken: ct, mirrorOutput: mirror);
    }

    public async Task BootAsync(string serial, string image, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["boot", image], timeout: TimeSpan.FromMinutes(5), ct: ct);
        if (!result.Success) throw new InvalidOperationException("fastboot boot failed: " + result.Combined);
    }

    public async Task UnlockAsync(string serial, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["flashing", "unlock"], timeout: TimeSpan.FromMinutes(5), ct: ct);
        _log.Info("fastboot", result.Combined);
        if (!result.Success) throw new InvalidOperationException("fastboot flashing unlock failed: " + result.Combined);
    }

    public async Task LockAsync(string serial, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["flashing", "lock"], timeout: TimeSpan.FromMinutes(5), ct: ct);
        _log.Info("fastboot", result.Combined);
        if (!result.Success) throw new InvalidOperationException("fastboot flashing lock failed: " + result.Combined);
    }

    public async Task SetActiveAsync(string serial, string slot, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["--set-active=" + slot], timeout: TimeSpan.FromSeconds(30), ct: ct);
        if (!result.Success) throw new InvalidOperationException("fastboot set_active failed: " + result.Combined);
    }

    public async Task RebootAsync(string serial, string target = "", CancellationToken ct = default)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(target)) args.Add("reboot");
        else
        {
            args.Add("reboot");
            args.Add(target);
        }
        var result = await RunAsync(serial, args, timeout: TimeSpan.FromSeconds(30), ct: ct);
        if (!result.Success) throw new InvalidOperationException("fastboot reboot failed: " + result.Combined);
    }

    public async Task RebootBootloaderAsync(string serial, CancellationToken ct = default) =>
        await RebootAsync(serial, "bootloader", ct);

    public async Task RebootEdlAsync(string serial, CancellationToken ct = default) =>
        await RebootAsync(serial, "edl", ct);

    public async Task RebootFastbootdAsync(string serial, CancellationToken ct = default) =>
        await RebootAsync(serial, "fastboot", ct);

    public async Task RunAsyncOemRebootRecoveryAsync(string serial, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["oem", "reboot-recovery"], timeout: TimeSpan.FromSeconds(30), ct: ct);
        if (!result.Success)
        {
            // Some bootloaders only accept the standard reboot command.
            _log.Warn("fastboot", "oem reboot-recovery failed; trying reboot recovery.");
            result = await RunAsync(serial, ["reboot", "recovery"], timeout: TimeSpan.FromSeconds(30), ct: ct);
            if (!result.Success)
                throw new InvalidOperationException("fastboot could not reboot to recovery: " + result.Combined);
        }
    }
}
