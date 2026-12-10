using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

internal static class EdlDiagnosticTests
{
    private const int SectorSize = 4096;
    private const int SectorCount = 4096;

    public static async Task GptBackupContextAsync()
    {
        foreach (var (entryCount, entrySize, gap, expectedSectors) in new[]
                     { (32, 128, 3ul, 5ul), (256, 128, 0ul, 9ul), (64, 256, 1ul, 6ul) })
        {
            var disk = GptSynthetic.CreateCustom(SectorCount, SectorSize, entryCount, entrySize, gap,
                ("test_a", 20, 30), ("test_b", 40, 50));
            var primaryHeader = GptParser.ReadHeader(disk, SectorSize, 0);
            var entryBytes = checked((long)primaryHeader.EntryCount * primaryHeader.EntrySize);
            var entrySectors = (ulong)((entryBytes + SectorSize - 1) / SectorSize);
            var backupHeader = primaryHeader.AlternateLba;
            var backupEntry = backupHeader - entrySectors - gap;
            var readSectors = backupHeader + 1 - backupEntry;

            var block = new byte[checked((int)readSectors * SectorSize)];
            Buffer.BlockCopy(disk, checked((int)backupEntry * SectorSize), block, 0, block.Length);

            var info = GptParser.ReadHeader(block, SectorSize);
            TestAssert.Equal(0L, info.EntriesOffset, $"{entryCount} entries: derived backup offset");
            TestAssert.Equal((long)backupEntry, info.BufferStartLba, "derived backup start LBA");
            TestAssert.Equal(entrySectors, (ulong)info.EntrySectors, "entry sector count");
            var parsed = GptParser.ParseValidated(block, SectorSize, 0);
            TestAssert.Equal(2, parsed.Count, "backup partitions parsed from physical context");

            var explicitParsed = GptParser.ParseValidated(block, SectorSize, 0, (long)backupEntry);
            TestAssert.Equal(2, explicitParsed.Count, "backup partitions parsed with explicit start LBA");
            GptParser.ValidateBackupAgainstPrimary(primaryHeader, info, backupEntry, readSectors);

            var bad = new byte[block.Length];
            Buffer.BlockCopy(block, 0, bad, 0, block.Length);
            bad[0] ^= 0xFF;
            TestAssert.Throws<InvalidDataException>(
                () => GptParser.ParseValidated(bad, SectorSize, 0, (long)backupEntry),
                "corrupt backup entry CRC must be rejected");
        }
    }

    public static async Task DynamicBackupReadAsync()
    {
        foreach (var (entryCount, entrySize, gap, expectedSectors) in new[]
                     { (32, 128, 3ul, 5ul), (256, 128, 0ul, 9ul), (64, 256, 1ul, 6ul) })
        {
            var disk = GptSynthetic.CreateCustom(SectorCount, SectorSize, entryCount, entrySize, gap,
                ("test_a", 20, 30), ("test_b", 40, 50));
            using var env = new TestEnvironment(disk);
            env.Process.GptLun = 0;
            var session = env.NewSession();
            var tables = await env.Operations.ReadPartitionMapAsync(session, CancellationToken.None);
            TestAssert.Equal(1, tables.Count, "one readable LUN");
            var table = tables[0];
            var info = GptParser.ReadHeader(disk, SectorSize, 0);
            var entrySectors = (ulong)((info.EntryBytes + SectorSize - 1) / SectorSize);
            var expectedEntry = info.AlternateLba - entrySectors - gap;
            TestAssert.Equal(expectedEntry, table.BackupGptStart, "backup read start LBA");
            TestAssert.Equal(expectedSectors, table.BackupGptSectors, "backup read sector count");
            TestAssert.True(!string.IsNullOrEmpty(table.BackupGptFile), "backup file recorded");
            var backupPath = table.BackupGptFile!;
            TestAssert.Equal(checked((long)expectedSectors * SectorSize), new FileInfo(backupPath).Length,
                "backup file size");
            var backup = await File.ReadAllBytesAsync(backupPath);
            var backupInfo = GptParser.ReadHeader(backup, SectorSize, (long)table.BackupGptStart);
            TestAssert.Equal(0L, backupInfo.EntriesOffset, "backup entries at buffer start");
            TestAssert.True(backupInfo.EntriesValid, "backup entries CRC after dynamic read");
            GptParser.ValidateBackupAgainstPrimary(info, backupInfo, table.BackupGptStart,
                table.BackupGptSectors);
        }
    }

