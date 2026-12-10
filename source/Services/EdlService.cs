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

    /// <summary>
    /// Sector size is only defined for storage types whose Firehose/GPT semantics
    /// have been verified. Unknown, auto and SPI NOR must never silently become 4096.
    /// </summary>
    public static int SectorSize(string memory) => Normalize(memory) switch
    {
        Ufs => 4096,
        Emmc => 512,
        _ => throw new NotSupportedException(
            $"Storage type '{memory}' is not supported for sector arithmetic. " +
            "Select UFS or eMMC; SPI NOR has no verified GPT layout.")
    };

    public static bool IsSupported(string memory) =>
        Normalize(memory) is Ufs or Emmc;

    public static string Normalize(string? memory)
    {
        if (string.IsNullOrWhiteSpace(memory)) return Auto;
        var value = memory.Trim().ToLowerInvariant();
        return value is Ufs or Emmc or Spinor or Auto ? value : Auto;
    }
}

public sealed record SaharaHandoffResult(
    int ExitCode,
    bool ProcessSucceeded,
    bool HandoffMarkerFound,
    string Summary,
    ProcessResult Process)
{
    public bool CandidateHandoff => HandoffMarkerFound;
}

public sealed class EdlService
{
    private static readonly TimeSpan SaharaUploadTimeout = TimeSpan.FromSeconds(90);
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
        var handoff = await SendProgrammerAsync(port, programmerPath, ct, workDir);

        var memory = EdlStorage.Normalize(requestedMemory);
        if (memory == EdlStorage.Spinor)
            throw new NotSupportedException(
                "SPI NOR is not supported: its Firehose semantics and GPT layout have not been verified.");
        if (memory == EdlStorage.Auto)
        {
            foreach (var candidate in new[] { EdlStorage.Ufs, EdlStorage.Emmc })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var configureAccepted = await TryConfigureAsync(port, candidate, configurePlan, workDir, ct);
                    var probeValidated = await ProbeMemoryAsync(port, candidate, workDir, ct);
                    if (probeValidated)
                    {
                        _log.Success("edl",
                            $"Storage detected as {candidate} (configure ACK: {configureAccepted}, GPT probe: valid)");
                        return candidate;
                    }
                }
                catch (Exception ex)
                {
                    _log.Trace("edl", $"Probe {candidate} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                "Unable to detect UFS/eMMC storage: the read-only GPT probe failed. " +
                DescribeHandoff(handoff) + " " +
                "Re-enter 9008 mode and try again, or select the storage type manually.");
        }

