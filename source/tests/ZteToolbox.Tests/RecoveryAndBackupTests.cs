using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

/// <summary>
/// Negative coverage for the full-flash backup preflight and the persistent
/// per-partition write journal. Every preflight failure must happen before the
/// first Firehose write.
/// </summary>
internal static class RecoveryAndBackupTests
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task FullFlashPreflightAcceptsVerifiedBackupAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var primarySectors = session.Memory.Equals(EdlStorage.Emmc,
            StringComparison.OrdinalIgnoreCase) ? 34UL : 6UL;
        var primaryBytes = (long)primarySectors * EdlStorage.SectorSize(session.Memory);
        foreach (var gpt in manifest.GptFiles.Where(f =>
                     f.File.StartsWith("gpt_main", StringComparison.OrdinalIgnoreCase)))
        {
            TestAssert.Equal(primaryBytes, gpt.SizeBytes,
                gpt.File + " must be saved at exactly primarySectors * sectorSize");
            TestAssert.Equal(primaryBytes,
                new FileInfo(Path.Combine(manifest.BackupFolder, gpt.File)).Length,
                gpt.File + " on disk must have the exact primary GPT size");
        }
        env.Process.Writes.Clear();

        await ValidateFlashAsync(env, model, session, manifest);

        TestAssert.Equal(0, env.Process.Writes.Count,
            "a clean full backup must pass preflight without any EDL write");
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "preflight must not create a partition write journal");
    }

    public static async Task FullFlashRejectsMissingImageBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var entry = manifest.Partitions.First(p => p.File.StartsWith("images/", StringComparison.Ordinal));
        File.Delete(Path.Combine(manifest.BackupFolder, entry.File));
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<FileNotFoundException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a missing backup image must be rejected");

        AssertNoWriteHappened(env, "missing image");
    }

    public static async Task FullFlashRejectsTamperedImageBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var entry = manifest.Partitions.First(p => p.File.StartsWith("images/", StringComparison.Ordinal));
        var path = Path.Combine(manifest.BackupFolder, entry.File);
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a tampered backup image must be rejected");

        AssertNoWriteHappened(env, "tampered image");
    }

    public static async Task FullFlashRejectsWrongSizeImageBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var entry = manifest.Partitions.First(p => p.File.StartsWith("images/", StringComparison.Ordinal));
        var path = Path.Combine(manifest.BackupFolder, entry.File);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes.Concat(new byte[] { 0x7F }).ToArray());
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "an image with the wrong size must be rejected");

        AssertNoWriteHappened(env, "wrong-size image");
    }

    public static async Task FullFlashRejectsTamperedXmlBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var xml = manifest.XmlFiles.First(f =>
            f.File.StartsWith("rawprogram", StringComparison.OrdinalIgnoreCase));
        var path = Path.Combine(manifest.BackupFolder, xml.File);
        var text = File.ReadAllText(path);
        File.WriteAllText(path, text + "<!-- tampered -->");
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a tampered rawprogram XML must be rejected");

        AssertNoWriteHappened(env, "tampered XML");
    }

    public static async Task FullFlashRejectsTamperedBackupGptBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var gpt = manifest.GptFiles.First(f =>
            f.File.StartsWith("gpt_backup", StringComparison.OrdinalIgnoreCase));
        var path = Path.Combine(manifest.BackupFolder, gpt.File);
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 2] ^= 0x5A;
        File.WriteAllBytes(path, bytes);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a tampered backup GPT must be rejected");

        AssertNoWriteHappened(env, "tampered backup GPT");
    }

    public static async Task FullFlashRejectsDuplicatePartitionEntryBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var source = manifest.Partitions[0];
        manifest.Partitions.Add(new BackupPartitionEntry
        {
            Name = source.Name,
            Lun = source.Lun,
            StartSector = source.StartSector,
            SectorCount = source.SectorCount,
            SectorSize = source.SectorSize,
            File = source.File,
            Sha256 = source.Sha256
        });
        manifest.ExpectedPartitions = manifest.Partitions.Count;
        SaveManifest(manifest);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a duplicate partition entry must be rejected");

        AssertNoWriteHappened(env, "duplicate partition entry");
    }

    public static async Task FullFlashRejectsUnaccountedLivePartitionBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        manifest.Partitions.RemoveAt(0);
        manifest.ExpectedPartitions = manifest.Partitions.Count;
        SaveManifest(manifest);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a live partition missing from the backup and exclusions must be rejected");

        AssertNoWriteHappened(env, "unaccounted live partition");
    }

    public static async Task FullFlashRejectsTraversalPathBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        File.WriteAllBytes(Path.Combine(env.Root, "escape.img"), new byte[16]);
        manifest.Partitions[0].File = "../escape.img";
        SaveManifest(manifest);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a traversal path in the backup must be rejected");

        AssertNoWriteHappened(env, "traversal path");
    }

    public static async Task FullFlashRejectsReparsePointBeforeWriteAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var outside = Path.Combine(env.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "escape.img"), new byte[16]);
        var link = Path.Combine(manifest.BackupFolder, "escape-link");
        CreateJunction(link, outside);
        manifest.Partitions[0].File = "escape-link/escape.img";
        SaveManifest(manifest);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => ValidateFlashAsync(env, model, session, manifest),
            "a reparse point in the backup path must be rejected");

        AssertNoWriteHappened(env, "reparse point path");
    }

    public static async Task PartitionJournalBlocksAndRecoversAsync()
    {
        using var env = NewJournalEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var image = await WriteBootImageAsync(env, 256 * 4096, 0x5A);
        var imageSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image)));
        env.Process.FailWriteLabelOnce = "init_boot_b";

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.FlashBootAsync(session, model, image, "b", None),
            "a failed boot write must enter recovery");

        var state = env.Operations.GetPartitionWriteJournalState();
        TestAssert.True(state.Status == PartitionWriteJournalStatus.RecoveryRequired,
            "the journal is recovery-required after a failed write");
        var journal = state.Journal!;
        TestAssert.Equal("init_boot_b", journal.Partition, "journaled partition");
        TestAssert.Equal(1000UL, journal.StartSector, "journal start sector");
        TestAssert.Equal(256UL, journal.SectorCount, "journal sector count");
        TestAssert.Equal(4096, journal.SectorSize, "journal sector size");
        TestAssert.Equal(1_048_576L, journal.SizeBytes, "journal partition size");
        TestAssert.Equal(1_048_576L, journal.BackupSizeBytes, "journal backup size");
        TestAssert.Equal(imageSha, journal.ImageSha256, "journal image SHA-256");
        TestAssert.True(File.Exists(journal.BackupFile), "the journal backup exists");
        var backupSha = Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(journal.BackupFile)));
        TestAssert.Equal(backupSha, journal.BackupSha256, "journal backup SHA-256");

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () =>
            {
                env.Operations.EnsureNoDestructiveRecovery();
                return Task.CompletedTask;
            }, "a recovery-required journal blocks destructive operations");

        var blockedWrites = env.Process.Writes.Count;
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.FlashBootAsync(session, model, image, "b", None),
            "a second destructive operation is blocked by the journal");
        TestAssert.Equal(blockedWrites, env.Process.Writes.Count,
            "a blocked operation performs no EDL write");

        await env.Operations.RecoverPartitionWriteAsync(session, model, None);
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "the journal is cleared only after the recovery readback");
        env.Operations.EnsureNoDestructiveRecovery();
        TestAssert.Equal(blockedWrites + 1, env.Process.Writes.Count,
            "recovery restores the original partition exactly once");
    }

    public static async Task PartitionJournalRejectsTamperedBackupAsync()
    {
        using var env = NewJournalEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var image = await WriteBootImageAsync(env, 256 * 4096, 0x33);
        env.Process.FailWriteLabelOnce = "init_boot_b";

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.FlashBootAsync(session, model, image, "b", None),
            "a failed boot write must enter recovery");
        var journal = env.Operations.GetPartitionWriteJournal()!;
        var original = File.ReadAllBytes(journal.BackupFile);
        var tampered = original.ToArray();
        tampered[tampered.Length / 2] ^= 0xFF;
        File.WriteAllBytes(journal.BackupFile, tampered);
        var writesBefore = env.Process.Writes.Count;

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.RecoverPartitionWriteAsync(session, model, None),
            "recovery must reject a tampered original backup");
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.RecoveryRequired,
            "a failed recovery keeps the journal");
        TestAssert.Equal(writesBefore, env.Process.Writes.Count,
            "tampered recovery backup causes no EDL write");

        File.WriteAllBytes(journal.BackupFile, original);
        await env.Operations.RecoverPartitionWriteAsync(session, model, None);
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "recovery clears the journal after the verified readback");
    }

    public static async Task PartitionJournalCorruptStateBlocksWritesAsync()
    {
        using var env = NewJournalEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var image = await WriteBootImageAsync(env, 256 * 4096, 0x22);
        var journalPath = env.Operations.PartitionWriteJournalPath;
        File.WriteAllText(journalPath, "{ this is not a journal");
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.FlashBootAsync(session, model, image, "b", None),
            "a corrupt journal blocks destructive operations");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "a corrupt journal blocks before the first EDL write");
        TestAssert.True(File.Exists(journalPath), "a corrupt journal is never deleted automatically");
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () =>
            {
                env.Operations.EnsureNoDestructiveRecovery();
                return Task.CompletedTask;
            }, "a corrupt journal blocks the general recovery guard");
    }

    public static async Task PartitionJournalStateTransitionsAsync()
    {
        using var env = NewJournalEnvironment();
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        var store = new PartitionWriteJournalStore(env.Paths.BackupRoot);
        var backupFile = Path.Combine(env.Paths.BackupRoot, "dummy.img");
        var backupBytes = new byte[256 * 4096];
        backupBytes.AsSpan().Fill(0x11);
        await File.WriteAllBytesAsync(backupFile, backupBytes);
        var journal = new PartitionWriteJournal
        {
            OperationId = Guid.NewGuid().ToString("N"),
            Product = model.Product,
            Model = model.Name,
            Memory = EdlStorage.Ufs,
            Lun = 4,
            Partition = "init_boot_b",
            StartSector = 1000,
            SectorCount = 256,
            SectorSize = 4096,
            SizeBytes = 256 * 4096,
            BackupFile = backupFile,
            BackupSizeBytes = 256 * 4096,
            BackupSha256 = Convert.ToHexString(SHA256.HashData(backupBytes)),
            ImageFile = Path.Combine(env.Root, "dummy-image.img"),
            ImageSizeBytes = 256 * 4096,
            ImageSha256 = new string('b', 64),
            State = PartitionWriteJournalStates.Prepared
        };
        store.Save(journal);

        TestAssert.True(env.Operations.GetPartitionWriteJournalState().Status
                        == PartitionWriteJournalStatus.Prepared, "prepared state is read back");
        env.Operations.EnsureNoDestructiveRecovery();
        await env.Operations.RecoverPartitionWriteAsync(session, model, None);
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "a prepared journal never started a write and can be cleared");
        TestAssert.Equal(0, env.Process.Writes.Count, "clearing a prepared journal performs no EDL write");
        store.Save(journal);

        journal.State = PartitionWriteJournalStates.WriteStarted;
        journal.Updated = DateTimeOffset.Now.ToString("O");
        store.Save(journal);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () =>
            {
                env.Operations.EnsureNoDestructiveRecovery();
                return Task.CompletedTask;
            }, "write-started blocks destructive operations");

        journal.State = PartitionWriteJournalStates.Verified;
        journal.Updated = DateTimeOffset.Now.ToString("O");
        store.Save(journal);
        env.Operations.EnsureNoDestructiveRecovery();
        await env.Operations.RecoverPartitionWriteAsync(session, model, None);
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "a verified journal is cleared without rewriting the partition");
        TestAssert.Equal(0, env.Process.Writes.Count, "clearing a verified journal performs no EDL write");

        journal.State = PartitionWriteJournalStates.RecoveryRequired;
        journal.Updated = DateTimeOffset.Now.ToString("O");
        store.Save(journal);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.FlashBootAsync(session, model,
                Path.Combine(env.Root, "missing.img"), "b", None),
            "recovery-required blocks before touching the image or the phone");

        await env.Operations.RecoverPartitionWriteAsync(session, model, None);
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            "recovery clears the marker after the verified readback");
    }

    public static async Task FullFlashRejectsDifferentDeviceIdentityAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.ValidateFullBackupForFlashAsync(manifest, model.Product,
                    session.Memory, tables, None, TestEnvironment.Identity(tag: "B")),
            "the same product/memory/GPT with a different device token is rejected");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "a cross-device backup is rejected before any EDL write");
    }

    public static async Task FullFlashRejectsOldBackupFormatAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        manifest.FormatVersion = FullBackupManifest.CurrentFormatVersion - 1;
        SaveManifest(manifest);
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        env.Process.Writes.Clear();

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.ValidateFullBackupForFlashAsync(manifest, model.Product,
                    session.Memory, tables, None, TestEnvironment.Identity()),
            "an old backup format without the current identity fields is rejected");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "an old backup format is rejected before any EDL write");
    }

    public static async Task FullRestoreJournalResumesAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var target = manifest.Partitions
            .Where(p => !p.Name.Contains("GPT", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name)
            .Skip(1)
            .FirstOrDefault()
            ?? manifest.Partitions[0].Name;
        env.Process.FailWriteLabelOnce = target;

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
                    null, None, TestEnvironment.Identity()),
            "a restore failure after writing started is reported");

        var store = new DestructiveOperationJournalStore(env.Paths.BackupRoot);
        var failed = store.GetState();
        TestAssert.True(failed.Status == DestructiveOperationStatus.RecoveryRequired,
            "the global restore journal requires recovery");
        TestAssert.True(failed.Journal!.CurrentStepIndex > 0,
            "the journal records that a step was in progress");
        TestAssert.True(failed.BlocksDestructiveWrites,
            "the failed restore blocks new destructive work");

        await env.Operations.ResumeFullRestoreAsync(session, model, true, null, None,
            TestEnvironment.Identity());
        var resumed = store.GetState();
        TestAssert.True(resumed.Status == DestructiveOperationStatus.CompletedToolReported,
            "the resume reaches a terminal state without claiming the unread boot setting was verified");
        TestAssert.Equal(resumed.Journal!.Steps.Count, resumed.Journal.CurrentStepIndex,
            "the resumed restore confirms every journal step");
        TestAssert.True(resumed.Journal.Steps.Single(s => s.Kind == "bootable-drive")
                .Verification == "tool-reported",
            "the bootable-drive step is recorded as tool-reported, not SHA-verified");
        TestAssert.False(resumed.BlocksDestructiveWrites,
            "a completed restore no longer blocks destructive work");
    }

    public static async Task FullRestoreRecoversTornGptAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        env.Process.FailWriteLabelOnce = "BackupGPT";

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
                    null, None, TestEnvironment.Identity()),
            "a failure after PrimaryGPT but before BackupGPT requires recovery");

        var store = new DestructiveOperationJournalStore(env.Paths.BackupRoot);
        var failed = store.GetState();
        TestAssert.True(failed.Status == DestructiveOperationStatus.RecoveryRequired,
            "a torn GPT transaction leaves recovery-required");
        var gptIndex = failed.Journal!.Steps.FindIndex(step => step.Kind == "gpt");
        TestAssert.True(gptIndex >= 0 && failed.Journal.CurrentStepIndex == gptIndex,
            "the journal points at the interrupted GPT step");

        // Simulate the exact torn state: the primary was written, but the backup
        // region is still the old/corrupt data and cannot be parsed as a GPT.
        var backupStart = checked((int)GptSynthetic.BackupEntriesLba * GptSynthetic.SectorSize);
        var backupBytes = 5 * GptSynthetic.SectorSize;
        Array.Clear(env.Process.GptBytes, backupStart, backupBytes);

        await env.Operations.ResumeFullRestoreAsync(session, model, true, null, None,
            TestEnvironment.Identity());

        var resumed = store.GetState();
        TestAssert.True(resumed.Status == DestructiveOperationStatus.CompletedToolReported,
            "GPT recovery resumes the restore to a terminal state");
        TestAssert.Equal(resumed.Journal!.Steps.Count, resumed.Journal.CurrentStepIndex,
            "all restore steps are confirmed after GPT recovery");
        TestAssert.False(resumed.BlocksDestructiveWrites,
            "successful GPT recovery unblocks ordinary destructive work");

        var step = resumed.Journal.Steps[gptIndex];
        var primary = env.Process.ReadVirtual(step.Lun, 0, step.SectorCount, step.SectorSize);
        var backup = env.Process.ReadVirtual(step.Lun, step.SecondaryStartSector,
            step.SecondarySectorCount, step.SectorSize);
        TestAssert.Equal(step.SourceSha256,
            Convert.ToHexString(SHA256.HashData(primary)),
            "PrimaryGPT is restored and read back");
        TestAssert.Equal(step.SecondarySha256,
            Convert.ToHexString(SHA256.HashData(backup)),
            "BackupGPT is restored and read back");
    }

    public static async Task FullFlashRollbackRestoresVerifiedBackupAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var first = manifest.Partitions[0];
        var source = Path.Combine(manifest.BackupFolder, first.File);
        var original = new DestructiveOperationJournal
        {
            OperationType = DestructiveOperationTypes.FullFlash,
            Product = manifest.Product,
            Model = model.Name,
            Memory = EdlStorage.Normalize(session.Memory),
            SectorSize = EdlStorage.SectorSize(session.Memory),
            DeviceIdentity = TestEnvironment.Identity(),
            SourceFolder = Path.Combine(env.Root, "firmware"),
            RollbackBackupFolder = manifest.BackupFolder,
            State = DestructiveOperationStates.RecoveryRequired,
            Steps =
            [
                new DestructiveOperationStep
                {
                    Id = $"partition|{first.Lun}|{first.Name}",
                    Kind = "partition",
                    Name = first.Name,
                    Lun = first.Lun,
                    StartSector = first.StartSector,
                    SectorCount = first.SectorCount,
                    SectorSize = first.SectorSize,
                    SourceFile = source,
                    SourceSizeBytes = new FileInfo(source).Length,
                    SourceSha256 = first.Sha256 ?? "",
                    Sensitive = PartitionSafetyPolicy.IsSensitive(first.Name)
                }
            ]
        };
        var store = new DestructiveOperationJournalStore(env.Paths.BackupRoot);
        store.Save(original);

        // Simulate a flash that destroyed both live GPT copies. The rollback must
        // not depend on the live GPT; it rebuilds the plan from the backup only.
        Array.Clear(env.Process.GptBytes, 0, 4096);

        var before = env.Process.Writes.Count;
        await env.Operations.RollbackInterruptedFlashAsync(session, model, true, null, None,
            TestEnvironment.Identity());

        var rolledBack = store.GetState();
        TestAssert.True(rolledBack.Status == DestructiveOperationStatus.RolledBack,
            "the interrupted full flash is marked rolled back only after verification");
        TestAssert.False(rolledBack.BlocksDestructiveWrites,
            "a verified rollback unblocks ordinary destructive work");
        TestAssert.True(env.Process.Writes.Count > before,
            "the rollback writes the backup data");

        var childStore = new DestructiveOperationJournalStore(env.Paths.BackupRoot,
            ToolboxOperations.FullFlashRollbackJournalFileName);
        var child = childStore.GetState();
        TestAssert.True(child.Status == DestructiveOperationStatus.CompletedToolReported,
            "the child rollback journal reaches a terminal state");
        TestAssert.Equal(child.Journal!.Steps.Count, child.Journal.CurrentStepIndex,
            "the rollback confirms every journal step");
        foreach (var step in child.Journal.Steps.Where(s => s.Kind == "partition"))
        {
            var actual = env.Process.ReadVirtual(step.Lun, step.StartSector,
                step.SectorCount, step.SectorSize);
            TestAssert.Equal(step.SourceSha256, Convert.ToHexString(SHA256.HashData(actual)),
                $"rollback restored {step.Name}");
        }
        foreach (var step in child.Journal.Steps.Where(s => s.Kind == "gpt"))
        {
            var primary = env.Process.ReadVirtual(step.Lun, 0, step.SectorCount, step.SectorSize);
            var backup = env.Process.ReadVirtual(step.Lun, step.SecondaryStartSector,
                step.SecondarySectorCount, step.SectorSize);
            TestAssert.Equal(step.SourceSha256, Convert.ToHexString(SHA256.HashData(primary)),
                $"rollback restored primary GPT LUN {step.Lun}");
            TestAssert.Equal(step.SecondarySha256, Convert.ToHexString(SHA256.HashData(backup)),
                $"rollback restored backup GPT LUN {step.Lun}");
        }
    }

    public static async Task FullRestoreCancellationLeavesRecoveryAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        var first = manifest.Partitions.First(p =>
            !p.Name.Contains("GPT", StringComparison.OrdinalIgnoreCase));
        env.Process.CancelAfterWriteFileName = Path.GetFileName(first.File);

        await TestAssert.ThrowsAsync<OperationCanceledException>(() =>
                env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true,
                    null, None, TestEnvironment.Identity()),
            "a restore cancelled after the first write is reported as cancellation");

        var store = new DestructiveOperationJournalStore(env.Paths.BackupRoot);
        var cancelled = store.GetState();
        TestAssert.True(cancelled.Status == DestructiveOperationStatus.RecoveryRequired,
            "a cancelled restore requires recovery");
        TestAssert.True(cancelled.BlocksDestructiveWrites,
            "a cancelled restore blocks new destructive work");
        TestAssert.True(cancelled.Journal!.Error?.Contains("cancelled",
                StringComparison.OrdinalIgnoreCase) == true,
            "the journal records the cancellation");

        await env.Operations.ResumeFullRestoreAsync(session, model, true, null, None,
            TestEnvironment.Identity());
        TestAssert.False(store.GetState().BlocksDestructiveWrites,
            "the cancelled restore can be resumed to a terminal state");
    }

    public static async Task FullRestoreResumeRejectsDifferentIdentityAsync()
    {
        using var env = new TestEnvironment();
        var (model, session, manifest) = await CreateBackupAsync(env);
        await env.Operations.RestoreAllAsync(session, manifest.BackupFolder, model, true, null,
            None, TestEnvironment.Identity());

        var journal = new DestructiveOperationJournal
        {
            OperationType = DestructiveOperationTypes.FullRestore,
            Product = manifest.Product,
            Memory = EdlStorage.Normalize(session.Memory),
            SectorSize = EdlStorage.SectorSize(session.Memory),
            DeviceIdentity = TestEnvironment.Identity(tag: "A"),
            SourceFolder = manifest.BackupFolder,
            State = DestructiveOperationStates.RecoveryRequired,
            Steps =
            [
                new DestructiveOperationStep
                {
                    Id = "partition|0|boot_b",
                    Kind = "partition",
                    Name = "boot_b",
                    Lun = 0,
                    StartSector = 1,
                    SectorCount = 1,
                    SectorSize = EdlStorage.SectorSize(session.Memory),
                    SourceFile = Path.Combine(manifest.BackupFolder, "images", "boot_b.img"),
                    SourceSizeBytes = 4096,
                    SourceSha256 = new string('A', 64)
                }
            ]
        };
        new DestructiveOperationJournalStore(env.Paths.BackupRoot).Save(journal);

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.ResumeFullRestoreAsync(session, model, true, null, None,
                    TestEnvironment.Identity(tag: "B")),
            "a resume on a different physical device is refused");
    }

    private static async Task<(ToolboxModel Model, EdlSession Session, FullBackupManifest Manifest)>
        CreateBackupAsync(TestEnvironment env)
    {
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        env.Process.GptLun = 0;
        var manifest = await env.Operations.BackupAllAsync(
            session, model, "b", includeUserData: false, null, None, TestEnvironment.Identity());
        TestAssert.True(manifest.IsComplete, "the test full backup is complete");
        TestAssert.Equal(manifest.Partitions.Count, manifest.ExpectedPartitions,
            "the test full backup covers every recorded partition");
        return (model, session, manifest);
    }

    private static async Task ValidateFlashAsync(TestEnvironment env, ToolboxModel model,
        EdlSession session, FullBackupManifest manifest)
    {
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        await env.Operations.ValidateFullBackupForFlashAsync(
            manifest, model.Product, session.Memory, tables, None, TestEnvironment.Identity());
    }

    private static void AssertNoWriteHappened(TestEnvironment env, string what)
    {
        TestAssert.Equal(0, env.Process.Writes.Count,
            what + ": no EDL write may happen before the full-flash preflight passes");
        TestAssert.True(
            env.Operations.GetPartitionWriteJournalState().Status == PartitionWriteJournalStatus.Missing,
            what + ": preflight must not create a write journal");
    }

    private static void SaveManifest(FullBackupManifest manifest)
    {
        File.WriteAllText(Path.Combine(manifest.BackupFolder, "backup.json"),
            JsonSerializer.Serialize(manifest, ManifestJson));
    }

    private static TestEnvironment NewJournalEnvironment() => new(GptSynthetic.Create(
        ("init_boot_b", 1000, 1255),
        ("frp", 600, 727),
        ("misc", 760, 761)));

    private static async Task<string> WriteBootImageAsync(TestEnvironment env, int size, byte fill)
    {
        var path = Path.Combine(env.Root, "boot-" + Guid.NewGuid().ToString("N") + ".img");
        var bytes = new byte[size];
        bytes.AsSpan().Fill(fill);
        "ANDROID!"u8.CopyTo(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private static void CreateJunction(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        catch (Exception)
        {
            // Fall back to an NTFS junction, which does not need Developer Mode.
        }

        var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)
                            ?? throw new InvalidOperationException("Could not start cmd.exe for the junction test.");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
            throw new InvalidOperationException(
                "Could not create a junction for the reparse-point test: " + error);
    }
}
