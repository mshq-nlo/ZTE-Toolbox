using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace ZteToolbox.Tests;

/// <summary>
/// Builds a structurally valid GPT for offline tests. The primary GPT lives at
/// LBA 0..5 and the backup GPT at the end of the sector buffer. Partition sizes
/// match the real unlock payloads (abl 1 MiB, frp 512 KiB, misc 8 KiB).
/// </summary>
public static class GptSynthetic
{
    public const int SectorSize = 4096;
    public const int SectorCount = 4096;
    public const int EntryCount = 128;
    public const int EntrySize = 128;
    public const ulong BackupHeaderLba = 4095;
    public const ulong BackupEntriesLba = 4091;
    public const ulong FirstUsableLba = 6;
    public const ulong LastUsableLba = 4090;

    public static byte[] CreateDefault() => Create(
        ("abl_a", 20, 275),
        ("abl_b", 300, 555),
        ("frp", 600, 727),
        ("misc", 760, 761),
        ("vbmeta_a", 800, 801),
        ("pvmfw_b", 900, 901),
        ("boot_b", 1000, 1255));

    public static byte[] Create(params (string Name, ulong FirstLba, ulong LastLba)[] partitions) =>
        Create(SectorCount, SectorSize, partitions);

    /// <summary>
    /// Builds a GPT with configurable entry size/count and a configurable gap
    /// between the backup entry array and the backup header. The gap models the
    /// layout found on a real NX769J backup (32 entries, entryLBA four sectors
    /// before the header).
    /// </summary>
    public static byte[] CreateCustom(int sectorCount, int sectorSize, int entryCount, int entrySize,
        ulong backupGapSectors, params (string Name, ulong FirstLba, ulong LastLba)[] partitions)
    {
        if (entryCount <= 0 || entrySize < 128 || entrySize > 4096)
            throw new ArgumentOutOfRangeException(nameof(entryCount));
        var entryBytes = checked(entryCount * entrySize);
        var entrySectors = (ulong)((entryBytes + sectorSize - 1) / sectorSize);
        var backupHeader = (ulong)(sectorCount - 1);
        var backupEntries = backupHeader - entrySectors - backupGapSectors;
        if (backupEntries <= entrySectors + 1)
            throw new InvalidOperationException("Synthetic GPT disk is too small for the requested layout.");
        var firstUsable = 2 + entrySectors;
        var lastUsable = backupEntries - 1;

        var data = new byte[checked(sectorCount * sectorSize)];
        var entriesOffset = 2 * sectorSize;
        for (var i = 0; i < partitions.Length; i++)
        {
            if (i >= entryCount)
                throw new InvalidOperationException("Too many synthetic GPT partitions.");
            var (name, first, last) = partitions[i];
            WriteEntry(data.AsSpan(entriesOffset + i * entrySize, entrySize), i, name, first, last);
        }

        var entriesCrc = Crc32(data.AsSpan(entriesOffset, entryBytes));
        WriteHeader(data, sectorSize, currentLba: 1, alternateLba: backupHeader,
            entryLba: 2, entriesCrc, entryCount, entrySize, firstUsable, lastUsable);
        WriteHeader(data, checked((int)backupHeader * sectorSize), currentLba: backupHeader,
            alternateLba: 1, entryLba: backupEntries, entriesCrc, entryCount, entrySize,
            firstUsable, lastUsable);
        Buffer.BlockCopy(data, entriesOffset, data,
            checked((int)backupEntries * sectorSize), entryBytes);
        return data;
    }

