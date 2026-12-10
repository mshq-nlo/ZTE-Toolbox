using System.IO;
using System.Text;
using System.Xml.Linq;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public sealed record RecordedCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    string Source);

public sealed record WriteRecord(
    string Label,
    string FileName,
    string SourcePath,
    int Lun,
    ulong StartSector,
    ulong Sectors);

/// <summary>
/// Dry-run IProcessRunner. It records every command and emulates only the file
/// side effects that the production code needs for GPT/partition tests.
/// </summary>
public sealed class FakeProcessRunner : IProcessRunner
{
    public List<RecordedCommand> Commands { get; } = [];
    public List<WriteRecord> Writes { get; } = [];
    public Dictionary<(int Lun, ulong Start, ulong Sectors), byte[]> WrittenPartitions { get; } = [];
    private readonly List<(int Lun, ulong Start, ulong Sectors, int SectorSize, byte[] Data)> _writtenRanges = [];
    public List<int> BootableDriveValues { get; } = [];
    public List<string> Reboots { get; } = [];
    public bool FailFrpWrite { get; set; }
    public bool FailAblWrite { get; set; }
    public bool FailQcnWrite { get; set; }
    public bool CancelQcnWrite { get; set; }
    public int MagiskbootExitCode { get; set; }
    public string MagiskbootOutput { get; set; } = "ANDROID! header parsed";
    public string? FailWriteLabelOnce { get; set; }
    public string? CancelAfterWriteFileName { get; set; }
    public bool GptFailLun0 { get; set; } = true;
    public byte[] GptBytes { get; set; } = GptSynthetic.CreateDefault();
    public int GptLun { get; set; } = 4;
    public ProcessResult SaharaResult { get; set; } = new(
        0, "[portstatus]firehose\nFIREHOSE MODE DETECTED\n", "", false, false);
    public string SlotOutput { get; set; } = "[BasicInfo]\nSlot_Current b\n";

