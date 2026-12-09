using System.IO;
using System.Text.Json;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public static class SafetyIdentityJournalTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static Task PolicyClassificationAsync()
    {
        TestAssert.True(PartitionSafetyPolicy.Classify("boot_a") == PartitionRiskClass.BootChain,
            "boot_a is a boot-chain partition");
        TestAssert.True(PartitionSafetyPolicy.Classify("xbl_config") == PartitionRiskClass.BootChain,
            "xbl_config is a boot-chain partition");
        TestAssert.True(PartitionSafetyPolicy.Classify("system_a") == PartitionRiskClass.Normal,
            "system_a is an ordinary OS partition");
        TestAssert.True(PartitionSafetyPolicy.Classify("vendor") == PartitionRiskClass.Normal,
            "vendor is an ordinary OS partition");
        TestAssert.True(PartitionSafetyPolicy.Classify("persist") == PartitionRiskClass.DeviceSpecific,
            "persist is device-specific");
        TestAssert.True(PartitionSafetyPolicy.Classify("modemst1") == PartitionRiskClass.DeviceSpecific,
            "modemst1 is device-specific");
        TestAssert.True(PartitionSafetyPolicy.Classify("modemst2") == PartitionRiskClass.DeviceSpecific,
            "modemst2 belongs to the modemst family");
        TestAssert.True(PartitionSafetyPolicy.Classify("efs") == PartitionRiskClass.DeviceSpecific,
            "efs is device-specific");
        TestAssert.True(PartitionSafetyPolicy.Classify("efs2") == PartitionRiskClass.DeviceSpecific,
            "efs2 belongs to the efs family");
        TestAssert.True(PartitionSafetyPolicy.Classify("nvdata") == PartitionRiskClass.DeviceSpecific,
            "nvdata belongs to the nv family");
        TestAssert.True(PartitionSafetyPolicy.Classify("protect1") == PartitionRiskClass.DeviceSpecific,
            "protect1 is device-specific");
        TestAssert.True(PartitionSafetyPolicy.Classify("aboot_a") == PartitionRiskClass.BootChain,
            "aboot is a boot-chain partition");
        TestAssert.True(PartitionSafetyPolicy.Classify("xbl_ramdump") == PartitionRiskClass.BootChain,
            "the xbl family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("abl_a") == PartitionRiskClass.BootChain,
            "the abl family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("tz_a") == PartitionRiskClass.BootChain,
            "the tz family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("hyp_a") == PartitionRiskClass.BootChain,
            "the hyp family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("rpm_a") == PartitionRiskClass.BootChain,
            "the rpm family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("devcfg_a") == PartitionRiskClass.BootChain,
            "the devcfg family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("keymaster_a") == PartitionRiskClass.BootChain,
            "the keymaster family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("cmnlib64_a") == PartitionRiskClass.BootChain,
            "the cmnlib family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("uefisecapp_a") == PartitionRiskClass.BootChain,
            "the uefisecapp family is boot-chain");
        TestAssert.True(PartitionSafetyPolicy.Classify("PrimaryGPT") == PartitionRiskClass.GptMetadata,
            "PrimaryGPT is GPT metadata");
        TestAssert.False(PartitionSafetyPolicy.RequiresFullSizeImage("system"),
            "an ordinary OS partition may use a partial-size image");
        TestAssert.True(PartitionSafetyPolicy.RequiresFullSizeImage("boot_a"),
            "a boot-chain partition requires a full-size image");
        TestAssert.True(PartitionSafetyPolicy.RequiresDeviceIdentity("persist"),
            "a device-specific partition requires a verified identity");
        TestAssert.False(PartitionSafetyPolicy.RequiresDeviceIdentity("boot"),
            "a boot-chain partition does not require a serial identity by itself");
        return Task.CompletedTask;
    }

    public static Task DeviceIdentityStabilityAsync()
    {
        var containerA = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D");
        var containerB = Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("D");
        var portA = new PortInfo
        {
            Name = "COM7", IsDiag = true, HasComPort = true, ContainerId = containerA
        };
        var snapA = new DeviceSnapshot
        {
            Mode = DeviceMode.Adb, Serial = "SERIAL-A", Product = "NX769J", Ports = [portA]
        };
        var snapSame = new DeviceSnapshot
        {
            Mode = DeviceMode.Adb, Serial = "SERIAL-A", Product = "NX769J",
            Ports = [new PortInfo
            {
                Name = "COM9", IsDiag = true, HasComPort = true, ContainerId = containerB
            }]
        };
        var snapOther = new DeviceSnapshot
        {
            Mode = DeviceMode.Adb, Serial = "SERIAL-B", Product = "NX769J", Ports = [portA]
        };

        var identityA = DeviceIdentityService.FromSnapshot(snapA)
                        ?? throw new InvalidOperationException("identity A");
        var identitySame = DeviceIdentityService.FromSnapshot(snapSame)
                           ?? throw new InvalidOperationException("identity same");
        var identityOther = DeviceIdentityService.FromSnapshot(snapOther)
                            ?? throw new InvalidOperationException("identity other");

        TestAssert.True(identityA.TokenSha256.Length == 64, "the serial token is a SHA-256");
        TestAssert.True(identityA.UsbContainerSha256.Length == 64,
            "the USB container is recorded as a separate SHA-256");
        TestAssert.True(DeviceIdentityService.IsSameVerifiedDevice(identityA, identitySame),
            "the serial token stays stable across a different USB container");
        TestAssert.False(DeviceIdentityService.IsSameVerifiedDevice(identityA, identityOther),
            "a different physical phone is never treated as the same device");
        TestAssert.True(DeviceIdentityService.Validate(identityA) is null,
            "a verified identity validates");

        var edlA = DeviceIdentityService.CombineWithEdl(null, portA)
                   ?? throw new InvalidOperationException("EDL identity A");
        var edlB = DeviceIdentityService.CombineWithEdl(null,
            new PortInfo
            {
                Name = "USB 9008", IsEdl = true, HasComPort = true, ContainerId = containerB
            }) ?? throw new InvalidOperationException("EDL identity B");
        TestAssert.True(DeviceIdentityService.IsSameVerifiedDevice(edlA, edlA),
            "the same EDL container matches");
        TestAssert.False(DeviceIdentityService.IsSameVerifiedDevice(edlA, edlB),
            "a different EDL container is rejected when no serial exists");

        var unverified = new DestructiveOperationIdentity
        {
            SchemeVersion = DeviceIdentityService.CurrentSchemeVersion,
            TokenSha256 = new string('A', 64),
            Source = "test",
            Confidence = "unverified",
            Verified = false,
            Product = "NX769J"
        };
        TestAssert.True(DeviceIdentityService.Validate(unverified) is not null,
            "an explicitly unverified identity is rejected");
        return Task.CompletedTask;
    }

    public static Task SerialAndContainerAmbiguityAsync()
    {
        TestAssert.True(DeviceIdentityService.IsPlaceholderSerial("0123456789ABCDEF"),
            "a well-known placeholder serial is rejected");
        TestAssert.True(DeviceIdentityService.IsPlaceholderSerial("000000000000"),
            "an all-zero serial is rejected");
        TestAssert.True(DeviceIdentityService.IsPlaceholderSerial("emulator-5554"),
            "an emulator serial is rejected");
        TestAssert.False(DeviceIdentityService.IsPlaceholderSerial("NX769J20260101"),
            "a normal serial is not treated as a placeholder");

        var generic = new DeviceSnapshot
        {
            Mode = DeviceMode.Adb, Serial = "0123456789ABCDEF", Product = "NX769J"
        };
        TestAssert.True(DeviceIdentityService.FromSnapshot(generic) is null,
            "a generic serial alone does not create a verified identity");
        TestAssert.Throws<ArgumentException>(() =>
                DeviceIdentityService.FromSerial("NX769J", "1234567890", null),
            "constructing a serial identity from a placeholder is refused");

        var containerA = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D");
        var containerB = Guid.Parse("22222222-2222-2222-2222-222222222222").ToString("D");
        var conflicting = new DeviceSnapshot
        {
            Mode = DeviceMode.Adb,
            Serial = "SERIAL-A",
            Product = "NX769J",
            Ports =
            [
                new PortInfo
                {
                    Name = "COM7", IsDiag = true, HasComPort = true, ContainerId = containerA
                },
                new PortInfo
                {
                    Name = "COM8", IsDiag = true, HasComPort = true, ContainerId = containerB
                }
            ]
        };
        TestAssert.True(DeviceIdentityService.FromSnapshot(conflicting) is null,
            "two conflicting containers in the same USB mode are not ignored");
        return Task.CompletedTask;
    }

    public static Task DestructiveJournalLifecycleAsync()
    {
        using var env = new TestEnvironment();
        var store = new DestructiveOperationJournalStore(env.Paths.BackupRoot);
        var journal = NewJournal(TestEnvironment.Identity());

        store.Save(journal);
        var prepared = store.GetState();
        TestAssert.True(prepared.Status == DestructiveOperationStatus.Prepared,
            "a new journal starts prepared");
        TestAssert.False(prepared.BlocksDestructiveWrites,
            "a prepared journal did not write anything and does not block");

        journal.State = DestructiveOperationStates.WriteStarted;
        journal.CurrentStepIndex = 1;
        journal.LastConfirmedStepIndex = 0;
        store.Save(journal);
        TestAssert.True(store.GetState().BlocksDestructiveWrites,
            "write-started blocks destructive work");
        TestAssert.Throws<InvalidOperationException>(() => env.Operations.EnsureNoDestructiveRecovery(),
            "the operations guard sees the in-progress journal");

        journal.State = DestructiveOperationStates.CompletedToolReported;
        journal.CurrentStepIndex = journal.Steps.Count;
        journal.LastConfirmedStepIndex = journal.Steps.Count - 1;
        store.Save(journal);
        var toolReported = store.GetState();
        TestAssert.True(toolReported.Status == DestructiveOperationStatus.CompletedToolReported,
            "a full flash ends at completed-tool-reported");
        TestAssert.False(toolReported.BlocksDestructiveWrites,
            "a completed tool report does not block");

        journal.State = DestructiveOperationStates.RecoveryRequired;
        journal.Error = "simulated failure";
        store.Save(journal);
        TestAssert.True(store.GetState().BlocksDestructiveWrites,
            "recovery-required blocks destructive work");

        journal.State = DestructiveOperationStates.Verified;
        journal.Error = null;
        store.Save(journal);
        TestAssert.True(store.GetState().Status == DestructiveOperationStatus.Verified,
            "a verified restore reaches its terminal state");
        TestAssert.False(store.GetState().BlocksDestructiveWrites,
            "a verified restore does not block");

        journal.FormatVersion = 99;
        TestAssert.Throws<InvalidDataException>(() => store.Save(journal),
            "an unknown journal format cannot be saved");

        File.WriteAllText(store.JournalPath, "{}");
        TestAssert.True(store.GetState().Status == DestructiveOperationStatus.Corrupt,
            "a malformed journal is reported as corrupt");
        TestAssert.Throws<InvalidOperationException>(() => env.Operations.EnsureNoDestructiveRecovery(),
            "a corrupt journal blocks destructive work");
        return Task.CompletedTask;
    }

    public static Task FindLatestBackupRequiresSameDeviceAsync()
    {
        using var env = new TestEnvironment();
        var folderA = Path.Combine(env.Paths.BackupRoot, "backup-a");
        var folderB = Path.Combine(env.Paths.BackupRoot, "backup-b");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);
        var identityA = TestEnvironment.Identity(tag: "A");
        var identityB = TestEnvironment.Identity(tag: "B");
        WriteManifest(folderA, identityA, "2026-01-01T00:00:00+00:00");
        WriteManifest(folderB, identityB, "2026-01-02T00:00:00+00:00");

        var forA = env.Operations.FindLatestCompleteBackup("NX769J", EdlStorage.Ufs, identityA);
        TestAssert.Equal(folderA, forA?.BackupFolder,
            "the newest backup from the same phone is selected");
        var forB = env.Operations.FindLatestCompleteBackup("NX769J", EdlStorage.Ufs, identityB);
        TestAssert.Equal(folderB, forB?.BackupFolder,
            "the other phone selects its own backup");
        TestAssert.True(env.Operations.FindLatestCompleteBackup("NX769J", EdlStorage.Ufs,
                TestEnvironment.Identity(tag: "C")) is null,
            "a backup is never selected by product and memory alone");

        var manifestA = ToolboxOperations.LoadBackupManifest(folderA)!;
        manifestA.FormatVersion = FullBackupManifest.CurrentFormatVersion - 1;
        File.WriteAllText(Path.Combine(folderA, "backup.json"),
            JsonSerializer.Serialize(manifestA, JsonOptions));
        TestAssert.True(env.Operations.FindLatestCompleteBackup("NX769J", EdlStorage.Ufs, identityA) is null,
            "an old-format backup is not treated as a same-device rollback point");
        return Task.CompletedTask;
    }

    private static DestructiveOperationJournal NewJournal(DestructiveOperationIdentity identity) => new()
    {
        OperationType = DestructiveOperationTypes.FullRestore,
        Product = "NX769J",
        Model = "RedMagic 9",
        Memory = EdlStorage.Ufs,
        SectorSize = EdlStorage.SectorSize(EdlStorage.Ufs),
        DeviceIdentity = identity,
        SourceFolder = Path.GetTempPath(),
        State = DestructiveOperationStates.Prepared,
        Steps =
        [
            new DestructiveOperationStep
            {
                Id = "partition|0|boot_a", Kind = "partition", Name = "boot_a", Lun = 0,
                StartSector = 1, SectorCount = 1, SectorSize = 4096,
                SourceFile = "boot_a.img", SourceSizeBytes = 4096,
                SourceSha256 = new string('A', 64)
            },
            new DestructiveOperationStep
            {
                Id = "gpt|0", Kind = "gpt", Name = "GPT LUN 0", Lun = 0,
                StartSector = 0, SectorCount = 1, SectorSize = 4096,
                SourceFile = "gpt_main0.bin", SourceSizeBytes = 4096,
                SourceSha256 = new string('B', 64),
                SecondarySourceFile = "gpt_backup0.bin", SecondarySizeBytes = 4096,
                SecondarySha256 = new string('C', 64), SecondaryStartSector = 100,
                SecondarySectorCount = 1
            }
        ]
    };

    private static void WriteManifest(string folder, DestructiveOperationIdentity identity,
        string created)
    {
        var manifest = new FullBackupManifest
        {
            IsComplete = true,
            Product = "NX769J",
            Name = "RedMagic 9",
            Memory = EdlStorage.Ufs,
            Slot = "b",
            BackupFolder = folder,
            DeviceIdentity = identity,
            Created = created,
            ExpectedPartitions = 0,
            Partitions = []
        };
        File.WriteAllText(Path.Combine(folder, "backup.json"),
            JsonSerializer.Serialize(manifest, JsonOptions));
    }
}