    public static byte[] Create(int sectorCount, int sectorSize,
        params (string Name, ulong FirstLba, ulong LastLba)[] partitions)
    {
        var data = new byte[checked(sectorCount * sectorSize)];
        var entriesOffset = 2 * sectorSize;
        for (var i = 0; i < partitions.Length; i++)
        {
            if (i >= EntryCount)
                throw new InvalidOperationException("Too many synthetic GPT partitions.");
            var (name, first, last) = partitions[i];
            WriteEntry(data.AsSpan(entriesOffset + i * EntrySize, EntrySize), i, name, first, last);
        }

        var entriesCrc = GptSynthetic.Crc32(
            data.AsSpan(entriesOffset, EntryCount * EntrySize));

        WriteHeader(data, sectorSize, currentLba: 1, alternateLba: BackupHeaderLba,
            entryLba: 2, entriesCrc);
        WriteHeader(data, (int)BackupHeaderLba * sectorSize, currentLba: BackupHeaderLba,
            alternateLba: 1, entryLba: BackupEntriesLba, entriesCrc);

        Buffer.BlockCopy(data, entriesOffset,
            data, (int)BackupEntriesLba * sectorSize, EntryCount * EntrySize);
        return data;
    }

    public static void RemovePartition(byte[] data, int sectorSize, string partitionName)
    {
        var entriesOffset = 2 * sectorSize;
        var removed = false;
        for (var i = 0; i < EntryCount; i++)
        {
            var offset = entriesOffset + i * EntrySize;
            if (offset + EntrySize > data.Length) break;
            var name = Encoding.Unicode.GetString(data.AsSpan(offset + 56, 72)).TrimEnd('\0', ' ');
            if (!name.Equals(partitionName, StringComparison.OrdinalIgnoreCase)) continue;
            Array.Clear(data, offset, EntrySize);
            removed = true;
        }

        if (!removed)
            throw new InvalidOperationException($"Partition {partitionName} was not found in the synthetic GPT.");

        RefreshCrcs(data, sectorSize);
    }

    public static void RemovePartitionFile(string path, string partitionName)
    {
        var data = File.ReadAllBytes(path);
        RemovePartition(data, SectorSize, partitionName);
        File.WriteAllBytes(path, data);
    }

    public static void RefreshCrcs(byte[] data, int sectorSize)
    {
        var entriesOffset = 2 * sectorSize;
        var entriesLength = EntryCount * EntrySize;
        var backupEntriesOffset = (int)BackupEntriesLba * sectorSize;
        if (backupEntriesOffset + entriesLength <= data.Length)
            Buffer.BlockCopy(data, entriesOffset, data, backupEntriesOffset, entriesLength);

        var entriesCrc = Crc32(data.AsSpan(entriesOffset, entriesLength));
        WriteHeader(data, sectorSize, currentLba: 1, alternateLba: BackupHeaderLba,
            entryLba: 2, entriesCrc);
        if ((int)BackupHeaderLba * sectorSize + 92 <= data.Length)
            WriteHeader(data, (int)BackupHeaderLba * sectorSize, currentLba: BackupHeaderLba,
                alternateLba: 1, entryLba: BackupEntriesLba, entriesCrc);
    }

    private static void WriteEntry(Span<byte> entry, int index, string name, ulong first, ulong last)
    {
        // Unique non-empty type GUID derived from the index.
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

    private static void WriteHeader(byte[] data, int offset, ulong currentLba,
        ulong alternateLba, ulong entryLba, uint entriesCrc,
        int entryCount = EntryCount, int entrySize = EntrySize,
        ulong firstUsable = FirstUsableLba, ulong lastUsable = LastUsableLba)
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
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(80, 4), (uint)entryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(84, 4), (uint)entrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(88, 4), entriesCrc);

        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), Crc32(header));
    }

    public static void RecomputeHeaderCrc(byte[] data, int headerOffset)
    {
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(headerOffset + 12, 4));
        if (headerSize < 92 || headerSize > 512 || headerOffset + headerSize > data.Length)
            throw new InvalidDataException("Synthetic GPT header size is invalid.");
        data.AsSpan(headerOffset + 16, 4).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(headerOffset + 16, 4),
            Crc32(data.AsSpan(headerOffset, (int)headerSize)));
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
