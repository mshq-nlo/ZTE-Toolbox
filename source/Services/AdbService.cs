using System.IO;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed class AdbService
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public AdbService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    private Task<ProcessResult> RunAsync(string serial, IEnumerable<string> args, string source = "adb",
        TimeSpan? timeout = null, CancellationToken ct = default, bool mirror = true)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            list.Add("-s");
            list.Add(serial);
        }
        list.AddRange(args);
        return _process.RunAsync(_paths.Tool("adb.exe"), list, source: source,
            timeout: timeout ?? TimeSpan.FromSeconds(60), cancellationToken: ct, mirrorOutput: mirror);
    }

    public async Task<ProcessResult> ShellAsync(string serial, string command, CancellationToken ct = default,
        TimeSpan? timeout = null, bool mirror = true)
    {
        return await RunAsync(serial, ["shell", command], timeout: timeout ?? TimeSpan.FromSeconds(60),
            ct: ct, mirror: mirror);
    }

    public async Task<string> GetPropAsync(string serial, string key, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["shell", "getprop", key], timeout: TimeSpan.FromSeconds(15),
            ct: ct, mirror: false);
        return result.Output.Trim();
    }

    public async Task<bool> IsRootAsync(string serial, CancellationToken ct = default)
    {
        var id = await ShellAsync(serial, "id", ct, TimeSpan.FromSeconds(15), mirror: false);
        if (id.Output.Contains("uid=0", StringComparison.Ordinal)) return true;
        var su = await ShellAsync(serial, "su -c id", ct, TimeSpan.FromSeconds(15), mirror: false);
        return su.Output.Contains("uid=0", StringComparison.Ordinal);
    }

    public async Task<bool> HasPackageAsync(string serial, string package, CancellationToken ct = default)
    {
        var result = await ShellAsync(serial, "pm list packages " + package, ct,
            TimeSpan.FromSeconds(15), mirror: false);
        return result.Output.Split('\n')
            .Any(line => line.Trim().Equals("package:" + package, StringComparison.OrdinalIgnoreCase));
    }

    public async Task EnsureRootAsync(string serial, CancellationToken ct = default)
    {
        if (await IsRootAsync(serial, ct)) return;
        throw new InvalidOperationException(
            "Root access is required for this operation. Open Magisk/KernelSU and grant root to ADB shell.");
    }

    public async Task RebootAsync(string serial, string target = "", CancellationToken ct = default)
    {
        var args = string.IsNullOrWhiteSpace(target) ? new[] { "reboot" } : ["reboot", target];
        var result = await RunAsync(serial, args, timeout: TimeSpan.FromSeconds(30), ct: ct);
        if (!result.Success) throw new InvalidOperationException("ADB reboot failed: " + result.Combined);
    }

    public async Task PushAsync(string serial, string local, string remote, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["push", local, remote], timeout: TimeSpan.FromMinutes(20), ct: ct);
        if (!result.Success) throw new InvalidOperationException("ADB push failed: " + result.Combined);
    }

    public async Task PullAsync(string serial, string remote, string local, CancellationToken ct = default)
    {
        var result = await RunAsync(serial, ["pull", remote, local], timeout: TimeSpan.FromMinutes(40), ct: ct);
        if (!result.Success) throw new InvalidOperationException("ADB pull failed: " + result.Combined);
    }

    public async Task<string?> GetSlotAsync(string serial, CancellationToken ct = default)
    {
        var suffix = await GetPropAsync(serial, "ro.boot.slot_suffix", ct);
        if (!string.IsNullOrWhiteSpace(suffix)) return suffix.TrimStart('_').ToLowerInvariant();
        var slot = await GetPropAsync(serial, "ro.boot.slot", ct);
        return string.IsNullOrWhiteSpace(slot) ? null : slot.TrimStart('_').ToLowerInvariant();
    }

    public async Task<string?> ResolvePartitionPathAsync(string serial, string partition, CancellationToken ct = default)
    {
        if (partition.StartsWith("/dev/", StringComparison.OrdinalIgnoreCase)) return partition;
        var safe = partition.Replace("'", "");
        var byName = "/dev/block/by-name/" + safe;
        var root = await IsRootAsync(serial, ct);
        var cmd = root ? $"su -c \"ls {byName} 2>/dev/null\"" : $"ls {byName} 2>/dev/null";
        var result = await ShellAsync(serial, cmd, ct, TimeSpan.FromSeconds(15), mirror: false);
        if (result.Output.Contains("/dev/block/", StringComparison.Ordinal)) return byName;

        // Some vendor layouts expose the block device directly by partition name.
        var direct = "/dev/block/" + safe;
        cmd = root ? $"su -c \"ls {direct} 2>/dev/null\"" : $"ls {direct} 2>/dev/null";
        result = await ShellAsync(serial, cmd, ct, TimeSpan.FromSeconds(15), mirror: false);
        return result.Output.Contains("/dev/block/", StringComparison.Ordinal) ? direct : null;
    }

    public async Task ReadPartitionToFileAsync(string serial, string partition, string destination,
        CancellationToken ct = default)
    {
        await EnsureRootAsync(serial, ct);
        var path = await ResolvePartitionPathAsync(serial, partition, ct)
                   ?? throw new InvalidOperationException($"Partition '{partition}' was not found under /dev/block/by-name.");
        var remote = $"/sdcard/zte_read_{Guid.NewGuid():N}.img";
        _log.Info("adb", $"Reading {partition} from {path}");
        var dd = await ShellAsync(serial, $"su -c \"dd if={path} of={remote} bs=4M\"",
            ct, TimeSpan.FromMinutes(60));
        if (!dd.Success)
            throw new InvalidOperationException("dd read failed: " + dd.Combined);
        try
        {
            await PullAsync(serial, remote, destination, ct);
        }
        finally
        {
            await ShellAsync(serial, $"rm -f {remote}", ct, TimeSpan.FromSeconds(15), mirror: false);
        }
    }

    public async Task WritePartitionFromFileAsync(string serial, string partition, string source,
        CancellationToken ct = default)
    {
        await EnsureRootAsync(serial, ct);
        var path = await ResolvePartitionPathAsync(serial, partition, ct)
                   ?? throw new InvalidOperationException($"Partition '{partition}' was not found under /dev/block/by-name.");

        if (!File.Exists(source)) throw new FileNotFoundException("Image not found", source);
        var sourceSize = new FileInfo(source).Length;
        var partitionSize = await GetPartitionSizeAsync(serial, path, ct);
        if (partitionSize is > 0 && sourceSize > partitionSize)
            throw new InvalidOperationException(
                $"Image is larger than partition {partition} ({sourceSize} > {partitionSize} bytes).");

        var backupFolder = Path.Combine(_paths.BackupRoot, "adb_partitions");
        Directory.CreateDirectory(backupFolder);
        var backup = Path.Combine(backupFolder,
            $"{partition}_{DateTime.Now:yyyyMMdd_HHmmss}.img");
        _log.Info("adb", $"Backing up {partition} -> {backup}");
        await ReadPartitionToFileAsync(serial, partition, backup, ct);

        var remote = "/data/local/tmp/zte_write.img";
        _log.Info("adb", $"Writing {source} to {path}");
        await PushAsync(serial, source, remote, ct);
        try
        {
            var dd = await ShellAsync(serial, $"su -c \"dd if={remote} of={path} bs=4M\"",
                ct, TimeSpan.FromMinutes(60));
            if (!dd.Success)
                throw new InvalidOperationException("dd write failed: " + dd.Combined);
            await ShellAsync(serial, "sync", ct, TimeSpan.FromSeconds(15), mirror: false);
        }
        finally
        {
            await ShellAsync(serial, $"rm -f {remote}", ct, TimeSpan.FromSeconds(15), mirror: false);
        }
    }

    private async Task<long?> GetPartitionSizeAsync(string serial, string devicePath, CancellationToken ct)
    {
        var result = await ShellAsync(serial,
            $"su -c \"blockdev --getsize64 {devicePath} 2>/dev/null || stat -c %s {devicePath} 2>/dev/null\"",
            ct, TimeSpan.FromSeconds(15), mirror: false);
        return long.TryParse(result.Output.Trim(), out var size) && size > 0 ? size : null;
    }
}