    public Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        string source = "process",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        bool mirrorOutput = true)
    {
        var args = arguments?.ToList() ?? [];
        Commands.Add(new RecordedCommand(fileName, args, workingDirectory, source));

        var tool = Path.GetFileName(fileName).ToLowerInvariant();
        var result = tool switch
        {
            "fh_loader.exe" => HandleFhLoader(args),
            "qsaharaserver.exe" => SaharaResult,
            "gpttool.exe" => HandleGptTool(args),
            "qcntool.exe" => HandleQcnTool(args),
            "magiskboot.exe" => new ProcessResult(MagiskbootExitCode, MagiskbootOutput, "", false, false),
            _ => Ok()
        };
        return Task.FromResult(result);
    }

    private ProcessResult HandleFhLoader(IReadOnlyList<string> args)
    {
        var sendXml = Arg(args, "--sendxml=");
        if (string.IsNullOrWhiteSpace(sendXml)) return Ok();
        if (sendXml.Contains(',')) return Ok(); // FlashXmlsAsync one-session package list.

        var searchPath = Arg(args, "--search_path=") ?? "";
        var sendPath = Path.IsPathRooted(sendXml)
            ? sendXml
            : Path.Combine(searchPath, sendXml);
        if (!File.Exists(sendPath))
            return Fail("sendxml file is missing: " + sendXml);

        XDocument document;
        try
        {
            document = XDocument.Load(sendPath);
        }
        catch (Exception ex)
        {
            return Fail("sendxml is not valid XML: " + ex.Message);
        }

        var boot = document.Descendants("setbootablestoragedrive").FirstOrDefault();
        if (boot is not null)
        {
            var value = (int?)boot.Attribute("value");
            if (value.HasValue) BootableDriveValues.Add(value.Value);
            return Ok();
        }

        var power = document.Descendants("power").FirstOrDefault();
        if (power is not null)
        {
            Reboots.Add((string?)power.Attribute("value") ?? "");
            return Ok();
        }

        var program = document.Descendants("program").FirstOrDefault();
        if (program is null) return Ok();

        var label = (string?)program.Attribute("label") ?? "";
        var fileName = (string?)program.Attribute("filename") ?? "";
        var lun = (int?)program.Attribute("physical_partition_number") ?? 0;
        var start = (ulong?)program.Attribute("start_sector") ?? 0;
        var sectors = (ulong?)program.Attribute("num_partition_sectors") ?? 0;
        var sectorSize = (int?)program.Attribute("SECTOR_SIZE_IN_BYTES")
                         ?? EdlStorage.SectorSize("ufs");

        if (args.Contains("--convertprogram2read", StringComparer.OrdinalIgnoreCase))
            return WriteReadResult(args, fileName, lun, start, sectors, sectorSize, label);

        var search = Arg(args, "--search_path=") ?? "";
        var sourcePath = Path.Combine(search, fileName);
        Writes.Add(new WriteRecord(label, fileName, sourcePath, lun, start, sectors));

        if (FailWriteLabelOnce is not null
            && label.Equals(FailWriteLabelOnce, StringComparison.OrdinalIgnoreCase))
        {
            FailWriteLabelOnce = null;
            return Fail("Simulated failure while writing " + label + ".");
        }
        if (FailAblWrite && fileName.Equals("abl_unlock.elf", StringComparison.OrdinalIgnoreCase))
            return Fail("Simulated failure while writing abl_unlock.elf.");
        if (FailFrpWrite && fileName.Equals("frp_unlock.img", StringComparison.OrdinalIgnoreCase))
            return Fail("Simulated failure while writing frp_unlock.img.");

        if (File.Exists(sourcePath))
        {
            var source = File.ReadAllBytes(sourcePath);
            var expected = checked((long)sectors * sectorSize);
            if (source.Length <= expected)
            {
                var stored = new byte[expected];
                if (WrittenPartitions.TryGetValue((lun, start, sectors), out var previous))
                    Buffer.BlockCopy(previous, 0, stored, 0, Math.Min(previous.Length, stored.Length));
                else if (label is "PrimaryGPT" or "BackupGPT")
                {
                    var offset = checked((long)start * sectorSize);
                    if (offset < GptBytes.Length)
                        Buffer.BlockCopy(GptBytes, (int)offset, stored, 0,
                            Math.Min(stored.Length, GptBytes.Length - (int)offset));
                }
                else
                {
                    stored.AsSpan().Fill((byte)(0x40 + lun));
                }
                Buffer.BlockCopy(source, 0, stored, 0, source.Length);
                WrittenPartitions[(lun, start, sectors)] = stored;
                _writtenRanges.Add((lun, start, sectors, sectorSize, source));

                if (label is "PrimaryGPT" or "BackupGPT")
                {
                    var offset = checked((long)start * sectorSize);
                    var needed = checked((int)(offset + stored.Length));
                    var gpt = GptBytes;
                    if (gpt.Length < needed)
                    {
                        Array.Resize(ref gpt, needed);
                        GptBytes = gpt;
                    }
                    Buffer.BlockCopy(stored, 0, GptBytes, (int)offset, stored.Length);
                }
            }
        }
        if (CancelAfterWriteFileName is not null
            && fileName.Equals(CancelAfterWriteFileName, StringComparison.OrdinalIgnoreCase))
        {
            CancelAfterWriteFileName = null;
            throw new OperationCanceledException(
                "Simulated cancellation immediately after writing " + fileName + ".");
        }
        return Ok();
    }

    private ProcessResult WriteReadResult(IReadOnlyList<string> args, string fileName, int lun,
        ulong start, ulong sectors, int sectorSize, string label)
    {
        var directory = Arg(args, "--mainoutputdir=") ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, fileName);
        var length = checked((int)(sectors * (ulong)sectorSize));
        var data = new byte[length];

        var isGpt = fileName.StartsWith("gpt_main", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("gpt_backup", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("probe_", StringComparison.OrdinalIgnoreCase);
        if (isGpt && lun == GptLun)
        {
            var sourceOffset = checked((int)(start * (ulong)sectorSize));
            if (sourceOffset < GptBytes.Length)
            {
                var copy = Math.Min(data.Length, GptBytes.Length - sourceOffset);
                Buffer.BlockCopy(GptBytes, sourceOffset, data, 0, copy);
            }
        }
        else if (!isGpt)
        {
            // Partition reads and backup-GPT reads: deterministic filler is enough.
            var fill = label.Equals("ZTE_READ", StringComparison.OrdinalIgnoreCase)
                ? (byte)(0x40 + lun)
                : (byte)(0x40 + lun);
            data.AsSpan().Fill(fill);
        }

        OverlayWrites(data, lun, start, sectors, sectorSize);
        File.WriteAllBytes(output, data);
        return Ok();
    }

    /// <summary>
    /// Returns the visible partition bytes after every recorded write, including
    /// a partial write over an untouched tail. This is the same model used for
    /// fh_loader readbacks.
    /// </summary>
    public byte[] ReadVirtual(int lun, ulong start, ulong sectors, int sectorSize)
    {
        var data = new byte[checked((int)(sectors * (ulong)sectorSize))];
        data.AsSpan().Fill((byte)(0x40 + lun));
        OverlayWrites(data, lun, start, sectors, sectorSize);
        return data;
    }

    private void OverlayWrites(byte[] data, int lun, ulong start, ulong sectors, int sectorSize)
    {
        var readStart = checked((long)start * sectorSize);
        var readEnd = readStart + checked((long)sectors * sectorSize);
        foreach (var range in _writtenRanges)
        {
            if (range.Lun != lun || range.SectorSize != sectorSize) continue;
            var writeStart = checked((long)range.Start * sectorSize);
            var writeEnd = writeStart + range.Data.Length;
            var from = Math.Max(readStart, writeStart);
            var to = Math.Min(readEnd, writeEnd);
            if (from >= to) continue;
            Buffer.BlockCopy(range.Data, checked((int)(from - writeStart)), data,
                checked((int)(from - readStart)), checked((int)(to - from)));
        }
    }

    private ProcessResult HandleQcnTool(IReadOnlyList<string> args)
    {
        if (args.Contains("-r", StringComparer.OrdinalIgnoreCase))
        {
            var folder = Arg(args, "-f");
            var name = Arg(args, "-n");
            if (folder is null || name is null)
                return Fail("QCNTool read command has no -f/-n arguments.");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name), Enumerable.Range(0, 1024)
                .Select(i => (byte)(i * 17)).ToArray());
            return new ProcessResult(0, "Reading QCN from phone... OK", "", false, false);
        }
        if (args.Contains("-w", StringComparer.OrdinalIgnoreCase))
        {
            if (CancelQcnWrite)
            {
                CancelQcnWrite = false;
                throw new OperationCanceledException("QCNTool write was cancelled (simulated).");
            }
            return FailQcnWrite
                ? Fail("QCNTool write failed (simulated).")
                : new ProcessResult(0, "Writing Data File to phone... OK", "", false, false);
        }
        return Ok();
    }

    private ProcessResult HandleGptTool(IReadOnlyList<string> args)
    {
        var path = Arg(args, "-p");
        var filter = Arg(args, "-f") ?? "";

        if (filter.StartsWith("print:", StringComparison.OrdinalIgnoreCase))
            return new ProcessResult(0, SlotOutput, "", false, false);

        if (path is null)
            return Fail("gpttool command has no -p path.");

        if (filter.StartsWith("rmpar:name:", StringComparison.OrdinalIgnoreCase))
        {
            var name = filter["rmpar:name:".Length..];
            try
            {
                GptSynthetic.RemovePartitionFile(path, name);
                return Ok();
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }
        }

        if (filter.StartsWith("switchslot:", StringComparison.OrdinalIgnoreCase))
        {
            var output = Arg(args, "-o");
            if (output is null) return Fail("gpttool switchslot has no -o path.");
            File.Copy(path, output, overwrite: true);
            return Ok();
        }

        return Ok();
    }

    private static string? Arg(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Equals(flag, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Count ? args[i + 1] : null;
            if (arg.StartsWith(flag, StringComparison.OrdinalIgnoreCase))
                return arg[flag.Length..];
        }
        return null;
    }

    private static ProcessResult Ok() => new(0, "ok", "", false, false);
    private static ProcessResult Fail(string message) => new(1, "", message, false, false);
}