    public static async Task Gpt512EmmcAsync()
    {
        var disk = GptSynthetic.CreateCustom(512, 512, 128, 128, 0, ("test_a", 40, 60));
        using var env = new TestEnvironment(disk);
        env.Process.GptLun = 0;
        var work = Path.Combine(env.Root, "work-emmc");
        Directory.CreateDirectory(work);
        var session = new EdlSession(41, EdlStorage.Emmc, work, "programmer.elf");
        var tables = await env.Operations.ReadPartitionMapAsync(session, CancellationToken.None);
        TestAssert.Equal(1, tables.Count, "eMMC one readable LUN");
        var table = tables[0];
        TestAssert.Equal(33ul, table.BackupGptSectors, "eMMC 128x128 backup block is 33 sectors");
        TestAssert.Equal(1, table.Partitions.Count, "eMMC partition parsed");
        TestAssert.Equal(512, table.Partitions[0].SectorSize, "eMMC sector size");
        TestAssert.Equal(40ul, table.Partitions[0].StartSector, "eMMC start sector");
        var backup = await File.ReadAllBytesAsync(table.BackupGptFile!);
        TestAssert.Equal(33L * 512, backup.LongLength, "eMMC backup file size");
        var primary = GptParser.ReadHeader(disk, 512, 0);
        var backupInfo = GptParser.ReadHeader(backup, 512, (long)table.BackupGptStart);
        GptParser.ValidateBackupAgainstPrimary(primary, backupInfo, table.BackupGptStart,
            table.BackupGptSectors);
    }