        var accepted = await TryConfigureAsync(port, memory, configurePlan, workDir, ct);
        _log.Info("edl", $"Firehose configure probe: {(accepted ? "accepted" : "not acknowledged")}");
        var storageValidated = await ProbeMemoryAsync(port, memory, workDir, ct);
        _log.Info("edl", $"{memory.ToUpperInvariant()} GPT probe: {(storageValidated ? "valid" : "invalid")}");
        _log.Info("edl", $"EDL session verified: {storageValidated.ToString().ToLowerInvariant()}");
        if (!storageValidated)
            throw new InvalidOperationException(
                $"The {memory} storage probe failed: Firehose did not return a valid GPT. " +
                DescribeHandoff(handoff) + " The session is not ready for reads or writes.");
        if (!accepted)
            _log.Warn("edl",
                $"{memory} configure was not acknowledged, but the read-only GPT probe succeeded. " +
                "Continuing with the verified storage geometry.");
        _log.Success("edl", $"{memory} storage confirmed by GPT probe.");
        return memory;
    }

    public async Task<SaharaHandoffResult> SendProgrammerAsync(int port, string programmerPath,
        CancellationToken ct, string? diagnosticDir = null)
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
        _log.Info("edl", $"Waiting for the Sahara hello (up to {SaharaUploadTimeout.TotalSeconds:0} s)...");
        var result = await _process.RunAsync(_paths.Tool("QSaharaServer.exe"), args,
            source: "sahara", timeout: SaharaUploadTimeout, cancellationToken: ct);
        await WriteSaharaDiagnosticsAsync(diagnosticDir, result);
        return EvaluateSahara(result, ct);
    }

    private SaharaHandoffResult EvaluateSahara(ProcessResult result, CancellationToken ct)
    {
        var firehoseMarker = result.ContainsAsciiMarker("[portstatus]firehose")
                             || result.ContainsAsciiMarker("FIREHOSE MODE DETECTED")
                             || result.ContainsAsciiMarker("EVENT FIREHOSE");
        _log.Info("edl", $"Sahara process exited: code={result.ExitCode}");
        _log.Info("edl", $"Firehose handoff marker observed: {firehoseMarker.ToString().ToLowerInvariant()}");
        var uploadMarker = result.ContainsAsciiMarker("File transferred successfully")
                           || result.ContainsAsciiMarker("Successfully uploaded all images");
        var summary = $"Sahara exit {result.ExitCode}; firehoseMarker={firehoseMarker}; " +
                      $"uploadMarker={uploadMarker}; timedOut={result.TimedOut}; cancelled={result.Cancelled}; " +
                      $"stdoutBytes={result.RawOutput?.Length ?? 0}; stderrBytes={result.RawError?.Length ?? 0}";
        _log.Info("edl", summary);

        if (result.Cancelled)
            throw new OperationCanceledException("Sahara programmer upload was cancelled.", ct);
        if (result.TimedOut)
            throw new InvalidOperationException(
                $"Sahara programmer upload timed out after {SaharaUploadTimeout.TotalSeconds:0} seconds. " +
                "The phone did not answer the EDL hello. Re-enter 9008 mode with the phone powered off, " +
                "try another USB port or cable, then retry.\n" + Tail(result.Combined));

        var handoff = new SaharaHandoffResult(result.ExitCode, result.Success, firehoseMarker, summary, result);
        if (firehoseMarker)
        {
            if (result.ExitCode != 0)
                _log.Warn("edl",
                    $"Sahara exited with code {result.ExitCode} after reporting Firehose. " +
                    "The handoff is unverified; the read-only GPT probe must confirm it.");
            else
                _log.Success("edl", "Sahara reported a Firehose handoff; verification follows.");
            return handoff;
        }

        if (!result.Success)
            throw new InvalidOperationException(
                $"Sahara programmer upload failed (exit {result.ExitCode}" +
                (result.TimedOut ? ", timeout" : "") + (result.Cancelled ? ", cancelled" : "") +
                "). Re-enter 9008 mode and try again.\n" + Tail(result.Combined));

        throw new InvalidOperationException(
            "Sahara programmer upload did not report a Firehose handoff. " +
            "Re-enter 9008 mode and try again.\n" + Tail(result.Combined));
    }

    public async Task VerifyFirehoseAsync(int port, string memory, string configurePlan, string workDir,
        SaharaHandoffResult handoff, CancellationToken ct)
    {
        var normalized = EdlStorage.Normalize(memory);
        if (!EdlStorage.IsSupported(normalized))
            throw new NotSupportedException($"Storage type '{memory}' cannot be verified.");
        var accepted = await TryConfigureAsync(port, normalized, configurePlan, workDir, ct);
        _log.Info("edl", $"Firehose configure probe: {(accepted ? "accepted" : "not acknowledged")}");
        var validated = await ProbeMemoryAsync(port, normalized, workDir, ct);
        _log.Info("edl", $"{normalized.ToUpperInvariant()} GPT probe: {(validated ? "valid" : "invalid")}");
        _log.Info("edl", $"EDL session verified: {validated.ToString().ToLowerInvariant()}");
        if (!validated)
            throw new InvalidOperationException(
                $"The {normalized} storage probe failed: Firehose did not return a valid GPT. " +
                DescribeHandoff(handoff) + " The session is not ready for reads or writes.");
        if (!accepted)
            _log.Warn("edl",
                $"{normalized} configure was not acknowledged, but the read-only GPT probe succeeded.");
        _log.Success("edl", $"{normalized} storage confirmed by GPT probe after Sahara handoff.");
    }

    private static string DescribeHandoff(SaharaHandoffResult handoff) =>
        handoff.Summary + (handoff.ExitCode != 0
            ? " The Firehose marker did not prove a successful upload; the read-only GPT probe did not validate it."
            : "");

    private async Task WriteSaharaDiagnosticsAsync(string? dir, ProcessResult result)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            if (result.RawOutput is { Length: > 0 } rawOut)
                await File.WriteAllBytesAsync(Path.Combine(dir, "sahara_stdout.bin"), rawOut,
                    CancellationToken.None);
            if (result.RawError is { Length: > 0 } rawErr)
                await File.WriteAllBytesAsync(Path.Combine(dir, "sahara_stderr.bin"), rawErr,
                    CancellationToken.None);
            var lines = new List<string>
            {
                $"[exit] {result.ExitCode}",
                $"[timedOut] {result.TimedOut}",
                $"[cancelled] {result.Cancelled}",
                $"[stdoutBytes] {result.RawOutput?.Length ?? 0}",
                $"[stderrBytes] {result.RawError?.Length ?? 0}"
            };
            if (!string.IsNullOrWhiteSpace(result.Combined))
            {
                lines.Add("[output]");
                lines.Add(result.Combined);
            }
            else
            {
                lines.Add("[no output] QSaharaServer produced no output before it was stopped. " +
                          "It was still waiting for the phone's Sahara hello; the phone may have rebooted " +
                          "or left EDL mode.");
            }
            await File.WriteAllTextAsync(Path.Combine(dir, "sahara_output.txt"),
                string.Join(Environment.NewLine, lines), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Trace("sahara", "Could not save raw Sahara diagnostics: " + ex.Message);
        }
    }

    private static string Tail(string text, int lines = 20)
    {
        var parts = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return string.Join(Environment.NewLine, parts.Skip(Math.Max(0, parts.Length - lines)));
    }

    private async Task<bool> TryConfigureAsync(int port, string memory, string plan, string workDir, CancellationToken ct)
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
            {
                _log.Warn("edl",
                    $"ZTE configure helper failed (exit {zte.ExitCode}); the GPT probe must prove storage access.");
                return false;
            }
            return true;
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

        var accepted = TraceAccepted(trace);
        if (accepted)
            _log.Success("edl", $"{memory} configure accepted.");
        else
            _log.Warn("edl", $"{memory} configure was not confirmed. A read-only GPT probe must verify access.");
        return accepted;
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
        if (!EdlStorage.IsSupported(memory)) return false;
        var sectorSize = EdlStorage.SectorSize(memory);
        var expectedSectors = memory.Equals(EdlStorage.Emmc, StringComparison.OrdinalIgnoreCase) ? 34 : 6;
        var probe = Path.Combine(workDir, $"probe_{memory}.bin");
        try
        {
            await ReadSectorsAsync(port, memory, 0, 0, expectedSectors, probe, workDir, ct);
            var data = await File.ReadAllBytesAsync(probe, ct);
            var validation = GptParser.ValidateCrc(data, sectorSize);
            if (validation.HeaderCrcValid && validation.EntriesValid) return true;
            var detail = "";
            try
            {
                var header = GptParser.ReadHeader(data, sectorSize, 0);
                detail = $" headerCrc=0x{header.StoredHeaderCrc:x8}/0x{header.ComputedHeaderCrc:x8}" +
                         $" entriesCrc=0x{header.StoredEntriesCrc:x8}/0x{header.ComputedEntriesCrc:x8}" +
                         $" entriesOffset={header.EntriesOffset}";
            }
            catch (Exception infoEx)
            {
                detail = " headerInfo=" + infoEx.Message;
            }
            _log.Warn("edl",
                $"{memory} probe returned bytes but not a valid GPT " +
                $"(header CRC {validation.HeaderCrcValid}, entries CRC {validation.EntriesValid})." + detail);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Trace("edl", $"Storage probe for {memory} failed: {ex.Message}");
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
        var sectorSize = EdlStorage.SectorSize(memory);
        var finalPath = Path.GetFullPath(outputFile);
        var directory = Path.GetDirectoryName(finalPath)
                        ?? throw new InvalidOperationException("EDL read output has no directory.");
        Directory.CreateDirectory(directory);
        var expectedBytes = checked((long)sectors * sectorSize);

        // Never read into the caller's path: a failed fh_loader run must not leave
        // an old file that could be mistaken for a fresh result.
        var token = Guid.NewGuid().ToString("N");
        var tempName = Path.GetFileNameWithoutExtension(finalPath) + $".tmp-{token}.bin";
        var tempPath = Path.Combine(directory, tempName);
        var xmlPath = Path.Combine(workDir, $"read_{token}.xml");
        var data = new XElement("data",
            new XElement("program",
                new XAttribute("SECTOR_SIZE_IN_BYTES", sectorSize),
                new XAttribute("filename", tempName),
                new XAttribute("physical_partition_number", lun),
                new XAttribute("label", "ZTE_READ"),
                new XAttribute("start_sector", startSector),
                new XAttribute("num_partition_sectors", sectors)));
        WriteXml(xmlPath, data);

        try
        {
            var result = await _process.RunAsync(_paths.Tool("fh_loader.exe"),
                [$@"--port=\\.\COM{port}", "--memoryname=" + memory, "--sendxml=" + xmlPath,
                 "--convertprogram2read", "--mainoutputdir=" + directory,
                 "--skip_config", "--noprompt"],
                workingDirectory: workDir, source: "edl-read", timeout: TimeSpan.FromMinutes(30),
                cancellationToken: ct);

            if (!result.Success)
                throw new InvalidOperationException(
                    $"EDL read failed (exit {result.ExitCode}" +
                    (result.TimedOut ? ", timeout" : "") + (result.Cancelled ? ", cancelled" : "") +
                    $") for {finalPath}.\n{result.Combined}");
            if (!File.Exists(tempPath))
                throw new InvalidOperationException(
                    $"EDL read reported success but produced no file for {finalPath}.\n{result.Combined}");

            var actualBytes = new FileInfo(tempPath).Length;
            if (actualBytes < expectedBytes)
                throw new InvalidOperationException(
                    $"EDL read returned {actualBytes} of {expectedBytes} bytes for {finalPath}.\n{result.Combined}");
            if (actualBytes > expectedBytes)
            {
                _log.Trace("edl",
                    $"Reading {finalPath}: loader returned {actualBytes} bytes, trimming to {expectedBytes}.");
                using var stream = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.Read);
                stream.SetLength(expectedBytes);
            }

            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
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
