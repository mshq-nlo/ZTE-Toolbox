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

    private static async Task<(ToolboxModel Model, EdlSession Session, FullBackupManifest Manifest)>
        CreateBackupAsync(TestEnvironment env)
    {
        var model = env.LoadRedMagic9();
        var session = env.NewSession();
        env.Process.GptLun = 0;
        var manifest = await env.Operations.BackupAllAsync(
            session, model, "b", includeUserData: false, null, None);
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
            manifest, model.Product, session.Memory, tables, None);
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