    public static Task GptValidationFailuresAsync()
    {
        var disk = GptSynthetic.CreateCustom(SectorCount, SectorSize, 32, 128, 3,
            ("test_a", 20, 30), ("test_b", 40, 50));
        var primary = GptParser.ReadHeader(disk, SectorSize, 0);
        var entrySectors = (ulong)primary.EntrySectors;
        var backupStart = primary.AlternateLba - entrySectors - 3;
        var readSectors = primary.AlternateLba + 1 - backupStart;
        var block = new byte[checked((int)readSectors * SectorSize)];
        Buffer.BlockCopy(disk, checked((int)backupStart * SectorSize), block, 0, block.Length);
        var info = GptParser.ReadHeader(block, SectorSize, (long)backupStart);
        var headerOffset = checked((int)info.HeaderOffset);
        GptParser.ValidateBackupAgainstPrimary(primary, info, backupStart, readSectors);

        var badHeader = (byte[])block.Clone();
        badHeader[headerOffset + 20] ^= 0x40;
        var badHeaderInfo = GptParser.ReadHeader(badHeader, SectorSize, (long)backupStart);
        TestAssert.False(badHeaderInfo.HeaderCrcValid, "corrupt header CRC is detected");
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, badHeaderInfo, backupStart, readSectors),
            "corrupt backup header CRC is rejected");

        var wrongCurrent = MutateUInt64(block, headerOffset + 24, primary.AlternateLba - 1);
        var wrongCurrentInfo = GptParser.ReadHeader(wrongCurrent, SectorSize, (long)backupStart);
        TestAssert.True(wrongCurrentInfo.HeaderCrcValid, "mutated CurrentLBA has a valid recomputed CRC");
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, wrongCurrentInfo, backupStart, readSectors),
            "backup CurrentLBA must match primary AlternateLBA");

        var wrongAlternate = MutateUInt64(block, headerOffset + 32, 2);
        var wrongAlternateInfo = GptParser.ReadHeader(wrongAlternate, SectorSize, (long)backupStart);
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, wrongAlternateInfo, backupStart, readSectors),
            "backup AlternateLBA must point to primary CurrentLBA");

        var wrongGuid = MutateGuid(block, headerOffset + 56);
        var wrongGuidInfo = GptParser.ReadHeader(wrongGuid, SectorSize, (long)backupStart);
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, wrongGuidInfo, backupStart, readSectors),
            "disk GUID mismatch is rejected");

        var wrongUsable = MutateUInt64(block, headerOffset + 48, primary.LastUsableLba - 1);
        var wrongUsableInfo = GptParser.ReadHeader(wrongUsable, SectorSize, (long)backupStart);
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, wrongUsableInfo, backupStart, readSectors),
            "usable LBA mismatch is rejected");

        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ValidateBackupAgainstPrimary(primary, info, backupStart + 1, readSectors),
            "read range that excludes the entry array is rejected");
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ParseValidated(block, SectorSize, 0, (long)backupStart + 1),
            "wrong buffer start cannot resolve entries");
        var truncated = block[..^SectorSize];
        TestAssert.Throws<InvalidDataException>(
            () => GptParser.ReadHeader(truncated, SectorSize, (long)backupStart),
            "short backup read is rejected");
        var extended = new byte[block.Length + SectorSize];
        Buffer.BlockCopy(block, 0, extended, 0, block.Length);
        var extendedInfo = GptParser.ReadHeader(extended, SectorSize, (long)backupStart);
        TestAssert.True(extendedInfo.EntriesValid, "a complete backup with trailing bytes stays valid");
        GptParser.ValidateBackupAgainstPrimary(primary, extendedInfo, backupStart,
            (ulong)(extended.Length / SectorSize));
        return Task.CompletedTask;
    }

    private static byte[] MutateUInt64(byte[] source, int offset, ulong value)
    {
        var copy = (byte[])source.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(offset, 8), value);
        GptSynthetic.RecomputeHeaderCrc(copy, HeaderOffsetOf(copy, offset));
        return copy;
    }

    private static byte[] MutateGuid(byte[] source, int offset)
    {
        var copy = (byte[])source.Clone();
        copy[offset] ^= 0x5A;
        GptSynthetic.RecomputeHeaderCrc(copy, HeaderOffsetOf(copy, offset));
        return copy;
    }

    private static int HeaderOffsetOf(byte[] data, int fieldOffset)
    {
        // The synthetic backup header starts at the last 4096-byte sector of the block.
        for (var offset = 0; offset <= data.Length - 8; offset += 512)
            if (data.AsSpan(offset, 8).SequenceEqual("EFI PART"u8))
                return offset;
        throw new InvalidDataException("Test header not found at " + fieldOffset);
    }

    public static Task DiagnosticPackageAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zte-diagnostics-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var session = Path.Combine(work, "edl-NX769J-20261210-143605-c4b6c16a24bd484b9722b1bbb80cbcde");
        var logs = Path.Combine(root, "logs");
        var tools = Path.Combine(root, "payload", "tools");
        Directory.CreateDirectory(session);
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(tools);
        try
        {
            var disk = GptSynthetic.CreateCustom(256, SectorSize, 32, 128, 3, ("test_a", 20, 30));
            File.WriteAllBytes(Path.Combine(session, "gpt_main0.bin"), disk);
            var primary = GptParser.ReadHeader(disk, SectorSize, 0);
            var entrySectors = (int)primary.EntrySectors;
            var backupStart = primary.AlternateLba - (ulong)entrySectors - 3;
            var backup = new byte[(int)(primary.AlternateLba - backupStart + 1) * SectorSize];
            Buffer.BlockCopy(disk, (int)backupStart * SectorSize, backup, 0, backup.Length);
            File.WriteAllBytes(Path.Combine(session, "gpt_backup0.bin"), backup);
            File.WriteAllBytes(Path.Combine(session, "userdata.img"), new byte[64]);
            var traceText = Encoding.UTF8.GetBytes("user=" + Environment.UserName +
                "\nstorage=UFS\nsectorSize=4096\nlun=0\nreadStartLba=" + backupStart +
                "\nreadSectorCount=" + (backup.Length / SectorSize) + "\n");
            var legacyTrace = Encoding.GetEncoding(866).GetBytes("legacy=" + Environment.UserName + "\n");
            File.WriteAllBytes(Path.Combine(session, "port_trace.txt"),
                traceText.Concat(legacyTrace).ToArray());
            File.WriteAllText(Path.Combine(session, "session.json"),
                "{\"product\":\"NX769J\",\"model\":\"RedMagic 9 Pro\",\"comPort\":41,\"storage\":\"UFS\",\"sectorSize\":4096,\"programmerFile\":\"devprg.mbn\",\"programmerSha256\":\"abc\"}");
            File.WriteAllText(Path.Combine(logs, "app.log"), "diagnostic log line");
            File.WriteAllBytes(Path.Combine(tools, "QSaharaServer.exe"), new byte[] { 1, 2, 3 });

            var preview = EdlDiagnosticPackage.Preview(work);
            TestAssert.Equal("edl-NX769J-20261210-143605-c4b6c16a24bd484b9722b1bbb80cbcde",
                Path.GetFileName(preview.SessionDirectory), "newest session selected");
            TestAssert.True(preview.Files.Any(file => file.Name == "gpt_main0.bin"), "GPT file previewed");
            TestAssert.True(preview.Files.All(file => file.Name != "userdata.img"), "partition image excluded");
            TestAssert.True(preview.Warning.Contains("GPT metadata", StringComparison.Ordinal), "warning shown");

            var zipPath = Path.Combine(root, "diagnostics.zip");
            EdlDiagnosticPackage.Create(work, logs, zipPath, Path.Combine(root, "payload"), "2.0.3-test");
            using (var zip = ZipFile.OpenRead(zipPath))
            {
            var names = zip.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            TestAssert.True(names.Contains("session/gpt_main0.bin"), "main GPT archived");
            TestAssert.True(names.Contains("session/gpt_backup0.bin"), "backup GPT archived");
            TestAssert.True(names.Contains("session/port_trace.txt"), "trace archived");
            TestAssert.True(names.Contains("logs/app.log"), "log archived");
            TestAssert.True(!names.Contains("session/userdata.img"), "userdata excluded");
            TestAssert.True(!names.Contains("session/gpt_main0.bin.tmp"), "no temporary file");
            var traceEntry = zip.GetEntry("session/port_trace.txt")!;
            using (var traceReader = new StreamReader(traceEntry.Open()))
                TestAssert.False(traceReader.ReadToEnd().Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase),
                    "UTF-8 user name is masked in trace");
            using (var traceStream = traceEntry.Open())
            using (var memory = new MemoryStream())
            {
                traceStream.CopyTo(memory);
                var traceBytes = memory.ToArray();
                TestAssert.False(Encoding.GetEncoding(866).GetString(traceBytes)
                        .Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase),
                    "OEM-encoded user name is masked in trace");
            }

            using var reader = new StreamReader(zip.GetEntry("session-metadata.json")!.Open());
            using var json = JsonDocument.Parse(reader.ReadToEnd());
            TestAssert.Equal("NX769J", json.RootElement.GetProperty("session").GetProperty("product").GetString(),
                "product recorded");
            TestAssert.Equal(4096, json.RootElement.GetProperty("session").GetProperty("sectorSize").GetInt32(),
                "sector size recorded");
            var gpt = json.RootElement.GetProperty("gpt").EnumerateArray().ToList();
            TestAssert.True(gpt.Count >= 2, "GPT metadata records both copies");
            TestAssert.True(gpt.All(item => item.GetProperty("headerCrcValid").GetBoolean()), "header CRCs valid");
            TestAssert.True(json.RootElement.GetProperty("tools").EnumerateArray()
                .Any(item => item.GetProperty("name").GetString() == "QSaharaServer.exe"), "tool hash recorded");
            var files = json.RootElement.GetProperty("files").EnumerateArray().ToList();
            TestAssert.True(files.All(item => item.GetProperty("sha256").GetString()!.Length == 64),
                "every archived file has a SHA-256");
            TestAssert.True(files.Count(item => item.GetProperty("name").GetString() == "session/gpt_main0.bin") == 1,
                "main GPT manifest entry");
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    public static async Task SaharaHandoffProbeAsync()
    {
        var raw = Encoding.ASCII.GetBytes(
            "[portstatus]firehose\nFIREHOSE MODE DETECTED\nEVENT FIREHOSE\nERROR: Sahara protocol error\n");
        using var env = new TestEnvironment(
            GptSynthetic.CreateCustom(SectorCount, SectorSize, 32, 128, 3,
                ("test_a", 20, 30), ("test_b", 40, 50)));
        env.Process.GptLun = 0;
        env.Process.SaharaResult = new ProcessResult(1,
            NativeText.Decode(raw, 1251), "Sahara protocol error", false, false, raw, []);

        var programmer = Path.Combine(env.Root, "programmer.elf");
        await File.WriteAllBytesAsync(programmer, [0x13, 0x00, 0x00, 0x00]);
        var work = Path.Combine(env.Root, "work-sahara");
        var memory = await env.Edl.PrepareAsync(41, programmer, EdlStorage.Ufs, "zte", work,
            CancellationToken.None);
        TestAssert.Equal(EdlStorage.Ufs, memory, "Sahara exit 1 with marker verified by GPT probe");
        TestAssert.True(File.Exists(Path.Combine(work, "sahara_stdout.bin")),
            "raw Sahara stdout was preserved");
        var saved = await File.ReadAllBytesAsync(Path.Combine(work, "sahara_stdout.bin"));
        TestAssert.True(NativeText.ContainsAsciiMarker(saved, "[portstatus]firehose"),
            "marker found in saved raw bytes");
        TestAssert.Equal(0, env.Process.Writes.Count, "verification does not write partitions");

        env.Process.SaharaResult = new ProcessResult(0,
            "[portstatus]firehose\nFIREHOSE MODE DETECTED\n", "", false, false);
        var cleanWork = Path.Combine(env.Root, "work-sahara-exit0");
        var cleanMemory = await env.Edl.PrepareAsync(41, programmer, EdlStorage.Ufs, "zte", cleanWork,
            CancellationToken.None);
        TestAssert.Equal(EdlStorage.Ufs, cleanMemory, "exit 0 with marker still requires a valid GPT probe");
        TestAssert.True(env.Log.Entries.Any(entry => entry.Message.Contains("EDL session verified: true", StringComparison.Ordinal)),
            "explicit verification stage is logged");

        env.Process.SaharaResult = new ProcessResult(-1,
            "[portstatus]firehose\n", "timeout", true, false, raw, []);
        var timeoutMessage = "";
        try
        {
            await env.Edl.PrepareAsync(41, programmer, EdlStorage.Ufs, "zte",
                Path.Combine(env.Root, "work-sahara-timeout"), CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            timeoutMessage = ex.Message;
        }
        TestAssert.True(timeoutMessage.Contains("timed out", StringComparison.OrdinalIgnoreCase),
            "Sahara timeout is not converted into a handoff");

        using var badEnv = new TestEnvironment([]);
        badEnv.Process.GptLun = 0;
        badEnv.Process.SaharaResult = new ProcessResult(1,
            NativeText.Decode(raw, 1251), "Sahara protocol error", false, false, raw, []);
        var badProgrammer = Path.Combine(badEnv.Root, "programmer.elf");
        await File.WriteAllBytesAsync(badProgrammer, [0x13]);
        var badWork = Path.Combine(badEnv.Root, "work-sahara-bad");
        var message = "";
        try
        {
            await badEnv.Edl.PrepareAsync(41, badProgrammer, EdlStorage.Ufs, "zte", badWork,
                CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            message = ex.Message;
        }
        TestAssert.True(message.Contains("storage probe failed", StringComparison.OrdinalIgnoreCase),
            "probe failure must be the actionable error");
        TestAssert.True(message.Contains("Sahara exit 1", StringComparison.OrdinalIgnoreCase),
            "probe failure must include the Sahara exit code");
        TestAssert.False(message.Contains("programmer upload failed", StringComparison.OrdinalIgnoreCase),
            "a handoff marker must not be reported as a failed upload before probing");

        env.Process.SaharaResult = new ProcessResult(1, "unrelated output", "Sahara error", false, false);
        var noMarkerMessage = "";
        try
        {
            await env.Edl.SendProgrammerAsync(41, programmer, CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            noMarkerMessage = ex.Message;
        }
        TestAssert.True(noMarkerMessage.Contains("programmer upload failed", StringComparison.OrdinalIgnoreCase),
            "exit 1 without the Firehose marker remains a failure");
    }

    public static async Task SaharaCancellationDiagnosticsAsync()
    {
        using var env = new TestEnvironment([]);
        var programmer = Path.Combine(env.Root, "programmer.elf");
        await File.WriteAllBytesAsync(programmer, [0x13, 0x00, 0x00, 0x00]);
        env.Process.SaharaResult = new ProcessResult(-1, "", "", false, true, [], []);
        var work = Path.Combine(env.Root, "work-sahara-cancelled");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await env.Edl.SendProgrammerAsync(41, programmer, cts.Token, work);
        }
        catch (OperationCanceledException)
        {
        }

        var outputPath = Path.Combine(work, "sahara_output.txt");
        TestAssert.True(File.Exists(outputPath), "diagnostics are saved even when the token is cancelled");
        var text = await File.ReadAllTextAsync(outputPath);
        TestAssert.True(text.Contains("[cancelled] True", StringComparison.Ordinal), "cancel flag recorded");
        TestAssert.True(text.Contains("[timedOut] False", StringComparison.Ordinal), "timeout flag recorded");
        TestAssert.True(text.Contains("[no output]", StringComparison.Ordinal), "empty output explained");
    }

    public static async Task ProcessTimeoutOutputAsync()
    {
        var log = new LogService();
        var runner = new ProcessRunner(log);
        var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        var result = await runner.RunAsync(cmd,
            ["/d", "/c", "echo before-timeout & ping -n 6 127.0.0.1 >nul"],
            timeout: TimeSpan.FromMilliseconds(800));
        TestAssert.True(result.TimedOut, "process timeout flagged");
        TestAssert.False(result.Cancelled, "timeout is not user cancellation");
        TestAssert.True(result.RawOutput is { Length: > 0 }, "raw output survives timeout");
        TestAssert.True(NativeText.Decode(result.RawOutput!).Contains("before-timeout", StringComparison.OrdinalIgnoreCase),
            "partial output is drained after kill");
    }

    public static async Task UnicodeProcessAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zte-unicode-" + Guid.NewGuid().ToString("N"),
            "кириллица");
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "данные.txt");
            await File.WriteAllTextAsync(file, "Привет, Unicode!", new UTF8Encoding(false));
            var log = new LogService();
            var runner = new ProcessRunner(log);
            var cmd = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var result = await runner.RunAsync(cmd, ["/d", "/c", "type", file],
                workingDirectory: root, timeout: TimeSpan.FromSeconds(20));
            TestAssert.Equal(0, result.ExitCode, "cmd type exit code with Cyrillic path");
            TestAssert.True(result.Output.Contains("Привет, Unicode!", StringComparison.Ordinal),
                "Unicode path and UTF-8 output preserved");
            TestAssert.True(result.RawOutput is { Length: > 0 }, "raw stdout is available");

            var cp1251 = new byte[] { 0xCE, 0xF8, 0xE8, 0xE1, 0xEA, 0xE0 };
            var cp1251Path = new byte[]
            {
                0xCF, 0xEE, 0xEB, 0xFC, 0xE7, 0xEE, 0xE2, 0xE0, 0xF2, 0xE5, 0xEB, 0xFC
            };
            TestAssert.Equal("\u041F\u043E\u043B\u044C\u0437\u043E\u0432\u0430\u0442\u0435\u043B\u044C",
                NativeText.Decode(cp1251Path), "ANSI/Cyrillic path is auto-detected");
            var gbk = new byte[] { 0xB6, 0xFE, 0xB4, 0xCE, 0xBF, 0xAA, 0xB7, 0xA2 };
            TestAssert.Equal("\u4E8C\u6B21\u5F00\u53D1", NativeText.Decode(gbk),
                "GBK tool output is auto-detected");
            var cp866 = new byte[]
            {
                0x8F, 0xAE, 0xAB, 0xEC, 0xA7, 0xAE, 0xA2, 0xA0, 0xE2, 0xA5, 0xAB, 0xEC
            };
            TestAssert.Equal("\u041F\u043E\u043B\u044C\u0437\u043E\u0432\u0430\u0442\u0435\u043B\u044C",
                NativeText.Decode(cp866), "OEM Cyrillic path is auto-detected");
            var mixed = new byte[]
            {
                0xD4, 0xCB, 0xD0, 0xD0, 0xC4, 0xBF, 0xC2, 0xBC,
                0x3A, 0x20, 0x43, 0x3A, 0x5C, 0x55, 0x73, 0x65, 0x72, 0x73, 0x5C,
                0xCF, 0xEE, 0xEB, 0xFC, 0xE7, 0xEE, 0xE2, 0xE0, 0xF2, 0xE5, 0xEB, 0xFC,
                0x5C, 0x41, 0x70, 0x70, 0x44, 0x61, 0x74, 0x61
            };
            TestAssert.Equal(
                "\u8FD0\u884C\u76EE\u5F55: C:\\Users\\\u041F\u043E\u043B\u044C\u0437\u043E\u0432\u0430\u0442\u0435\u043B\u044C\\AppData",
                NativeText.Decode(mixed), "mixed GBK and ANSI path is split correctly");
            TestAssert.Equal("Ошибка", NativeText.Decode(cp1251, 1251),
                "ANSI/Cyrillic fallback decoding");
            var legacy = new ProcessResult(1, "mangled", "", false, false,
                Encoding.ASCII.GetBytes("ERROR: [portstatus]firehose\n"), []);
            TestAssert.True(legacy.ContainsAsciiMarker("FIREHOSE"),
                "ASCII marker is found in raw legacy bytes");
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(root)!, true); } catch { }
        }
    }
}
