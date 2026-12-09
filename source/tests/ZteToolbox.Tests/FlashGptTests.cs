using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml.Linq;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

/// <summary>
/// Regression tests for P0-2/P0-3/P2-2: BackupGPT symbolic offsets, GPT image
/// integrity, XML-vs-GPT agreement and reparse-point-safe firmware paths.
/// </summary>
public static class FlashGptTests
{
    private const int UfsSectorSize = 4096;
    private const int UfsPrimarySectors = 6;
    private const int UfsBackupStart = 4091;
    private const int UfsBackupSectors = 5;

    public static async Task BackupGptUfsSymbolicOffsetAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "ufs-offsets");

        var badOffset = CreateUfsPackage(root, "bad-offset", disk, "NUM_DISK_SECTORS-1.", 5);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(FlashXmlPlanner.Build(badOffset, EdlStorage.Ufs, requireAllLuns: false)),
            "UFS BackupGPT NUM_DISK_SECTORS-1 with count 5 must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for UFS offset 1");

        var badZero = CreateUfsPackage(root, "bad-zero", disk, "NUM_DISK_SECTORS-0.", 5);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(FlashXmlPlanner.Build(badZero, EdlStorage.Ufs, requireAllLuns: false)),
            "UFS BackupGPT zero offset must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for UFS offset 0");

        var badCount = CreateUfsPackage(root, "bad-count", disk, "NUM_DISK_SECTORS-4.", 4);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(FlashXmlPlanner.Build(badCount, EdlStorage.Ufs, requireAllLuns: false)),
            "UFS BackupGPT count 4 must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for UFS count 4");

        var good = CreateUfsPackage(root, "good", disk, "NUM_DISK_SECTORS-5.", 5);
        var plan = FlashXmlPlanner.Build(good, EdlStorage.Ufs, requireAllLuns: false);
        plan.ValidateAgainstGpt(LiveTables(disk, UfsSectorSize, UfsBackupSectors), EdlStorage.Ufs);
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a valid UFS package");
    }

    public static async Task BackupGptEmmcSymbolicOffsetAsync()
    {
        using var env = new TestEnvironment();
        var root = NewFolder(env.Root, "emmc-offsets");
        var (liveDisk, primary, backup) = CreateEmmcDisk();

        var bad = CreateEmmcPackage(root, "bad-offset", primary, backup, "NUM_DISK_SECTORS-5.", 33);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(FlashXmlPlanner.Build(bad, EdlStorage.Emmc, requireAllLuns: false)),
            "eMMC BackupGPT NUM_DISK_SECTORS-5 with count 33 must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for eMMC offset 5");

        var good = CreateEmmcPackage(root, "good", primary, backup, "NUM_DISK_SECTORS-33.", 33);
        var plan = FlashXmlPlanner.Build(good, EdlStorage.Emmc, requireAllLuns: false);
        plan.ValidateAgainstGpt(LiveTables(liveDisk, 512, 33), EdlStorage.Emmc);
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a valid eMMC package");
    }

    public static async Task BackupGptTableGeometryAsync()
    {
        using var env = new TestEnvironment();
        var root = NewFolder(env.Root, "table-geometry");
        // A structurally valid GPT with 32 entries has a 2-sector backup GPT.
        // Build accepts it for an unknown storage type, but the live UFS geometry
        // (5 backup sectors) must reject the XML command before any write.
        var (paddedDisk, primary, backup, bootImage) = CreateSmallEntryDisk();
        var folder = CreateUfsPackage(root, "small-entry", paddedDisk,
            "NUM_DISK_SECTORS-2.", 2, primary, backup);
        File.WriteAllBytes(Path.Combine(folder, "boot.img"), bootImage);

        var plan = FlashXmlPlanner.Build(folder, EdlStorage.Auto, requireAllLuns: false);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () =>
            {
                plan.ValidateAgainstGpt(LiveTables(paddedDisk, UfsSectorSize, UfsBackupSectors),
                    EdlStorage.Ufs);
                return Task.CompletedTask;
            },
            "BackupGPT count must equal the live backup GPT sector count");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a backup GPT geometry mismatch");
    }

    public static async Task GptImageSizesAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "gpt-sizes");

        foreach (var (name, mutate) in new (string, Action<string>)[]
                 {
                     ("empty", path => File.WriteAllBytes(path, [])),
                     ("truncated", path => File.WriteAllBytes(path,
                         File.ReadAllBytes(path).AsSpan(0, UfsPrimarySectors * UfsSectorSize - 1).ToArray())),
                     ("oversized", path => File.WriteAllBytes(path,
                         File.ReadAllBytes(path).Concat(new byte[] { 0 }).ToArray()))
                 })
        {
            var folder = CreateUfsPackage(root, name, disk, "NUM_DISK_SECTORS-5.", 5);
            mutate(Path.Combine(folder, "gpt_main0.bin"));
            await TestAssert.ThrowsAsync<InvalidDataException>(
                () => Task.FromResult(FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false)),
                name + " PrimaryGPT image must be rejected");
            TestAssert.Equal(0, env.Process.Writes.Count, "no writes for " + name + " GPT image");
        }
    }

    public static async Task GptImageCrcAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "gpt-crc");

        var badHeader = CreateUfsPackage(root, "header-crc", disk, "NUM_DISK_SECTORS-5.", 5);
        var headerPath = Path.Combine(badHeader, "gpt_main0.bin");
        var headerBytes = File.ReadAllBytes(headerPath);
        headerBytes[UfsSectorSize + 56] ^= 0xFF; // disk GUID is covered by the header CRC
        File.WriteAllBytes(headerPath, headerBytes);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => Task.FromResult(FlashXmlPlanner.Build(badHeader, EdlStorage.Ufs, requireAllLuns: false)),
            "a GPT image with a bad header CRC must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a bad header CRC");

        var badEntries = CreateUfsPackage(root, "entries-crc", disk, "NUM_DISK_SECTORS-5.", 5);
        var entriesPath = Path.Combine(badEntries, "gpt_main0.bin");
        var entriesBytes = File.ReadAllBytes(entriesPath);
        entriesBytes[2 * UfsSectorSize + 56] ^= 0xFF; // corrupt a partition name byte
        File.WriteAllBytes(entriesPath, entriesBytes);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => Task.FromResult(FlashXmlPlanner.Build(badEntries, EdlStorage.Ufs, requireAllLuns: false)),
            "a GPT image with a bad partition entry CRC must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a bad entries CRC");
    }

    public static async Task GptPrimaryBackupMismatchAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var other = GptSynthetic.Create(("boot_b", 1000, 1255));
        var root = NewFolder(env.Root, "gpt-mismatch");
        var folder = CreateUfsPackage(root, "mismatch", disk, "NUM_DISK_SECTORS-5.", 5);
        File.WriteAllBytes(Path.Combine(folder, "gpt_backup0.bin"),
            other.AsSpan(UfsBackupStart * UfsSectorSize, UfsBackupSectors * UfsSectorSize).ToArray());

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => Task.FromResult(FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false)),
            "primary and backup GPT images with different layouts must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a primary/backup GPT mismatch");
    }

    public static async Task FullFlashJournalUsesXmlRangesAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "xml-journal");
        var folder = CreateUfsPackage(root, "package", disk, "NUM_DISK_SECTORS-5.", 5,
            bootStart: 1100, bootCount: 100);
        var plan = FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false);
        File.WriteAllBytes(Path.Combine(folder, "boot.img"),
            SparseRaw(UfsSectorSize, new byte[UfsSectorSize]));

        var hashes = await plan.ComputeImageHashesAsync(CancellationToken.None,
            LiveTables(disk, UfsSectorSize, UfsBackupSectors));
        var boot = hashes.Single(h => h.Label.Equals("boot_b", StringComparison.Ordinal));
        TestAssert.Equal(1100UL, boot.StartSector,
            "the journal uses the XML start_sector, not zero");
        TestAssert.Equal(100UL, boot.SectorCount,
            "the journal uses the XML num_partition_sectors, not the image length");
        TestAssert.Equal(UfsSectorSize, boot.SectorSize,
            "the journal keeps the XML sector size");
        TestAssert.True(boot.Sparse, "the journal records the sparse flag");
        var gpt = hashes.Single(h => h.Label.Equals("PrimaryGPT", StringComparison.Ordinal));
        TestAssert.Equal(0UL, gpt.StartSector, "the GPT program keeps its real XML start");
        TestAssert.Equal((ulong)UfsPrimarySectors, gpt.SectorCount,
            "the GPT program keeps its real XML sector count");
        var backupGpt = hashes.Single(h => h.Label.Equals("BackupGPT", StringComparison.Ordinal));
        TestAssert.True(backupGpt.SymbolicStart,
            "the journal records that BackupGPT used a symbolic start_sector");
        TestAssert.Equal((ulong)UfsBackupStart, backupGpt.StartSector,
            "the symbolic BackupGPT start is resolved against the live GPT before journaling");
    }

    public static async Task XmlProgramMustMatchGptAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "xml-gpt");
        var folder = CreateUfsPackage(root, "package", disk, "NUM_DISK_SECTORS-5.", 5,
            bootStart: 1100, bootCount: 100);
        File.WriteAllBytes(Path.Combine(folder, "boot.img"), new byte[4096]);

        var plan = FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false);
        var live = LiveTables(disk, UfsSectorSize, UfsBackupSectors,
            ("boot_b", 1100, 100));
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () =>
            {
                plan.ValidateAgainstGpt(live, EdlStorage.Ufs);
                return Task.CompletedTask;
            },
            "an XML range that the package GPT does not declare must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for an XML/package GPT mismatch");
    }

    public static async Task MultipleXmlAndEraseAsync()
    {
        using var env = new TestEnvironment();
        var disk = GptSynthetic.CreateDefault();
        var root = NewFolder(env.Root, "multi-xml");
        var folder = CreateUfsPackage(root, "package", disk, "NUM_DISK_SECTORS-5.", 5);

        var first = XDocument.Load(Path.Combine(folder, "rawprogram0.xml"));
        first.Root!.Add(new XElement("program",
            new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
            new XAttribute("filename", "boot.img"),
            new XAttribute("label", "boot_a"),
            new XAttribute("physical_partition_number", 0),
            new XAttribute("start_sector", 20),
            new XAttribute("num_partition_sectors", 256)));
        first.Save(Path.Combine(folder, "rawprogram0.xml"));

        File.WriteAllText(Path.Combine(folder, "rawprogram1.xml"),
            new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
                    new XAttribute("filename", "boot.img"),
                    new XAttribute("label", "boot_b"),
                    new XAttribute("physical_partition_number", 1),
                    new XAttribute("start_sector", 1100),
                    new XAttribute("num_partition_sectors", 100)))).ToString());

        var plan = FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false);
        TestAssert.Equal(2, plan.Files.Count, "both rawprogram XML files are selected");
        TestAssert.Equal("rawprogram0.xml,rawprogram1.xml", plan.SendXmlArgument,
            "the Firehose argument lists every selected XML file");

        var hashes = await plan.ComputeImageHashesAsync(CancellationToken.None);
        TestAssert.Equal(5, hashes.Count, "every program entry is journaled");
        TestAssert.Equal(2, hashes.Count(h => h.Label.Equals("boot_b", StringComparison.Ordinal)),
            "the same image referenced by two programs is journaled twice");
        TestAssert.True(hashes.Any(h => h.Lun == 1 && h.SectorSize == UfsSectorSize),
            "the second LUN keeps its own sector geometry");

        var second = XDocument.Load(Path.Combine(folder, "rawprogram1.xml"));
        second.Root!.Add(new XElement("erase", new XAttribute("label", "boot_b")));
        second.Save(Path.Combine(folder, "rawprogram1.xml"));
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => Task.FromResult(FlashXmlPlanner.Build(folder, EdlStorage.Ufs, requireAllLuns: false)),
            "an <erase> element must refuse the whole package before any write");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a package containing <erase>");
    }

    public static async Task FirmwareSymlinkEscapeAsync()
    {
        using var env = new TestEnvironment();
        var firmware = NewFolder(env.Root, "firmware");
        var outside = NewFolder(env.Root, "outside");
        File.WriteAllBytes(Path.Combine(outside, "boot.img"), new byte[4096]);
        CreateDirectoryLink(Path.Combine(firmware, "linked"), outside);
        File.WriteAllText(Path.Combine(firmware, "rawprogram0.xml"),
            new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
                    new XAttribute("filename", "linked/boot.img"),
                    new XAttribute("label", "boot_b"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", 1)))).ToString());

        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => Task.FromResult(FlashXmlPlanner.Build(firmware, EdlStorage.Ufs, requireAllLuns: false)),
            "a firmware image reached through a symlink outside the package must be rejected");
        TestAssert.Equal(0, env.Process.Writes.Count, "no writes for a symlink escape");
    }

    private static byte[] SparseRaw(int blockSize, byte[] data)
    {
        if (data.Length == 0 || data.Length % blockSize != 0)
            throw new ArgumentException("Sparse data must be a non-empty multiple of the block size.");
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write(0xED26FF3Au);
        writer.Write((ushort)1);
        writer.Write((ushort)0);
        writer.Write((ushort)28);
        writer.Write((ushort)12);
        writer.Write((uint)blockSize);
        writer.Write((uint)(data.Length / blockSize));
        writer.Write(1u);
        writer.Write(0u);
        writer.Write((ushort)0xCAC1);
        writer.Write((ushort)0);
        writer.Write((uint)(data.Length / blockSize));
        writer.Write((uint)(12 + data.Length));
        writer.Write(data);
        return memory.ToArray();
    }

    private static string CreateUfsPackage(string parent, string name, byte[] disk,
        string backupStartText, ulong backupCount, byte[]? primaryImage = null, byte[]? backupImage = null,
        ulong bootStart = 1000, ulong bootCount = 256)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "gpt_main0.bin"),
            primaryImage ?? disk.AsSpan(0, UfsPrimarySectors * UfsSectorSize).ToArray());
        File.WriteAllBytes(Path.Combine(folder, "gpt_backup0.bin"),
            backupImage ?? disk.AsSpan(UfsBackupStart * UfsSectorSize,
                UfsBackupSectors * UfsSectorSize).ToArray());
        File.WriteAllBytes(Path.Combine(folder, "boot.img"), new byte[4096]);
        File.WriteAllText(Path.Combine(folder, "rawprogram0.xml"),
            new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
                    new XAttribute("filename", "gpt_main0.bin"),
                    new XAttribute("label", "PrimaryGPT"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", UfsPrimarySectors)),
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
                    new XAttribute("filename", "gpt_backup0.bin"),
                    new XAttribute("label", "BackupGPT"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", backupStartText),
                    new XAttribute("num_partition_sectors", backupCount)),
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", UfsSectorSize),
                    new XAttribute("filename", "boot.img"),
                    new XAttribute("label", "boot_b"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", bootStart),
                    new XAttribute("num_partition_sectors", bootCount)))).ToString());
        return folder;
    }

    private static string CreateEmmcPackage(string parent, string name, byte[] primary,
        byte[] backup, string backupStartText, ulong backupCount)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "gpt_main0.bin"), primary);
        File.WriteAllBytes(Path.Combine(folder, "gpt_backup0.bin"), backup);
        File.WriteAllText(Path.Combine(folder, "rawprogram0.xml"),
            new XDocument(new XElement("data",
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", 512),
                    new XAttribute("filename", "gpt_main0.bin"),
                    new XAttribute("label", "PrimaryGPT"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", 0),
                    new XAttribute("num_partition_sectors", 34)),
                new XElement("program",
                    new XAttribute("SECTOR_SIZE_IN_BYTES", 512),
                    new XAttribute("filename", "gpt_backup0.bin"),
                    new XAttribute("label", "BackupGPT"),
                    new XAttribute("physical_partition_number", 0),
                    new XAttribute("start_sector", backupStartText),
                    new XAttribute("num_partition_sectors", backupCount)))).ToString());
        return folder;
    }

    private static List<PartitionTable> LiveTables(byte[] disk, int sectorSize, ulong backupSectors,
        params (string Name, ulong Start, ulong Count)[] overrides)
    {
        var partitions = GptParser.Parse(disk, sectorSize, 0)
            .Select(p => new PartitionLocation(p.Name, 0, p.FirstLba, p.SectorCount, sectorSize))
            .ToList();
        foreach (var (name, start, count) in overrides)
        {
            var index = partitions.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new InvalidOperationException("Missing live partition " + name);
            partitions[index] = new PartitionLocation(name, 0, start, count, sectorSize);
        }

        var lastLba = GptParser.ReadAlternateLba(disk, sectorSize);
        var backupStart = lastLba + 1 - backupSectors;
        return [new PartitionTable(0, "gpt_main0.bin", "gpt_backup0.bin",
            backupStart, backupSectors, partitions)];
    }

    private static (byte[] Disk, byte[] Primary, byte[] Backup) CreateEmmcDisk()
    {
        const int sectorSize = 512;
        const int sectors = 4096;
        const int entryCount = 128;
        const int entrySize = 128;
        const int entriesLength = entryCount * entrySize;
        const int primarySectors = 34;
        const int backupSectors = 33;
        var data = new byte[sectors * sectorSize];
        var partitions = new[] { ("boot_a", 100UL, 199UL), ("frp", 300UL, 399UL) };
        for (var i = 0; i < partitions.Length; i++)
            WriteEntry(data, 2 * sectorSize + i * entrySize, i, partitions[i].Item1,
                partitions[i].Item2, partitions[i].Item3);
        var entriesCrc = GptSynthetic.Crc32(data.AsSpan(2 * sectorSize, entriesLength));
        WriteHeader(data, sectorSize, currentLba: 1, alternateLba: 4095, firstUsable: 34,
            lastUsable: 4062, entryLba: 2, entryCount, entrySize, entriesCrc);
        WriteHeader(data, 4095 * sectorSize, currentLba: 4095, alternateLba: 1, firstUsable: 34,
            lastUsable: 4062, entryLba: 4063, entryCount, entrySize, entriesCrc);
        Buffer.BlockCopy(data, 2 * sectorSize, data, 4063 * sectorSize, entriesLength);
        return (data,
            data.AsSpan(0, primarySectors * sectorSize).ToArray(),
            data.AsSpan(4063 * sectorSize, backupSectors * sectorSize).ToArray());
    }

    private static (byte[] Disk, byte[] Primary, byte[] Backup, byte[] Boot) CreateSmallEntryDisk()
    {
        const int sectorSize = UfsSectorSize;
        const int sectors = 4096;
        const int entryCount = 32;
        const int entrySize = 128;
        const int entriesLength = entryCount * entrySize;
        var data = new byte[sectors * sectorSize];
        WriteEntry(data, 2 * sectorSize, 0, "boot_b", 1000, 1255);
        var entriesCrc = GptSynthetic.Crc32(data.AsSpan(2 * sectorSize, entriesLength));
        WriteHeader(data, sectorSize, currentLba: 1, alternateLba: 4095, firstUsable: 3,
            lastUsable: 4093, entryLba: 2, entryCount, entrySize, entriesCrc);
        WriteHeader(data, 4095 * sectorSize, currentLba: 4095, alternateLba: 1, firstUsable: 3,
            lastUsable: 4093, entryLba: 4094, entryCount, entrySize, entriesCrc);
        Buffer.BlockCopy(data, 2 * sectorSize, data, 4094 * sectorSize, entriesLength);
        var primary = new byte[UfsPrimarySectors * sectorSize];
        Buffer.BlockCopy(data, 0, primary, 0, 3 * sectorSize);
        var boot = new byte[(int)(256 * sectorSize)];
        return (data, primary,
            data.AsSpan(4094 * sectorSize, 2 * sectorSize).ToArray(), boot);
    }

    private static void WriteEntry(byte[] data, int offset, int index, string name,
        ulong first, ulong last)
    {
        var entry = data.AsSpan(offset, 128);
        entry.Clear();
        var type = new Guid($"00000000-0000-0000-0000-{index + 1:D12}");
        var unique = new Guid($"11111111-2222-3333-4444-{index + 1:D12}");
        type.TryWriteBytes(entry[..16]);
        unique.TryWriteBytes(entry.Slice(16, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32, 8), first);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(40, 8), last);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48, 8), 0);
        var nameBytes = Encoding.Unicode.GetBytes(name);
        nameBytes.AsSpan(0, Math.Min(nameBytes.Length, 72)).CopyTo(entry.Slice(56, 72));
    }

    private static void WriteHeader(byte[] data, int offset, ulong currentLba, ulong alternateLba,
        ulong firstUsable, ulong lastUsable, ulong entryLba, uint entryCount, uint entrySize,
        uint entriesCrc)
    {
        var header = data.AsSpan(offset, 92);
        header.Clear();
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12, 4), 92);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(24, 8), currentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(32, 8), alternateLba);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(40, 8), firstUsable);
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(48, 8), lastUsable);
        new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee").TryWriteBytes(header.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(header.Slice(72, 8), entryLba);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80, 4), entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(84, 4), entrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(88, 4), entriesCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), GptSynthetic.Crc32(header));
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            if (Directory.Exists(link)) return;
        }
        catch
        {
            // fall through to a junction, which does not need symlink privileges
        }

        var start = new ProcessStartInfo("cmd.exe", $@"/c mklink /J ""{link}"" ""{target}""")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)
                            ?? throw new InvalidOperationException("cmd.exe did not start.");
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
            throw new InvalidOperationException(
                "Could not create a directory symlink or junction for the test: " +
                process.StandardError.ReadToEnd());
    }

    private static string NewFolder(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        return path;
    }
}
