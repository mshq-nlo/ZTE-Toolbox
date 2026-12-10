using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("XML plan selects rawprogram only and rejects patch XML", XmlPlanAsync),
            ("Synthetic GPT: alternate LBA, CRC and vbmeta_a removal", GptAsync),
            ("GPT backup uses physical LBA context, not file offset", EdlDiagnosticTests.GptBackupContextAsync),
            ("EDL backup read range is derived from the backup header", EdlDiagnosticTests.DynamicBackupReadAsync),
            ("eMMC 512-byte GPT backup uses 128x128 geometry", EdlDiagnosticTests.Gpt512EmmcAsync),
            ("Backup GPT rejects CRC, LBA, GUID and range mismatches", EdlDiagnosticTests.GptValidationFailuresAsync),
            ("Sahara exit 1 with Firehose marker requires a GPT probe", EdlDiagnosticTests.SaharaHandoffProbeAsync),
            ("Sahara cancellation diagnostics are saved", EdlDiagnosticTests.SaharaCancellationDiagnosticsAsync),
            ("Process runner preserves Unicode paths and legacy output", EdlDiagnosticTests.UnicodeProcessAsync),
            ("Process runner drains output after timeout", EdlDiagnosticTests.ProcessTimeoutOutputAsync),
            ("EDL diagnostic package contains only safe artifacts", EdlDiagnosticTests.DiagnosticPackageAsync),
            ("flashabl unlock on NX769J slot b with fake EDL", UnlockFlashablAsync),
            ("Failed frp write leaves manifest and pending marker", FailedUnlockAsync),
            ("Cancellation after the first unlock write still restores", CancelledUnlockRecoveryAsync),
            ("Boot/recovery images must have an Android header", BootImageHeaderAsync),
            ("Full backup tamper is rejected before any write", FullBackupTamperAsync),
            ("Full backup path traversal is rejected", FullBackupTraversalAsync),
            ("Full backup restores through the manifest preflight", FullRestoreAsync),
            ("AVB restore is bound to the boot partition GPT LUN", AvbRestoreBindingAsync),
            ("Flash plan rejects overlaps and hashes images", FlashPlanValidationAsync),
            ("Slot switch is refused on a single-slot model", SlotSwitchSingleSlotAsync),
            ("Slot switch rolls back all GPT copies on a write failure", SlotSwitchRollbackAsync),
            ("Pending restore marker distinguishes missing, valid and corrupt", PendingMarkerStateAsync),
            ("Model database exposes the 1.3.1 models and PQ83A01 alias", ModelDatabaseAsync),
            ("Variant table parses and patches ztecfg at offset 4320", VariantFlagAsync),
            ("Sparse parser validates chunks and rejects trailing bytes", SparseImageAsync),
            ("Variant flag treats zero and truncated data as unproven", VariantEmptyAsync),
            ("QCN backup identity gates restore", QcnIdentityAsync),
            ("QCN restore journal blocks on interrupted writes", QcnOperationJournalAsync),
            ("QCN cancellation leaves a recoverable journal", QcnCancellationLeavesRecoveryAsync),
            ("Safety policy classifies GPT labels", SafetyIdentityJournalTests.PolicyClassificationAsync),
            ("Device identity is stable and physically bound", SafetyIdentityJournalTests.DeviceIdentityStabilityAsync),
            ("Generic serials and conflicting containers are rejected", SafetyIdentityJournalTests.SerialAndContainerAmbiguityAsync),
            ("Destructive operation journal lifecycle", SafetyIdentityJournalTests.DestructiveJournalLifecycleAsync),
            ("Latest backup requires the same physical device", SafetyIdentityJournalTests.FindLatestBackupRequiresSameDeviceAsync),
            ("Image analysis classifies and ranks candidates", ImageAnalyzerTests.ClassificationAndCandidatesAsync),
            ("Image analysis handles magiskboot failures", ImageAnalyzerTests.MagiskbootVendorBootAndFailureAsync),
            ("Image analysis rejects payload packages and cancellation", ImageAnalyzerTests.PayloadAndCancellationAsync),
            ("Image analysis invalidates its fingerprint and bounded cache", ImageAnalyzerTests.FingerprintInvalidationAndEvictionAsync),
            ("Image analysis keeps size-only/LZ4 suggestions safe", ImageAnalyzerTests.SizeOnlyAndLz4SafetyAsync),
            ("Device UI: reboot gating P1-1", DeviceUiTests.RebootGatingAsync),
            ("Device UI: direct unlock wording P1-2", DeviceUiTests.DirectUnlockWordingAsync),
            ("Device UI: EDL to fastboot reconfirmation P1-4", DeviceUiTests.CrossModeConfirmationAsync),
            ("Device UI: bootloader lock refusals", DeviceUiTests.LockRefusalsAsync),
            ("Embedded payload manifest generation", EmbeddedPayloadTests.ManifestGenerationAsync),
            ("Embedded payload extraction and stale marker", EmbeddedPayloadTests.ExtractionAndStaleMarkerAsync),
            ("Embedded payload traversal rejected", EmbeddedPayloadTests.TraversalRejectedAsync),
            ("Embedded payload wrong hash/size rejected", EmbeddedPayloadTests.WrongHashOrSizeRejectedAsync),
            ("Unobserved task exception logged", EmbeddedPayloadTests.UnobservedExceptionLoggingAsync),
            ("PnP COM mapping is device-bound", PnpSparseTests.PnpPortMappingAsync),
            ("Sparse CRC is verified across all blocks", PnpSparseTests.SparseCrcVerificationAsync),
            ("Sparse expanded-size limit and cancellation", PnpSparseTests.SparseLimitsAndCancellationAsync),
            ("BackupGPT UFS symbolic offset", FlashGptTests.BackupGptUfsSymbolicOffsetAsync),
            ("BackupGPT eMMC symbolic offset", FlashGptTests.BackupGptEmmcSymbolicOffsetAsync),
            ("BackupGPT table geometry", FlashGptTests.BackupGptTableGeometryAsync),
            ("GPT image exact sizes", FlashGptTests.GptImageSizesAsync),
            ("GPT image CRC validation", FlashGptTests.GptImageCrcAsync),
            ("Primary and backup GPT mismatch", FlashGptTests.GptPrimaryBackupMismatchAsync),
            ("Full flash journal uses actual XML ranges", FlashGptTests.FullFlashJournalUsesXmlRangesAsync),
            ("XML programs must match the GPT", FlashGptTests.XmlProgramMustMatchGptAsync),
            ("Multiple XML files journal every program", FlashGptTests.MultipleXmlAndEraseAsync),
            ("Firmware symlink escape is rejected", FlashGptTests.FirmwareSymlinkEscapeAsync),
            ("Full backup preflight accepts a verified backup", RecoveryAndBackupTests.FullFlashPreflightAcceptsVerifiedBackupAsync),
            ("Full flash rejects a different physical device", RecoveryAndBackupTests.FullFlashRejectsDifferentDeviceIdentityAsync),
            ("Full flash rejects an old backup format", RecoveryAndBackupTests.FullFlashRejectsOldBackupFormatAsync),
            ("Full backup preflight rejects a missing image", RecoveryAndBackupTests.FullFlashRejectsMissingImageBeforeWriteAsync),
            ("Full backup preflight rejects a tampered image", RecoveryAndBackupTests.FullFlashRejectsTamperedImageBeforeWriteAsync),
            ("Full backup preflight rejects a wrong-size image", RecoveryAndBackupTests.FullFlashRejectsWrongSizeImageBeforeWriteAsync),
            ("Full backup preflight rejects a tampered XML", RecoveryAndBackupTests.FullFlashRejectsTamperedXmlBeforeWriteAsync),
            ("Full backup preflight rejects a tampered backup GPT", RecoveryAndBackupTests.FullFlashRejectsTamperedBackupGptBeforeWriteAsync),
            ("Full backup preflight rejects duplicate partitions", RecoveryAndBackupTests.FullFlashRejectsDuplicatePartitionEntryBeforeWriteAsync),
            ("Full backup preflight rejects an unaccounted live partition", RecoveryAndBackupTests.FullFlashRejectsUnaccountedLivePartitionBeforeWriteAsync),
            ("Full backup preflight rejects traversal paths", RecoveryAndBackupTests.FullFlashRejectsTraversalPathBeforeWriteAsync),
            ("Full backup preflight rejects reparse points", RecoveryAndBackupTests.FullFlashRejectsReparsePointBeforeWriteAsync),
            ("Partition journal blocks writes and recovers", RecoveryAndBackupTests.PartitionJournalBlocksAndRecoversAsync),
            ("Partition journal rejects a tampered backup", RecoveryAndBackupTests.PartitionJournalRejectsTamperedBackupAsync),
            ("Partition journal corrupt state blocks writes", RecoveryAndBackupTests.PartitionJournalCorruptStateBlocksWritesAsync),
            ("Partition journal state transitions", RecoveryAndBackupTests.PartitionJournalStateTransitionsAsync),
            ("Full restore journal resumes after a failed write", RecoveryAndBackupTests.FullRestoreJournalResumesAsync),
            ("Full restore recovers a torn GPT transaction", RecoveryAndBackupTests.FullRestoreRecoversTornGptAsync),
            ("Full flash rollback restores the verified backup", RecoveryAndBackupTests.FullFlashRollbackRestoresVerifiedBackupAsync),
            ("Full restore cancellation after a write requires recovery", RecoveryAndBackupTests.FullRestoreCancellationLeavesRecoveryAsync),
            ("Full restore resume rejects a different device", RecoveryAndBackupTests.FullRestoreResumeRejectsDifferentIdentityAsync),
            ("Manual partition write preserves the tail and backs up", ManualPartitionTests.PartialWritePreservesTailAndBacksUpAsync),
            ("Manual partition write enforces exact sector boundaries", ManualPartitionTests.SectorBoundaryWritesAreExactAsync),
            ("Manual partition write expands a sparse image", ManualPartitionTests.SparseImageIsExpandedBeforeWriteAsync),
            ("Manual partition write requires the exact slot name", ManualPartitionTests.ExactSlotNameIsRequiredAsync),
            ("Manual partition write rejects unsafe images", ManualPartitionTests.UnsafeImagesAreRejectedBeforeWriteAsync),
            ("Manual partition and EDL confirmation localization", DeviceUiTests.ManualPartitionLocalizationAsync)
        };

        var failures = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine("PASS  " + name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL  " + name);
                Console.WriteLine("      " + ex.GetType().Name + ": " + ex.Message);
                if (ex.InnerException is not null)
                    Console.WriteLine("      inner: " + ex.InnerException.Message);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed.");
        return failures == 0 ? 0 : 1;
    }

    private static async Task XmlPlanAsync()
    {
        var root = NewTempFolder();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                File.WriteAllText(Path.Combine(root, $"raw{i}.bin"), new string('Z', 16));
                File.WriteAllText(Path.Combine(root, $"rawprogram{i}.xml"),
                    new XDocument(new XElement("data",
                        new XElement("program",
                            new XAttribute("SECTOR_SIZE_IN_BYTES", 4096),
                            new XAttribute("filename", $"raw{i}.bin"),
                            new XAttribute("label", $"raw{i}"),
                            new XAttribute("physical_partition_number", i),
                            new XAttribute("start_sector", 0),
                            new XAttribute("num_partition_sectors", 16)))).ToString());
                File.WriteAllText(Path.Combine(root, $"patch{i}.xml"),
                    new XDocument(new XElement("patches")).ToString());
            }

            foreach (var ignored in new[]
                     {
                         "rawprogram_BLANK_GPT.xml", "rawprogram_unsparse0.xml",
                         "rawprogram_WIPE_PARTITIONS.xml", "patch_bad.xml"
                     })
            {
                File.WriteAllText(Path.Combine(root, ignored),
                    new XDocument(new XElement("data")).ToString());
            }

            await TestAssert.ThrowsAsync<InvalidOperationException>(
                () => Task.FromResult(FlashXmlPlanner.Build(root, EdlStorage.Ufs, requireAllLuns: true)),
                "patch XML is rejected");
            for (var i = 0; i < 6; i++) File.Delete(Path.Combine(root, $"patch{i}.xml"));

            var plan = FlashXmlPlanner.Build(root, EdlStorage.Ufs, requireAllLuns: true);
            TestAssert.Equal(6, plan.Files.Count, "selected XML count");
            var expected = string.Join(",", Enumerable.Range(0, 6).Select(i => $"rawprogram{i}.xml"));
            TestAssert.Equal(expected, plan.SendXmlArgument, "sendxml order");
            TestAssert.Equal(expected,
                string.Join(",", plan.Files.Select(f => Path.GetFileName(f.Path))),
                "selected file order");

            foreach (var name in new[]
                     {
                         "rawprogram_BLANK_GPT.xml", "rawprogram_unsparse0.xml",
                         "rawprogram_WIPE_PARTITIONS.xml", "patch_bad.xml"
                     })
                TestAssert.True(plan.Ignored.Contains(name), "ignored list contains " + name);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task GptAsync()
    {
        var gpt = GptSynthetic.CreateDefault();
        TestAssert.Equal(GptSynthetic.BackupHeaderLba,
            GptParser.ReadAlternateLba(gpt, GptSynthetic.SectorSize), "AlternateLBA");
        var validation = GptParser.ValidateCrc(gpt, GptSynthetic.SectorSize);
        TestAssert.True(validation.HeaderCrcValid, "primary header CRC");
        TestAssert.True(validation.EntriesValid, "primary entries CRC");

        var parsed = GptParser.Parse(gpt, GptSynthetic.SectorSize).Select(p => p.Name).ToList();
        foreach (var name in new[] { "abl_b", "frp", "misc", "vbmeta_a", "pvmfw_b" })
            TestAssert.True(parsed.Contains(name), "parsed GPT contains " + name);

        var badEntries = (byte[])gpt.Clone();
        badEntries[2 * GptSynthetic.SectorSize + 56] ^= 0xFF;
        var badEntryValidation = GptParser.ValidateCrc(badEntries, GptSynthetic.SectorSize);
        TestAssert.False(badEntryValidation.EntriesValid, "corrupted entries CRC is rejected");

        var badHeader = (byte[])gpt.Clone();
        badHeader[GptSynthetic.SectorSize + 56] ^= 0xFF;
        var badHeaderValidation = GptParser.ValidateCrc(badHeader, GptSynthetic.SectorSize);
        TestAssert.False(badHeaderValidation.HeaderCrcValid, "corrupted header CRC is rejected");

        var headerOnly = gpt.AsSpan(GptSynthetic.SectorSize).ToArray();
        TestAssert.Equal(0, GptParser.FindHeaderOffset(headerOnly, GptSynthetic.SectorSize),
            "header offset when the buffer starts at the header");

        var root = NewTempFolder();
        try
        {
            var original = Path.Combine(root, "gpt_original.bin");
            var modified = Path.Combine(root, "gpt_modified.bin");
            File.WriteAllBytes(original, gpt);
            File.Copy(original, modified);

            using var env = new TestEnvironment(gpt);
            await env.Gpt.RemovePartitionAsync(modified, "vbmeta_a");

            var modifiedNames = GptParser.Parse(File.ReadAllBytes(modified), GptSynthetic.SectorSize)
                .Select(p => p.Name).ToList();
            TestAssert.False(modifiedNames.Contains("vbmeta_a"), "vbmeta_a removed from GPT");
            TestAssert.True(modifiedNames.Contains("abl_b"), "abl_b survived GPT edit");
            TestAssert.True(modifiedNames.Contains("pvmfw_b"), "pvmfw_b survived GPT edit");
            var modifiedValidation = GptParser.ValidateCrc(
                File.ReadAllBytes(modified), GptSynthetic.SectorSize);
            TestAssert.True(modifiedValidation.HeaderCrcValid, "modified header CRC");
            TestAssert.True(modifiedValidation.EntriesValid, "modified entries CRC");

            ToolboxOperations.ValidateModifiedGpt(original, modified, GptSynthetic.SectorSize, "b");

            var unchanged = Path.Combine(root, "gpt_unchanged.bin");
            File.Copy(original, unchanged);
            await TestAssert.ThrowsAsync<InvalidDataException>(() =>
            {
                ToolboxOperations.ValidateModifiedGpt(original, unchanged, GptSynthetic.SectorSize, "b");
                return Task.CompletedTask;
            }, "GPT still containing vbmeta_a must be rejected");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task UnlockFlashablAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        TestAssert.Equal("flashabl", model.BlPlan, "NX769J unlock scheme");
        TestAssert.True(model.IsAB, "NX769J is A/B");
        TestAssert.Equal("ab_rec", model.ParLayout, "NX769J partition layout");
        TestAssert.Equal("init_boot", model.BootPartition, "NX769J boot partition");

        var session = env.NewSession();
        var manifest = await env.Operations.PrepareUnlockAsync(
            session, model, "b", null, CancellationToken.None);

        TestAssert.Equal("b", manifest.Slot, "manifest slot");
        TestAssert.True(manifest.Completed, "manifest completed after prepare");
        TestAssert.True(manifest.CompletedSteps.Contains("abl_b"), "abl_b recorded");
        TestAssert.True(manifest.CompletedSteps.Contains("frp"), "frp recorded");
        TestAssert.True(File.Exists(Path.Combine(manifest.BackupFolder, "unlock-backup.json")),
            "unlock-backup.json exists after prepare");
        TestAssert.True(env.Operations.GetPendingRestore() is not null,
            "pending-restore.json exists after prepare");

        var prepareWrites = env.Process.Writes.ToList();
        TestAssert.Equal(2, prepareWrites.Count, "prepare write count");
        TestAssert.Equal("abl_b", prepareWrites[0].Label, "first prepare write label");
        TestAssert.Equal("abl_unlock.elf", prepareWrites[0].FileName, "first prepare write image");
        TestAssert.Equal("frp", prepareWrites[1].Label, "second prepare write label");
        TestAssert.Equal("frp_unlock.img", prepareWrites[1].FileName, "second prepare write image");

        manifest.EraseDataAfterUnlock = true;
        ToolboxOperations.SaveUnlockManifest(manifest.BackupFolder, manifest);
        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            session, manifest.BackupFolder, manifest, model, CancellationToken.None);

        var restore = env.Process.Writes.ToList();
        var frpRestore = IndexOf(restore, "frp", "frp.img");
        var ablRestore = IndexOf(restore, "abl_b", "abl_b.img");
        var slotWrite = IndexOf(restore, "PrimaryGPT", "gpt_primary_4.bin");
        var wipe = IndexOf(restore, "misc", "misc_wipedata.img");
        TestAssert.True(frpRestore >= 0, "frp restore write");
        TestAssert.True(ablRestore >= 0, "abl_b restore write");
        TestAssert.True(slotWrite >= 0, "GPT slot write");
        TestAssert.True(wipe >= 0, "wipe write after explicit confirmation");
        TestAssert.True(frpRestore < ablRestore, "frp is restored before abl_b");
        TestAssert.True(ablRestore < slotWrite, "abl_b is restored before the slot switch");
        TestAssert.True(slotWrite < wipe, "wipe happens after the slot switch");
        TestAssert.Equal(2, env.Process.BootableDriveValues.Last(), "setbootablestoragedrive value for slot b");
        TestAssert.True(env.Process.Reboots.Contains("reset"), "reboot after restore");
        TestAssert.True(env.Operations.GetPendingRestore() is null,
            "pending marker cleared after successful restore");

        // A second unlock without explicit wipe confirmation must not touch misc.
        TryDelete(manifest.BackupFolder);
        var secondSession = env.NewSession();
        var second = await env.Operations.PrepareUnlockAsync(
            secondSession, model, "b", null, CancellationToken.None);
        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            secondSession, second.BackupFolder, second, model, CancellationToken.None);
        TestAssert.False(env.Process.Writes.Any(w => w.FileName == "misc_wipedata.img"),
            "wipe flag is not written without confirmation");
    }

    private static async Task FailedUnlockAsync()
    {
        using var env = new TestEnvironment();
        env.Process.FailFrpWrite = true;
        var model = env.LoadRedMagic9();
        var session = env.NewSession();

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.PrepareUnlockAsync(session, model, "b", null, CancellationToken.None),
            "frp write failure must abort the unlock");

        var manifestFile = Directory.GetFiles(env.Paths.BackupRoot, "unlock-backup.json",
            SearchOption.AllDirectories).Single();
        var manifest = ToolboxOperations.LoadUnlockManifest(Path.GetDirectoryName(manifestFile)!);
        TestAssert.True(manifest is not null, "manifest is readable after failure");
        TestAssert.False(manifest!.Completed, "manifest is not completed");
        TestAssert.Equal("abl_b", manifest.LastStep, "last successful step");
        TestAssert.True(manifest.CompletedSteps.Contains("abl_b"), "abl_b was completed");
        TestAssert.False(manifest.CompletedSteps.Contains("frp"), "frp was not completed");

        var marker = env.Operations.GetPendingRestore();
        TestAssert.True(marker is not null, "pending-restore.json survives the failure");
        TestAssert.Equal(manifest.BackupFolder, marker!.BackupFolder, "pending marker points to backup");

        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "abl_unlock.elf"),
            "abl write was attempted");
        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "frp_unlock.img"),
            "frp write was attempted");
    }

    private static async Task CancelledUnlockRecoveryAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        env.Process.CancelAfterWriteFileName = "abl_unlock.elf";

        await TestAssert.ThrowsAsync<OperationCanceledException>(() =>
                env.Operations.PrepareUnlockAsync(session, model, "b", null, CancellationToken.None),
            "cancellation immediately after the first write must abort the unlock");

        var manifestFile = Directory.GetFiles(env.Paths.BackupRoot, "unlock-backup.json",
            SearchOption.AllDirectories).Single();
        var manifest = ToolboxOperations.LoadUnlockManifest(Path.GetDirectoryName(manifestFile)!);
        TestAssert.True(manifest is not null, "manifest is readable after cancellation");
        TestAssert.True(manifest!.BackupComplete, "safety backup was complete before the write");
        TestAssert.False(manifest.Completed, "cancelled unlock is not complete");
        TestAssert.Equal("backup-complete", manifest.LastStep, "manifest stops before the unrecorded write");
        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "abl_unlock.elf"),
            "the first write happened before cancellation");

        var marker = env.Operations.GetPendingRestore();
        TestAssert.True(marker is not null, "pending restore marker survives cancellation");
        TestAssert.Equal(manifest.BackupFolder, marker!.BackupFolder,
            "pending marker points to the safety backup");

        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            session, manifest.BackupFolder, manifest, model, CancellationToken.None);
        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "frp.img"),
            "recovery restores frp from the safety backup");
        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "abl_b.img"),
            "recovery restores abl from the safety backup");
        TestAssert.True(env.Operations.GetPendingRestore() is null,
            "pending marker is cleared after recovery");
    }

    private static async Task BootImageHeaderAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var invalid = Path.Combine(env.Root, "not-a-boot.img");
        await File.WriteAllBytesAsync(invalid, "plain text"u8.ToArray());
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(() =>
                env.Operations.FlashBootAsync(session, model, invalid, "b", CancellationToken.None),
            "a boot write without an Android header must be rejected");
        await TestAssert.ThrowsAsync<InvalidDataException>(() =>
                env.Operations.FlashRecoveryAsync(session, model, "b", invalid, false,
                    CancellationToken.None),
            "a recovery write without an Android header must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "invalid boot/recovery images cause no partition writes");
    }

    private static async Task FullBackupTamperAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var manifest = await env.Operations.BackupAllAsync(
            session, model, "b", includeUserData: false, null, CancellationToken.None,
            TestEnvironment.Identity());
        TestAssert.True(manifest.IsComplete, "backup is complete");
        TestAssert.Equal(manifest.Partitions.Count, manifest.ExpectedPartitions, "expected partition count");
        TestAssert.True(manifest.GptFiles.Count > 0, "GPT files are hashed");

        var image = manifest.Partitions.First(p => p.File.StartsWith("images/", StringComparison.Ordinal));
        var imagePath = Path.Combine(manifest.BackupFolder, image.File);
        var bytes = File.ReadAllBytes(imagePath);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(imagePath, bytes);

        env.Process.Writes.Clear();
        await TestAssert.ThrowsAsync<InvalidDataException>(() =>
                env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
                    null, CancellationToken.None, TestEnvironment.Identity()),
            "tampered full backup must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no write happens before full backup validation");
    }

    private static async Task FullBackupTraversalAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var manifest = await env.Operations.BackupAllAsync(
            session, model, "b", includeUserData: false, null, CancellationToken.None,
            TestEnvironment.Identity());
        manifest.Partitions[0].File = "../escape.img";
        File.WriteAllText(Path.Combine(manifest.BackupFolder, "backup.json"),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNameCaseInsensitive = true
            }));

        env.Process.Writes.Clear();
        await TestAssert.ThrowsAsync<InvalidDataException>(() =>
                env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
                    null, CancellationToken.None, TestEnvironment.Identity()),
            "path traversal in a full backup must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no write happens before path validation");
    }

    private static async Task FullRestoreAsync()
    {
        using var env = new TestEnvironment();
        env.Process.GptLun = 0;
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var manifest = await env.Operations.BackupAllAsync(
            session, model, "b", includeUserData: false, null, CancellationToken.None,
            TestEnvironment.Identity());

        env.Process.Writes.Clear();
        await env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
            null, CancellationToken.None, TestEnvironment.Identity());
        TestAssert.True(env.Process.Writes.Any(w => w.Label == "PrimaryGPT"), "GPT was rewritten");
        TestAssert.True(env.Process.Writes.Count > 0, "full restore produced writes");
    }

    private static async Task AvbRestoreBindingAsync()
    {
        var gpt = GptSynthetic.Create(
            ("init_boot_b", 1000, 1999),
            ("frp", 600, 727),
            ("misc", 760, 761),
            ("vbmeta_a", 800, 801),
            ("pvmfw_b", 900, 901));
        using var env = new TestEnvironment(gpt);
        var model = env.LoadModel("NX799J");
        TestAssert.Equal("init_boot", model.BootPartition, "NX799J boot partition");
        var session = env.NewSession();
        var manifest = await env.Operations.PrepareUnlockAsync(
            session, model, "b", null, CancellationToken.None);
        TestAssert.Equal(4, manifest.GptLun, "AVB GPT is the boot partition LUN");
        TestAssert.True(manifest.GptOriginalFile is not null, "original GPT was saved");
        TestAssert.True(env.Process.Writes.Any(w => w.Label == "BackupGPT"),
            "modified backup GPT was written during unlock");

        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            session, manifest.BackupFolder, manifest, model, CancellationToken.None);
        TestAssert.Equal(2, env.Process.BootableDriveValues.Last(), "slot b bootable value");
        TestAssert.True(env.Operations.GetPendingRestore() is null, "pending marker cleared");
    }

    private static async Task SlotSwitchSingleSlotAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadModel("P636A01");
        TestAssert.False(model.IsAB, "P636A01 is not A/B");
        var session = env.NewSession();
        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.SetSlotEdlAsync(session, model, "a", CancellationToken.None),
            "single-slot model must not change slots");
        TestAssert.Equal(0, env.Process.Writes.Count, "refused slot switch performs no write");
    }

    private static async Task SlotSwitchRollbackAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var originalGpt = env.Process.GptBytes.ToArray();
        env.Process.FailWriteLabelOnce = "BackupGPT";

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.SetSlotEdlAsync(session, model, "b", CancellationToken.None),
            "a failed backup GPT write must abort and roll back the slot switch");

        var journalFolder = Directory.GetDirectories(env.Paths.BackupRoot, "gpt-slot-*").Single();
        var journal = JsonSerializer.Deserialize<GptSlotJournal>(
            File.ReadAllText(Path.Combine(journalFolder, "journal.json")))!;
        TestAssert.True(journal.Entries.Count > 0, "the slot journal lists the affected LUNs");
        TestAssert.True(journal.Entries.All(e => e.WriteStarted), "every write was journaled before it started");
        TestAssert.True(journal.Entries.All(e => e.RolledBack), "every affected GPT copy was rolled back");
        TestAssert.False(journal.Completed, "the failed transaction is not marked complete");
        TestAssert.True(env.Operations.GetGptRecoveryState().Status == PendingRestoreStatus.Missing,
            "a successful rollback does not leave a recovery marker");
        TestAssert.True(originalGpt.AsSpan().SequenceEqual(env.Process.GptBytes),
            "the GPT bytes are restored to the original state");
    }

    private static async Task PendingMarkerStateAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var manifest = await env.Operations.PrepareUnlockAsync(
            session, model, "b", null, CancellationToken.None);

        var state = env.Operations.GetPendingRestoreState();
        TestAssert.True(state.Status == PendingRestoreStatus.Valid, "prepared unlock has a valid marker");
        TestAssert.Equal(manifest.BackupFolder, state.Marker!.BackupFolder, "valid marker points to the backup");

        var markerFile = Path.Combine(env.Paths.BackupRoot, "pending-restore.json");
        var original = File.ReadAllText(markerFile);
        File.WriteAllText(markerFile, "{ not valid json");
        var corrupt = env.Operations.GetPendingRestoreState();
        TestAssert.True(corrupt.Status == PendingRestoreStatus.Corrupt, "invalid JSON is reported as corrupt");
        TestAssert.True(env.Operations.GetPendingRestore() is null,
            "a corrupt marker is not exposed as a normal pending restore");
        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
        {
            env.Operations.EnsureNoDestructiveRecovery();
            return Task.CompletedTask;
        }, "a corrupt marker blocks destructive operations");
        TestAssert.True(File.Exists(markerFile), "a corrupt marker is never deleted automatically");

        File.WriteAllText(markerFile, original);
        TestAssert.True(env.Operations.GetPendingRestoreState().Status == PendingRestoreStatus.Valid,
            "restoring the marker text makes it valid again");
        env.Operations.ClearPendingRestore(manifest.BackupFolder);
        TestAssert.True(env.Operations.GetPendingRestoreState().Status == PendingRestoreStatus.Missing,
            "the valid marker can be cleared after recovery");
    }

    private static async Task FlashPlanValidationAsync()
    {
        var root = NewTempFolder();
        try
        {
            var image = Path.Combine(root, "boot.img");
            File.WriteAllBytes(image, new byte[4096]);
            var overlap = new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", 4096),
                    new XAttribute("filename", "boot.img"),
                    new XAttribute("label", "boot_a"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", 1)),
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", 4096),
                    new XAttribute("filename", "boot.img"),
                    new XAttribute("label", "boot_b"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", 1))));
            File.WriteAllText(Path.Combine(root, "rawprogram0.xml"), overlap.ToString());
            await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                    Task.FromResult(FlashXmlPlanner.Build(root, EdlStorage.Ufs, requireAllLuns: false)),
                "overlapping flash ranges must be rejected");

            var valid = new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", 4096),
                    new XAttribute("filename", "boot.img"),
                    new XAttribute("label", "boot_a"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", 1))));
            File.WriteAllText(Path.Combine(root, "rawprogram0.xml"), valid.ToString());
            var plan = FlashXmlPlanner.Build(root, EdlStorage.Ufs, requireAllLuns: false);
            var hashes = await plan.ComputeImageHashesAsync(CancellationToken.None);
            TestAssert.Equal(1, hashes.Count, "one image hash");
            var expected = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(image)));
            TestAssert.Equal(expected, hashes[0].Sha256, "flash preflight SHA-256");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static Task ModelDatabaseAsync()
    {
        using var env = new TestEnvironment();
        var database = new ModelDatabase(env.Paths, env.Log);

        foreach (var product in new[] { "NX711J", "NX721J", "NX769J", "NX733J", "NX799J" })
        {
            var model = database.Find(product);
            TestAssert.True(model is not null, product + " is present in dev.csv");
            TestAssert.Equal(product, model!.Product, product + " product code");
            TestAssert.False(string.IsNullOrWhiteSpace(model.EnglishName), product + " has an English name");
        }

        // 1.3.1 reversed the alias direction: the raw PQ83A01 code belongs to RedMagic 9.
        var redMagic = database.Find("PQ83A01");
        TestAssert.True(redMagic is not null, "PQ83A01 alias resolves");
        TestAssert.Equal("NX769J", redMagic!.Product, "PQ83A01 alias -> NX769J");

        TestAssert.Equal("NX733J", database.Find("NX736J")?.Product, "NX736J alias -> NX733J");
        TestAssert.Equal("NX733J", database.Find("NX733J_NY")?.Product, "NX733J_NY alias -> NX733J");
        TestAssert.Equal("NX711J", database.Find("NX712J")?.Product, "NX712J alias -> NX711J");
        TestAssert.Equal("NX711J", database.Find("PQ82A01")?.Product, "PQ82A01 alias -> NX711J");

        TestAssert.True(database.Models.Count >= 39, "at least 39 models are loaded");
        TestAssert.True(database.Find("NX721J")!.IsAB, "NX721J is A/B");
        TestAssert.Equal("avb", database.Find("NX799J")!.BlPlan, "NX799J unlock scheme");
        TestAssert.Equal("efisp", database.Find("NX809J")!.BlPlan, "NX809J unlock scheme");

        foreach (var model in database.Models)
            TestAssert.True(env.Paths.ProgrammerPath(model.Product) is not null,
                "EDL programmer is missing for " + model.Product);

        return Task.CompletedTask;
    }

    private static Task VariantFlagAsync()
    {
        using var env = new TestEnvironment();
        var database = new ModelDatabase(env.Paths, env.Log);

        var z60 = database.Find("NX721J")!;
        TestAssert.True(env.VariantFlags.Supports(z60), "NX721J has a variant table");
        var entries = env.VariantFlags.Load(z60);
        TestAssert.Equal(3, entries.Count, "NX721J variant count");

        var starry = VariantFlagService.FindByCode(entries, "IP_VG_CN");
        TestAssert.True(starry is not null, "IP_VG_CN is listed");
        TestAssert.Equal(32, starry!.Bytes.Length, "variant identifier is 32 bytes");
        TestAssert.Equal("IP_VG_CN", starry.AsciiCode, "the hex value decodes to the code");
        TestAssert.Equal("IP_VG_CN", VariantFlagService.FindByCode(entries, "ip_vg_cn")!.Code,
            "codes are matched case-insensitively");

        var magic9 = database.Find("NX769J")!;
        var magicEntries = env.VariantFlags.Load(magic9);
        TestAssert.Equal(4, magicEntries.Count, "NX769J variant count");
        TestAssert.True(magicEntries.Any(e => e.HasDuplicateHex),
            "duplicate hex values in the stock NX769J table are flagged");

        var plain = database.Find("P636A01")!;
        TestAssert.False(env.VariantFlags.Supports(plain), "P636A01 has no variant table");
        TestAssert.Equal(0, env.VariantFlags.Load(plain).Count, "missing table yields no entries");

        // Round trip: write the 32-byte identifier at offset 4320 of a ztecfg image.
        var image = Path.Combine(env.Root, "ztecfg.img");
        File.WriteAllBytes(image, new byte[8192]);
        VariantFlagService.WriteFlag(image, starry);
        TestAssert.Equal("IP_VG_CN", VariantFlagService.ReadFlag(image), "written code reads back");
        var bytes = File.ReadAllBytes(image);
        TestAssert.Equal((byte)'I', bytes[VariantFlagService.FlagOffset], "byte at the flag offset");
        TestAssert.Equal((byte)0, bytes[VariantFlagService.FlagOffset + VariantFlagService.FlagLength],
            "byte right after the flag is untouched");

        TestAssert.True(VariantFlagService.FindByCode(entries, "NOPE_XX") is null, "unknown code is not matched");
        TestAssert.False(VariantFlagService.TryParseHex("ZZ", out _), "invalid hex is rejected");
        TestAssert.True(VariantFlagService.TryParseHex("47454E5F434E", out var padded), "short hex is padded");
        TestAssert.Equal(32, padded.Length, "short hex is padded to 32 bytes");
        TestAssert.Equal("GEN_CN", VariantFlagService.DecodeFlag(padded), "padded value decodes to GEN_CN");

        return Task.CompletedTask;
    }

    private static async Task SparseImageAsync()
    {
        var root = NewTempFolder();
        try
        {
            using var memory = new MemoryStream();
            using (var writer = new BinaryWriter(memory, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(0xED26FF3Au);
                writer.Write((ushort)1);
                writer.Write((ushort)0);
                writer.Write((ushort)28);
                writer.Write((ushort)12);
                writer.Write(4096u);
                writer.Write(2u);
                writer.Write(2u);
                writer.Write(0u);
                writer.Write((ushort)0xCAC1);
                writer.Write((ushort)0);
                writer.Write(1u);
                writer.Write(12u + 4096u);
                writer.Write(new byte[4096]);
                writer.Write((ushort)0xCAC3);
                writer.Write((ushort)0);
                writer.Write(1u);
                writer.Write(12u);
            }

            var valid = Path.Combine(root, "valid.img");
            File.WriteAllBytes(valid, memory.ToArray());
            var info = SparseImage.Validate(valid);
            TestAssert.Equal(8192L, info.ExpandedSize, "expanded sparse size");
            TestAssert.Equal(2L, info.BlockCount, "sparse block count");

            var trailing = Path.Combine(root, "trailing.img");
            File.WriteAllBytes(trailing, memory.ToArray().Concat(new byte[] { 0 }).ToArray());
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(trailing)),
                "trailing sparse bytes are rejected");

            var truncated = Path.Combine(root, "truncated.img");
            File.WriteAllBytes(truncated, memory.ToArray().AsSpan(0, 40).ToArray());
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(SparseImage.Validate(truncated)),
                "a truncated sparse chunk is rejected");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task VariantEmptyAsync()
    {
        var zero = new byte[VariantFlagService.FlagOffset + VariantFlagService.FlagLength];
        using var stream = new MemoryStream(zero);
        TestAssert.Equal("", VariantFlagService.ReadFlag(stream), "zero flag decodes as empty");

        using var shortStream = new MemoryStream(new byte[VariantFlagService.FlagOffset]);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(VariantFlagService.ReadFlag(shortStream)),
            "a short ztecfg image is rejected");
    }

    private static async Task QcnIdentityAsync()
    {
        using var env = new TestEnvironment();
        var folder = Path.Combine(env.Root, "qcn");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "NX769J.qcn");
        var identity = new QcnDeviceIdentity("NX769J", "SERIAL-12345", "CONTAINER-ABC",
            "USB-INSTANCE-SERIAL-12345");
        await env.Qcn.BackupAsync(7, file, identity);
        TestAssert.True(File.Exists(file), "QCN backup file exists");

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(file, ".json")));
        var root = manifest.RootElement;
        TestAssert.Equal("NX769J", root.GetProperty("Product").GetString(), "QCN product");
        TestAssert.True(root.GetProperty("IdentityAvailable").GetBoolean(),
            "QCN identity is recorded when a serial exists");
        TestAssert.Equal(64, root.GetProperty("SerialHash").GetString()!.Length,
            "QCN serial is stored as a SHA-256 token");

        var rollback = Path.Combine(folder, "rollback.qcn");
        await env.Qcn.BackupAsync(7, rollback, identity);
        var same = await env.Qcn.RestoreAsync(7, file,
            new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                TargetVerifier: SameQcnTarget),
            CancellationToken.None);
        TestAssert.True(same.IdentityVerified, "a matching serial proves the QCN identity");
        TestAssert.False(same.ContentVerified, "QCN content readback is reported as not performed");

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Qcn.RestoreAsync(7, file,
                    new QcnRestoreOptions(new QcnDeviceIdentity("NX769J", "OTHER", "CONTAINER-OTHER", "USB-INSTANCE-OTHER"),
                        AllowUnverifiedImport: false, rollback, TargetVerifier: SameQcnTarget), CancellationToken.None),
            "a different serial is refused without an explicit override");

        var otherRollback = Path.Combine(folder, "rollback-other.qcn");
        await env.Qcn.BackupAsync(7, otherRollback, new QcnDeviceIdentity("NX769J", "OTHER", "CONTAINER-OTHER", "USB-INSTANCE-OTHER"));
        var unverified = await env.Qcn.RestoreAsync(7, file,
            new QcnRestoreOptions(new QcnDeviceIdentity("NX769J", "OTHER", "CONTAINER-OTHER", "USB-INSTANCE-OTHER"),
                AllowUnverifiedImport: true, otherRollback, TargetVerifier: SameQcnTarget), CancellationToken.None);
        TestAssert.False(unverified.IdentityVerified, "an override stays unverified");
    }

    private static Task<QcnVerifiedTarget> SameQcnTarget(int port, QcnDeviceIdentity expected,
        CancellationToken ct) => Task.FromResult(new QcnVerifiedTarget(port, expected));

    private static int CountQcnWrites(TestEnvironment env) => env.Process.Commands.Count(command =>
        Path.GetFileName(command.FileName).Equals("QCNTool.exe", StringComparison.OrdinalIgnoreCase)
        && command.Arguments.Count > 0 && command.Arguments[0] == "-w");

    private static async Task QcnCancellationLeavesRecoveryAsync()
    {
        using var env = new TestEnvironment();
        var folder = Path.Combine(env.Root, "qcn-cancel");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "NX769J.qcn");
        var rollback = Path.Combine(folder, "rollback.qcn");
        var identity = new QcnDeviceIdentity("NX769J", "SERIAL-12345", "CONTAINER-ABC",
            "USB-INSTANCE-SERIAL-12345");
        await env.Qcn.BackupAsync(7, file, identity);
        await env.Qcn.BackupAsync(7, rollback, identity);

        env.Process.CancelQcnWrite = true;
        await TestAssert.ThrowsAsync<OperationCanceledException>(() =>
                env.Qcn.RestoreAsync(7, file,
                    new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                        TargetVerifier: SameQcnTarget), CancellationToken.None),
            "a cancelled QCN write is reported as cancellation");
        var store = new QcnOperationJournalStore(env.Paths.BackupRoot);
        var failed = store.GetState();
        TestAssert.True(failed.Status == QcnOperationStatus.RecoveryRequired,
            "a cancelled QCN write leaves a recovery-required journal");
        TestAssert.True(failed.BlocksDestructiveWrites,
            "a cancelled QCN write blocks destructive work");

        env.Process.CancelQcnWrite = false;
        await env.Qcn.RecoverRollbackAsync(7, failed.Journal!, identity, CancellationToken.None);
        var recovered = store.GetState();
        TestAssert.True(recovered.Status == QcnOperationStatus.CompletedToolReported,
            "the QCN rollback is reported as tool-completed, not readback-verified");
        TestAssert.False(recovered.BlocksDestructiveWrites,
            "the validated QCN rollback unblocks destructive work");
    }

    private static async Task QcnOperationJournalAsync()
    {
        using var env = new TestEnvironment();
        var folder = Path.Combine(env.Root, "qcn");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "NX769J.qcn");
        var rollback = Path.Combine(folder, "rollback.qcn");
        var identity = new QcnDeviceIdentity("NX769J", "SERIAL-12345", "CONTAINER-ABC",
            "USB-INSTANCE-SERIAL-12345");
        await env.Qcn.BackupAsync(7, file, identity);
        await env.Qcn.BackupAsync(7, rollback, identity);

        var result = await env.Qcn.RestoreAsync(7, file,
            new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                TargetVerifier: SameQcnTarget),
            CancellationToken.None);
        TestAssert.True(result.IdentityVerified, "QCN restore identity is verified");
        TestAssert.False(result.ContentVerified, "QCN NV readback stays unverified");

        var store = new QcnOperationJournalStore(env.Paths.BackupRoot);
        var completed = store.GetState();
        TestAssert.True(completed.Status == QcnOperationStatus.CompletedToolReported,
            "a successful QCN write ends at completed-tool-reported, not verified");
        TestAssert.False(completed.BlocksDestructiveWrites,
            "a completed QCN tool report does not block later work");
        TestAssert.Equal(64, completed.Journal!.RollbackSha256.Length,
            "the pre-restore QCN backup is hashed in the journal");
        TestAssert.Equal(64, completed.Journal.Identity!.UsbContainerSha256.Length,
            "the diagnostic USB container is recorded as identity evidence");
        TestAssert.Equal("USB-INSTANCE-SERIAL-12345", completed.Journal.DiagInstanceId,
            "the diagnostic PnP instance is recorded in the journal");
        TestAssert.Equal("CONTAINER-ABC", completed.Journal.DiagContainerId,
            "the diagnostic PnP container is recorded in the journal");
        TestAssert.Equal("qcn-restore-journal.json", Path.GetFileName(store.JournalPath),
            "the QCN journal uses the documented restore-journal name");

        var completedJournal = completed.Journal!;
        completedJournal.State = QcnOperationStates.Prepared;
        store.Save(completedJournal);
        var prepared = store.GetState();
        TestAssert.True(prepared.Status == QcnOperationStatus.Prepared,
            "a prepared QCN journal before the write is reported separately");
        TestAssert.False(prepared.BlocksDestructiveWrites,
            "a prepared QCN journal does not block because no write command started");
        completedJournal.State = QcnOperationStates.CompletedToolReported;
        store.Save(completedJournal);

        var writesBefore = CountQcnWrites(env);
        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Qcn.RestoreAsync(7, file,
                    new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                        TargetVerifier: (port, expected, _) => Task.FromResult(
                            new QcnVerifiedTarget(port,
                                expected with { UsbInstanceId = "USB-INSTANCE-OTHER" }))),
                    CancellationToken.None),
            "a changed DIAG PnP instance after the backup blocks the QCN write");
        TestAssert.Equal(writesBefore, CountQcnWrites(env),
            "a QCN target change performs no QCNTool write");

        env.Process.FailQcnWrite = true;
        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Qcn.RestoreAsync(7, file,
                    new QcnRestoreOptions(identity, AllowUnverifiedImport: false, rollback,
                        TargetVerifier: SameQcnTarget),
                    CancellationToken.None),
            "a failed QCN write is reported");
        var failed = store.GetState();
        TestAssert.True(failed.Status == QcnOperationStatus.RecoveryRequired,
            "a failed QCN write leaves a recovery-required journal");
        TestAssert.True(failed.BlocksDestructiveWrites,
            "an interrupted QCN write blocks destructive operations");
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.Run(() => env.Operations.EnsureNoDestructiveRecovery()),
            "the global destructive guard sees the QCN recovery journal");
        env.Operations.EnsureNoDestructiveRecovery(allowQcnRecovery: true);

        var blockedJournal = failed.Journal!;
        var rollbackBytes = File.ReadAllBytes(rollback);
        File.AppendAllText(rollback, "tampered");
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Qcn.RecoverRollbackAsync(7, blockedJournal, identity,
                CancellationToken.None),
            "a tampered QCN rollback is refused");
        TestAssert.True(store.GetState().Status == QcnOperationStatus.RecoveryRequired,
            "a tampered QCN rollback keeps the recovery journal");
        File.WriteAllBytes(rollback, rollbackBytes);

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Qcn.RecoverRollbackAsync(7, blockedJournal,
                new QcnDeviceIdentity("NX769J", "OTHER", "OTHER-CONTAINER",
                    "USB-INSTANCE-OTHER"),
                CancellationToken.None),
            "QCN rollback is refused on a different physical phone");
        TestAssert.True(store.GetState().Status == QcnOperationStatus.RecoveryRequired,
            "a refused QCN rollback keeps the recovery journal");

        env.Process.FailQcnWrite = false;
        await env.Qcn.RecoverRollbackAsync(7, blockedJournal, identity, CancellationToken.None);
        var recovered = store.GetState();
        TestAssert.True(recovered.Status == QcnOperationStatus.CompletedToolReported,
            "a validated QCN rollback ends at completed-tool-reported");
        TestAssert.False(recovered.BlocksDestructiveWrites,
            "a completed QCN rollback unblocks destructive work");

        recovered.Journal!.State = QcnOperationStates.WriteStarted;
        store.Save(recovered.Journal);
        var restarted = store.GetState();
        TestAssert.True(restarted.Status == QcnOperationStatus.WriteStarted,
            "a restart with a write-started QCN journal keeps that state");
        TestAssert.True(restarted.BlocksDestructiveWrites,
            "a restarted write-started QCN journal blocks new destructive work");
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.Run(() => env.Operations.EnsureNoDestructiveRecovery()),
            "the global guard blocks a restarted write-started QCN journal");

        File.WriteAllText(store.JournalPath, "{}");
        TestAssert.True(store.GetState().Status == QcnOperationStatus.Corrupt,
            "a malformed QCN journal is reported as corrupt");
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.Run(() => env.Operations.EnsureNoDestructiveRecovery()),
            "a corrupt QCN journal blocks destructive work");
    }

    private static int IndexOf(IReadOnlyList<WriteRecord> writes, string label, string fileName)
    {
        for (var i = 0; i < writes.Count; i++)
        {
            if (writes[i].Label.Equals(label, StringComparison.OrdinalIgnoreCase)
                && writes[i].FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string NewTempFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "zte-toolbox-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // best effort
        }
    }
}

internal static class TestAssert
{
    public static void True(bool value, string what)
    {
        if (!value) throw new InvalidOperationException("Expected true: " + what);
    }

    public static void False(bool value, string what)
    {
        if (value) throw new InvalidOperationException("Expected false: " + what);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException(
                $"{what}: expected '{expected}', got '{actual}'.");
    }

    public static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}.", ex);
        }

        throw new InvalidOperationException($"{what}: expected {typeof(T).Name}, no exception was thrown.");
    }

    public static async Task ThrowsAsync<T>(Func<Task> action, string what) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}.", ex);
        }

        throw new InvalidOperationException($"{what}: expected {typeof(T).Name}, no exception was thrown.");
    }
}
