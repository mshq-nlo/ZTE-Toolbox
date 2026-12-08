using System.IO;
using System.Text.RegularExpressions;

namespace ZteToolbox.Services;

public enum SlotSwitchResult
{
    Changed,
    NotSupported,
    Failed
}

public sealed record SlotSwitchOutcome(SlotSwitchResult Result, string? Error);

public sealed partial class GptToolService
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public GptToolService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public async Task<string> PrintAsync(string gptFile, CancellationToken ct = default)
    {
        var result = await _process.RunAsync(_paths.Tool("gpttool.exe"),
            ["-p", gptFile, "-f", "print:default:default:sector:10"],
            Path.GetDirectoryName(gptFile), "gpttool", TimeSpan.FromMinutes(2), ct);
        if (!result.Success) throw new InvalidOperationException("gpttool print failed.\n" + result.Combined);
        return result.Combined;
    }

    public async Task<string?> GetCurrentSlotAsync(string gptFile, CancellationToken ct = default)
    {
        var output = await PrintAsync(gptFile, ct);
        var match = SlotRegex().Match(output);
        if (!match.Success) return null;
        var slot = match.Groups[1].Value.Trim().ToLowerInvariant();
        return slot is "a" or "b" ? slot : null;
    }

    public async Task<SlotSwitchOutcome> SwitchSlotAsync(string gptFile, string targetSlot,
        CancellationToken ct = default)
    {
        if (targetSlot is not ("a" or "b")) throw new ArgumentException("Slot must be a or b.", nameof(targetSlot));
        var outputFile = gptFile + ".slot-new";
        try
        {
            if (File.Exists(outputFile)) File.Delete(outputFile);
            var result = await _process.RunAsync(_paths.Tool("gpttool.exe"),
                ["-p", gptFile, "-f", "switchslot:" + targetSlot, "-o", outputFile],
                Path.GetDirectoryName(gptFile), "gpttool", TimeSpan.FromMinutes(2), ct);
            if (!result.Success || !File.Exists(outputFile))
            {
                if (result.Combined.Contains("not supported", StringComparison.OrdinalIgnoreCase))
                {
                    _log.Info("gpttool", "This LUN has no A/B slots; leaving its GPT unchanged.");
                    return new SlotSwitchOutcome(SlotSwitchResult.NotSupported, result.Combined);
                }
                return new SlotSwitchOutcome(SlotSwitchResult.Failed, result.Combined);
            }
            File.Copy(outputFile, gptFile, overwrite: true);
            _log.Info("gpttool", $"Switched active slot metadata to {targetSlot} in {Path.GetFileName(gptFile)}.");
            return new SlotSwitchOutcome(SlotSwitchResult.Changed, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SlotSwitchOutcome(SlotSwitchResult.Failed, ex.Message);
        }
        finally
        {
            try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }
        }
    }

    public async Task RemovePartitionAsync(string gptFile, string partitionName, CancellationToken ct = default)
    {
        var result = await _process.RunAsync(_paths.Tool("gpttool.exe"),
            ["-p", gptFile, "-f", $"rmpar:name:{partitionName}"],
            Path.GetDirectoryName(gptFile), "gpttool", TimeSpan.FromMinutes(2), ct);
        if (!result.Success)
            throw new InvalidOperationException($"gpttool could not remove {partitionName}.\n" + result.Combined);
        _log.Info("gpttool", $"Removed GPT entry {partitionName}.");
    }

    public async Task<string> PartitionXmlAsync(string gptFile, CancellationToken ct = default)
    {
        var output = gptFile + ".partition.xml";
        var result = await _process.RunAsync(_paths.Tool("gpttool.exe"),
            ["-p", gptFile, "-f", "print:qcedl_partitionxml", "-o", output],
            Path.GetDirectoryName(gptFile), "gpttool", TimeSpan.FromMinutes(2), ct);
        if (!result.Success) throw new InvalidOperationException("gpttool partition XML failed.\n" + result.Combined);
        return output;
    }

    [GeneratedRegex(@"\[BasicInfo\]\s*Slot_Current\s+([ab])\b", RegexOptions.IgnoreCase)]
    private static partial Regex SlotRegex();
}
