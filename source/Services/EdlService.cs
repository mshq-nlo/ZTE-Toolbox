using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public static class EdlStorage
{
    public const string Auto = "auto";
    public const string Ufs = "ufs";
    public const string Emmc = "emmc";
    public const string Spinor = "spinor";

    public static int SectorSize(string memory) => memory.Equals(Emmc, StringComparison.OrdinalIgnoreCase) ? 512 : 4096;

    public static string Normalize(string? memory)
    {
        if (string.IsNullOrWhiteSpace(memory)) return Auto;
        var value = memory.Trim().ToLowerInvariant();
        return value is Ufs or Emmc or Spinor or Auto ? value : Auto;
    }
}

public sealed class EdlService
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public EdlService(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public async Task<string> PrepareAsync(int port, string programmerPath, string requestedMemory, string configurePlan,
        string workDir, CancellationToken ct)
    {
        if (port <= 0) throw new ArgumentOutOfRangeException(nameof(port), "Select a valid 9008 COM port.");
        if (!File.Exists(programmerPath) && !Directory.Exists(programmerPath))
            throw new FileNotFoundException("EDL programmer not found", programmerPath);

        Directory.CreateDirectory(workDir);
        await SendProgrammerAsync(port, programmerPath, ct);

        var memory = EdlStorage.Normalize(requestedMemory);
        if (memory != EdlStorage.Auto)
        {
            await TryConfigureAsync(port, memory, configurePlan, workDir, ct);
            return memory;
        }

        foreach (var candidate in new[] { EdlStorage.Ufs, EdlStorage.Emmc, EdlStorage.Spinor })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await TryConfigureAsync(port, candidate, configurePlan, workDir, ct);
                if (await ProbeMemoryAsync(port, candidate, workDir, ct))
                {
                    _log.Success("edl", $"Storage detected as {candidate}");
                    return candidate;
                }
            }
            catch (Exception ex)
            {
                _log.Trace("edl", $"Probe {candidate} failed: {ex.Message}");
            }
        }

        throw new InvalidOperationException("Unable to detect UFS/eMMC storage. Send the programmer again and select the storage type manually.");
    }

    public async Task SendProgrammerAsync(int port, string programmerPath, CancellationToken ct)
    {
        var portArg = $@"\\.\COM{port}";
        string[] args;
        var isMulti = Directory.Exists(programmerPath);
        if (isMulti)
        {
            var names = new[]
            {
                ("36", "multi_image_qti.mbn"), ("37", "multi_image.mbn"), ("21", "xbl_sc.elf"),
                ("60", "signed_firmware_soc_view.elf"), ("59", "sequencer_ram.elf"),
                ("61", "tme_config.elf"), ("13", "prog_firehose_ddr.elf"), ("38", "xbl_config_devprg.elf")
            };
            var list = new List<string> { "-p", portArg };
            foreach (var (mode, name) in names)
            {
                var path = Path.Combine(programmerPath, name);
                if (!File.Exists(path))
                    throw new FileNotFoundException($"Multi-image programmer file missing: {name}", path);
                list.Add("-s");
                list.Add($"{mode}:{path}");
            }
            args = list.ToArray();
        }
        else
        {
            args = ["-p", portArg, "-s", "13:" + programmerPath];
        }

        _log.Info("edl", isMulti ? "Sending multi-image programmer..." : "Sending programmer...");
        var result = await _process.RunAsync(_paths.Tool("QSaharaServer.exe"), args,
            source: "sahara", timeout: TimeSpan.FromMinutes(3), cancellationToken: ct);
        var text = result.Combined;
        var accepted = text.Contains("File transferred successfully", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("Successfully uploaded all images", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("[portstatus]firehose", StringComparison.OrdinalIgnoreCase);
        if (!accepted)
            throw new InvalidOperationException("Sahara programmer upload failed. Re-enter 9008 mode and try again.\n" + text);
        _log.Success("edl", "Programmer accepted; device is in Firehose mode.");
    }

    private async Task TryConfigureAsync(int port, string memory, string plan, string workDir, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var trace = Path.Combine(workDir, "port_trace.txt");
        try { if (File.Exists(trace)) File.Delete(trace); } catch { }

        if (plan.Equals("zte", StringComparison.OrdinalIgnoreCase))
        {
            var xml = Path.Combine(workDir, "configure-zte.xml");
            var data = new XElement("data",
                new XElement("configure",
                    new XAttribute("MemoryName", memory),
                    new XAttribute("Verbose", "0"),
                    new XAttribute("AlwaysValidate", "0"),
                    new XAttribute("MaxDigestTableSizeInBytes", "8192"),
                    new XAttribute("MaxPayloadSizeToTargetInBytes", "1048576"),
                    new XAttribute("ZlpAwareHost", "1"),
                    new XAttribute("SkipStorageInit", "0"),
                    new XAttribute("Oem", "ZTE")));
            WriteXml(xml, data);
            var zte = await _process.RunAsync(_paths.Tool("qcedlcmdhelper.exe"),
                ["-p", "COM" + port, "-m", "xml", "-f", xml], workingDirectory: workDir,
                source: "edl-config", timeout: TimeSpan.FromMinutes(2), cancellationToken: ct);
            if (!zte.Success)
                _log.Warn("edl", "ZTE configure helper returned an error; continuing with a read probe.");
            return;
        }

        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--configure",
             "--mainoutputdir=" + workDir, "--noprompt"],
            workingDirectory: workDir, source: "edl-config", timeout: TimeSpan.FromMinutes(3),
            cancellationToken: ct);

        if (!TraceAccepted(trace))
        {
            _log.Warn("edl", "Default configure did not report ACK; retrying with --fix_config.");
            result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
                [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--configure", "--fix_config",
                 "--mainoutputdir=" + workDir, "--noprompt"],
                workingDirectory: workDir, source: "edl-config", timeout: TimeSpan.FromMinutes(3),
                cancellationToken: ct);
        }

        if (TraceAccepted(trace))
            _log.Success("edl", $"{memory} configure accepted.");
        else
            _log.Warn("edl", $"{memory} configure was not confirmed. A read probe will verify access.");
    }

    private static bool TraceAccepted(string traceFile)
    {
        try
        {
            if (!File.Exists(traceFile)) return false;
            var text = File.ReadAllText(traceFile);
            return text.Contains("Got the ACK for the <configure>", StringComparison.OrdinalIgnoreCase)
                   || text.Contains("Target returned NAK for your <configure> but it does not seem to be an error",
                       StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public async Task<bool> ProbeMemoryAsync(int port, string memory, string workDir, CancellationToken ct)
    {
        var expectedSectors = memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase) ? 34 : 6;
        var expectedBytes = expectedSectors * EdlStorage.SectorSize(memory);
        var probe = Path.Combine(workDir, $"probe_{memory}.bin");
        try { if (File.Exists(probe)) File.Delete(probe); } catch { }
        try
        {
            await ReadSectorsAsync(port, memory, 0, 0, expectedSectors, probe, workDir, ct);
            return File.Exists(probe) && new FileInfo(probe).Length == expectedBytes;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> ReadGptAsync(int port, string memory, int lun, string workDir, CancellationToken ct)
    {
        var sectors = memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase) ? 1024 : 128;
        var file = Path.Combine(workDir, $"gpt_main{lun}.bin");
        await ReadSectorsAsync(port, memory, lun, 0, sectors, file, workDir, ct);
        return file;
    }

    public async Task ReadSectorsAsync(int port, string memory, int lun, ulong startSector, int sectors,
        string outputFile, string workDir, CancellationToken ct)
    {
        if (sectors <= 0) throw new ArgumentOutOfRangeException(nameof(sectors), "Sector count must be positive.");
        Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
        var expectedBytes = checked((long)sectors * EdlStorage.SectorSize(memory));
        var temp = Path.Combine(workDir, $"read_{Guid.NewGuid():N}.xml");
        var fileName = Path.GetFileName(outputFile);
        var data = new XElement("data",
            new XElement("program",
                new XAttribute("SECTOR_SIZE_IN_BYTES", EdlStorage.SectorSize(memory)),
                new XAttribute("filename", fileName),
                new XAttribute("physical_partition_number", lun),
                new XAttribute("label", "ZTE_READ"),
                new XAttribute("start_sector", startSector),
                new XAttribute("num_partition_sectors", sectors)));
        WriteXml(temp, data);
        try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }

        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--sendxml=" + temp,
             "--convertprogram2read", "--mainoutputdir=" + Path.GetDirectoryName(outputFile)!,
             "--skip_config", "--noprompt"],
            workingDirectory: workDir, source: "edl-read", timeout: TimeSpan.FromMinutes(30),
            cancellationToken: ct);

        if (!File.Exists(outputFile))
            throw new InvalidOperationException($"EDL read failed for {outputFile}.\n{result.Combined}");

        var actualBytes = new FileInfo(outputFile).Length;
        if (actualBytes < expectedBytes)
            throw new InvalidOperationException(
                $"EDL read returned {actualBytes} of {expectedBytes} bytes for {outputFile}.\n{result.Combined}");
        if (actualBytes > expectedBytes)
        {
            // Some loaders pad the last sector; keep the image at the exact requested size.
            using var stream = new FileStream(outputFile, FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.SetLength(expectedBytes);
        }
    }

    public async Task ReadPartitionAsync(int port, string memory, string label, int lun, ulong startSector,
        ulong sectors, string outputFile, string workDir, CancellationToken ct)
    {
        if (sectors == 0) throw new InvalidOperationException($"Partition {label} has zero size.");
        Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
        var expectedTotal = checked((long)sectors * EdlStorage.SectorSize(memory));
        try { if (File.Exists(outputFile)) File.Delete(outputFile); } catch { }

        const int chunkSectors = 262_144;
        var remaining = sectors;
        var start = startSector;
        var partIndex = 0;
        await using var output = File.Create(outputFile);
        try
        {
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min((ulong)chunkSectors, remaining);
                var part = Path.Combine(workDir, $"part_{Guid.NewGuid():N}.bin");
                _log.Info("edl", $"Reading {label}: start={start}, sectors={count}, part={partIndex + 1}");
                await ReadSectorsAsync(port, memory, lun, start, count, part, workDir, ct);
                await using (var input = File.OpenRead(part))
                    await input.CopyToAsync(output, ct);
                try { File.Delete(part); } catch { }
                start += (ulong)count;
                remaining -= (ulong)count;
                partIndex++;
            }

            if (output.Length != expectedTotal)
                throw new InvalidOperationException(
                    $"EDL read for {label} returned {output.Length} of {expectedTotal} bytes.");
        }
        catch
        {
            try { output.Close(); } catch { }
            try { File.Delete(outputFile); } catch { }
            throw;
        }
    }

    public async Task WritePartitionAsync(int port, string memory, string label, ulong startSector, ulong sectors,
        string image, int lun, string workDir, CancellationToken ct)
    {
        if (!File.Exists(image)) throw new FileNotFoundException("Image not found", image);
        var temp = Path.Combine(workDir, $"write_{Guid.NewGuid():N}.xml");
        var fileName = Path.GetFileName(image);
        var sparse = IsSparse(image);
        var program = new XElement("program",
            new XAttribute("SECTOR_SIZE_IN_BYTES", EdlStorage.SectorSize(memory)),
            new XAttribute("filename", fileName),
            new XAttribute("label", label),
            new XAttribute("physical_partition_number", lun),
            new XAttribute("start_sector", startSector),
            new XAttribute("num_partition_sectors", sectors));
        if (sparse) program.Add(new XAttribute("sparse", "true"));
        WriteXml(temp, new XElement("data", program));

        _log.Info("edl", $"Writing {label}: start={startSector}, sectors={sectors}, sparse={sparse}");
        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--search_path=" + Path.GetDirectoryName(image)!,
             "--sendxml=" + temp, "--mainoutputdir=" + workDir, "--skip_config",
             "--showpercentagecomplete", "--noprompt"],
            workingDirectory: workDir, source: "edl-write", timeout: TimeSpan.FromMinutes(90),
            cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException($"EDL write failed for {label}.\n{result.Combined}");
    }

    public async Task WriteGptAsync(int port, string memory, int lun, string gptFile, string workDir,
        CancellationToken ct)
    {
        var sectors = memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase) ? 34u : 6u;
        // The GPT file is a 512 KB readback; only the primary GPT area is written.
        var trimmed = Path.Combine(workDir, $"gpt_primary_{lun}.bin");
        var required = checked((int)(sectors * (uint)EdlStorage.SectorSize(memory)));
        if (new FileInfo(gptFile).Length < required)
            throw new InvalidOperationException($"GPT file is too small: {gptFile}");

        await using (var input = File.OpenRead(gptFile))
        await using (var output = File.Create(trimmed))
        {
            var buffer = new byte[required];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = await input.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
                if (count == 0) break;
                read += count;
            }
            if (read != buffer.Length)
                throw new InvalidOperationException($"Could not read the complete primary GPT from {gptFile}.");
            await output.WriteAsync(buffer, ct);
        }
        await WritePartitionAsync(port, memory, "PrimaryGPT", 0, sectors, trimmed, lun, workDir, ct);
    }

    public async Task FlashXmlsAsync(int port, string memory, string folder,
        IReadOnlyList<string> xmlFiles, string workDir, CancellationToken ct)
    {
        if (xmlFiles.Count == 0) throw new InvalidOperationException("No rawprogram XML files were found.");

        // The original toolbox sends the complete comma-separated XML list to one
        // fh_loader session. Starting a new session per file can leave the phone
        // half-flashed if one of them fails.
        var names = xmlFiles.Select(Path.GetFileName).ToList();
        _log.Info("edl", $"Flashing {names.Count} XML file(s) in one session: {string.Join(", ", names)}");
        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--search_path=" + folder,
             "--sendxml=" + string.Join(',', names), "--mainoutputdir=" + workDir, "--skip_config",
             "--showpercentagecomplete", "--noprompt"],
            workingDirectory: workDir, source: "edl-flash", timeout: TimeSpan.FromMinutes(90),
            cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException(
                $"Flashing {string.Join(", ", names)} failed.\n{result.Combined}");
    }

    public async Task SendPowerAsync(int port, string memory, string value, string workDir,
        CancellationToken ct)
    {
        var xml = Path.Combine(workDir, $"power_{Guid.NewGuid():N}.xml");
        WriteXml(xml, new XElement("data", new XElement("power",
            new XAttribute("DelayInSeconds", "0"), new XAttribute("value", value))));
        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--sendxml=" + xml,
             "--mainoutputdir=" + workDir, "--skip_config", "--noprompt"],
            workingDirectory: workDir, source: "edl-power", timeout: TimeSpan.FromSeconds(60),
            cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException("EDL power command failed.\n" + result.Combined);
    }

    public Task RebootToSystemAsync(int port, string memory, string workDir, CancellationToken ct) =>
        SendPowerAsync(port, memory, "reset", workDir, ct);

    public Task RebootToEdlAsync(int port, string memory, string workDir, CancellationToken ct) =>
        SendPowerAsync(port, memory, "reset_to_edl", workDir, ct);

    public async Task SetBootableStorageDriveAsync(int port, string memory, int value, string workDir,
        CancellationToken ct)
    {
        var xml = Path.Combine(workDir, $"setboot_{Guid.NewGuid():N}.xml");
        WriteXml(xml, new XElement("data", new XElement("setbootablestoragedrive",
            new XAttribute("value", value))));
        var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
            [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--sendxml=" + xml,
             "--mainoutputdir=" + workDir, "--skip_config", "--noprompt"],
            workingDirectory: workDir, source: "edl-boot", timeout: TimeSpan.FromSeconds(60),
            cancellationToken: ct);
        if (!result.Success)
            throw new InvalidOperationException("setbootablestoragedrive failed.\n" + result.Combined);
    }

    public static bool IsSparse(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) != 4) return false;
            return magic[0] == 0x3A && magic[1] == 0xFF && magic[2] == 0x26 && magic[3] == 0xED;
        }
        catch { return false; }
    }

    private static void WriteXml(string file, XElement data)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false
        };
        using var writer = XmlWriter.Create(file, settings);
        new XDocument(new XDeclaration("1.0", "utf-8", null), data).Save(writer);
    }
}
