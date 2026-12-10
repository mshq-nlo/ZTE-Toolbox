using System.Globalization;
using System.IO;
using System.Text;

namespace ZteToolbox.Models;

public sealed class GptPartition
{
    public int Index { get; init; }
    public int Lun { get; init; }
    public int SectorSize { get; init; }
    public string Name { get; init; } = "";
    public Guid TypeGuid { get; init; }
    public Guid UniqueGuid { get; init; }
    public ulong FirstLba { get; init; }
    public ulong LastLba { get; init; }
    public ulong Attributes { get; init; }

    public ulong SectorCount => LastLba >= FirstLba ? LastLba - FirstLba + 1 : 0;
    public long SizeBytes => checked((long)SectorCount * SectorSize);
    public string SizeText => FormatSize(SizeBytes);

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[unit]}");
    }
}

public sealed class GptDisk
{
    public int Lun { get; init; }
    public int SectorSize { get; init; }
    public byte[] Raw { get; init; } = Array.Empty<byte>();
    public List<GptPartition> Partitions { get; init; } = [];
}

public readonly record struct GptValidation(bool HeaderCrcValid, bool EntriesValid);

/// <summary>
/// Validated GPT header metadata plus the physical byte ranges calculated from
/// the header itself. BufferStartLba is the LBA of byte zero in the read buffer.
/// </summary>
public sealed class GptHeaderInfo
{
    public long HeaderOffset { get; init; }
    public long BufferStartLba { get; init; }
    public ulong CurrentLba { get; init; }
    public ulong AlternateLba { get; init; }
    public ulong FirstUsableLba { get; init; }
    public ulong LastUsableLba { get; init; }
    public Guid DiskGuid { get; init; }
    public ulong PartitionEntryLba { get; init; }
    public uint EntryCount { get; init; }
    public uint EntrySize { get; init; }
    public long EntryBytes { get; init; }
    public long EntrySectors { get; init; }
    public long EntriesOffset { get; init; }
    public uint StoredHeaderCrc { get; init; }
    public uint ComputedHeaderCrc { get; init; }
    public uint StoredEntriesCrc { get; init; }
    public uint ComputedEntriesCrc { get; init; }
    public bool HeaderCrcValid { get; init; }
    public bool EntriesValid { get; init; }
}

public static class GptParser
{
    private static readonly Guid EfiSystemPartition = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    public static List<GptPartition> Parse(byte[] data, int sectorSize, int lun = 0)
        => ParseValidated(data, sectorSize, lun);

    /// <summary>
    /// Parses a GPT only after validating both CRCs and every partition range.
    /// Callers must not use unvalidated partition coordinates for a write.
    /// </summary>
    public static List<GptPartition> ParseValidated(byte[] data, int sectorSize, int lun = 0,
        long? bufferStartLba = null)
    {
        if (sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));
        if (data is null) throw new ArgumentNullException(nameof(data));

        var header = ReadHeader(data, sectorSize, bufferStartLba);
        if (!header.HeaderCrcValid)
            throw new InvalidDataException(
                $"GPT header CRC is invalid (stored 0x{header.StoredHeaderCrc:x8}, computed 0x{header.ComputedHeaderCrc:x8}).");
        if (!header.EntriesValid)
            throw new InvalidDataException(
                $"GPT partition entry array CRC is invalid (stored 0x{header.StoredEntriesCrc:x8}, " +
                $"computed 0x{header.ComputedEntriesCrc:x8}, offset {header.EntriesOffset}).");

        try
        {
            var currentLba = header.CurrentLba;
            var alternateLba = header.AlternateLba;
            var firstUsable = header.FirstUsableLba;
            var lastUsable = header.LastUsableLba;
            var entryCount = header.EntryCount;
            var entrySize = header.EntrySize;
            var length = header.EntryBytes;
            var entriesOffset = header.EntriesOffset;

            var result = new List<GptPartition>();
            for (var i = 0; i < entryCount; i++)
            {
                var offset = checked((int)(entriesOffset + i * entrySize));
                var type = new Guid(data.AsSpan(offset, 16));
                if (type == Guid.Empty) continue;

                var unique = new Guid(data.AsSpan(offset + 16, 16));
                var first = BitConverter.ToUInt64(data, offset + 32);
                var last = BitConverter.ToUInt64(data, offset + 40);
                var attrs = BitConverter.ToUInt64(data, offset + 48);
                var nameBytes = data.AsSpan(offset + 56, Math.Min(72, (int)entrySize - 56));
                var name = Encoding.Unicode.GetString(nameBytes).TrimEnd('\0', ' ');

                if (string.IsNullOrWhiteSpace(name))
                    name = type == EfiSystemPartition ? "ESP" : $"partition_{i + 1}";

                result.Add(new GptPartition
                {
                    Index = i + 1,
                    Lun = lun,
                    SectorSize = sectorSize,
                    Name = name,
                    TypeGuid = type,
                    UniqueGuid = unique,
                    FirstLba = first,
                    LastLba = last,
                    Attributes = attrs
                });
            }

            ValidateLayout(result, firstUsable, lastUsable, Math.Max(currentLba, alternateLba) + 1);
            return result;
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("GPT arithmetic overflow.", ex);
        }
    }

    /// <summary>
    /// Reads a GPT header and calculates the physical byte ranges from its own LBA
    /// fields. An explicit bufferStartLba is required when the caller deliberately
    /// reads a range that does not start at LBA 0 (for example a backup GPT block).
    /// </summary>
    public static GptHeaderInfo ReadHeader(byte[] data, int sectorSize, long? bufferStartLba = null)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));

        var headerOffset = FindHeaderOffset(data, sectorSize);
        if (headerOffset < 0 || headerOffset + 92 > data.Length)
            throw new InvalidDataException("GPT header signature not found.");

        var headerSize = BitConverter.ToUInt32(data, headerOffset + 12);
        if (headerSize < 92 || headerSize > sectorSize || headerOffset + headerSize > data.Length)
            throw new InvalidDataException("Unsupported GPT header size.");

        var storedHeaderCrc = BitConverter.ToUInt32(data, headerOffset + 16);
        var headerBytes = new byte[headerSize];
        Buffer.BlockCopy(data, headerOffset, headerBytes, 0, (int)headerSize);
        headerBytes[16] = headerBytes[17] = headerBytes[18] = headerBytes[19] = 0;
        var computedHeaderCrc = Crc32(headerBytes);

        var currentLba = BitConverter.ToUInt64(data, headerOffset + 24);
        var alternateLba = BitConverter.ToUInt64(data, headerOffset + 32);
        var firstUsable = BitConverter.ToUInt64(data, headerOffset + 40);
        var lastUsable = BitConverter.ToUInt64(data, headerOffset + 48);
        var diskGuid = new Guid(data.AsSpan(headerOffset + 56, 16));
        var entryLba = BitConverter.ToUInt64(data, headerOffset + 72);
        var entryCount = BitConverter.ToUInt32(data, headerOffset + 80);
        var entrySize = BitConverter.ToUInt32(data, headerOffset + 84);
        var storedEntriesCrc = BitConverter.ToUInt32(data, headerOffset + 88);
        if (entrySize < 128 || entrySize > 4096 || entryCount == 0 || entryCount > 1024)
            throw new InvalidDataException("Unsupported GPT entry layout.");
        if (alternateLba == 0 || alternateLba == entryLba)
            throw new InvalidDataException("GPT alternate LBA is invalid.");
        var diskSectors = Math.Max(currentLba, alternateLba) + 1;
        if (firstUsable < 2 || lastUsable < firstUsable || lastUsable >= diskSectors)
            throw new InvalidDataException("GPT usable LBA range is invalid.");

        var entryBytes = checked((long)entryCount * entrySize);
        var entrySectors = checked((entryBytes + sectorSize - 1) / sectorSize);
        var resolvedStart = ResolveBufferStart(data, headerOffset, currentLba, sectorSize, bufferStartLba);
        var entriesOffset = -1L;
        var computedEntriesCrc = 0u;
        if (resolvedStart >= 0 && entryLba >= (ulong)resolvedStart)
        {
            var offset = checked((long)(entryLba - (ulong)resolvedStart) * sectorSize);
            if (offset >= 0 && offset + entryBytes <= data.Length)
            {
                entriesOffset = offset;
                computedEntriesCrc = Crc32(data.AsSpan((int)offset, (int)entryBytes));
            }
        }

        return new GptHeaderInfo
        {
            HeaderOffset = headerOffset,
            BufferStartLba = resolvedStart,
            CurrentLba = currentLba,
            AlternateLba = alternateLba,
            FirstUsableLba = firstUsable,
            LastUsableLba = lastUsable,
            DiskGuid = diskGuid,
            PartitionEntryLba = entryLba,
            EntryCount = entryCount,
            EntrySize = entrySize,
            EntryBytes = entryBytes,
            EntrySectors = entrySectors,
            EntriesOffset = entriesOffset,
            StoredHeaderCrc = storedHeaderCrc,
            ComputedHeaderCrc = computedHeaderCrc,
            StoredEntriesCrc = storedEntriesCrc,
            ComputedEntriesCrc = computedEntriesCrc,
            HeaderCrcValid = computedHeaderCrc == storedHeaderCrc,
            EntriesValid = entriesOffset >= 0 && computedEntriesCrc == storedEntriesCrc
        };
    }

    /// <summary>
    /// Compares a validated backup header with the primary header. The caller must
    /// pass the physical range that was actually read so an entry array outside
    /// that range is rejected instead of being inferred from file contents.
    /// </summary>
    public static void ValidateBackupAgainstPrimary(GptHeaderInfo primary, GptHeaderInfo backup,
        ulong readStartLba, ulong readSectors)
    {
        if (primary is null) throw new ArgumentNullException(nameof(primary));
        if (backup is null) throw new ArgumentNullException(nameof(backup));
        if (!backup.HeaderCrcValid)
            throw new InvalidDataException("Backup GPT header CRC is invalid.");
        if (!backup.EntriesValid)
            throw new InvalidDataException("Backup GPT partition entry array CRC is invalid.");
        if (backup.CurrentLba != primary.AlternateLba)
            throw new InvalidDataException(
                $"Backup GPT CurrentLBA {backup.CurrentLba} does not match primary AlternateLBA {primary.AlternateLba}.");
        if (backup.AlternateLba != primary.CurrentLba)
            throw new InvalidDataException(
                $"Backup GPT AlternateLBA {backup.AlternateLba} does not point to primary CurrentLBA {primary.CurrentLba}.");
        if (backup.DiskGuid != primary.DiskGuid)
            throw new InvalidDataException("Primary and backup GPT disk GUIDs do not match.");
        if (backup.EntryCount != primary.EntryCount || backup.EntrySize != primary.EntrySize)
            throw new InvalidDataException("Primary and backup GPT entry layouts do not match.");
        if (backup.FirstUsableLba != primary.FirstUsableLba || backup.LastUsableLba != primary.LastUsableLba)
            throw new InvalidDataException("Primary and backup GPT usable LBA ranges do not match.");

        if (readSectors == 0 || backup.CurrentLba < readStartLba
            || backup.CurrentLba - readStartLba >= readSectors)
            throw new InvalidDataException("Backup GPT header is outside the read range.");
        if (backup.PartitionEntryLba < readStartLba
            || backup.PartitionEntryLba - readStartLba >= readSectors
            || backup.EntrySectors > (long)(readSectors - (backup.PartitionEntryLba - readStartLba)))
            throw new InvalidDataException("Backup GPT entry array is outside the read range.");
        if (backup.EntriesOffset < 0)
            throw new InvalidDataException("Backup GPT entry array is outside the read buffer.");
    }

    public static void ValidateLayout(IReadOnlyList<GptPartition> partitions, ulong firstUsable,
        ulong lastUsable, ulong diskSectors)
    {
        if (diskSectors == 0 || lastUsable >= diskSectors)
            throw new InvalidDataException("GPT disk geometry is invalid.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var guids = new HashSet<Guid>();
        var ordered = new List<GptPartition>(partitions.Count);
        foreach (var partition in partitions)
        {
            if (partition.FirstLba == 0 && partition.LastLba == 0)
                throw new InvalidDataException($"Partition {partition.Name} has zero size.");
            if (partition.LastLba < partition.FirstLba)
                throw new InvalidDataException($"Partition {partition.Name} has an inverted LBA range.");
            if (partition.FirstLba < firstUsable || partition.LastLba > lastUsable)
                throw new InvalidDataException(
                    $"Partition {partition.Name} is outside the usable GPT range ({firstUsable}..{lastUsable}).");
            if (partition.UniqueGuid == Guid.Empty)
                throw new InvalidDataException($"Partition {partition.Name} has an empty unique GUID.");
            if (!names.Add(partition.Name))
                throw new InvalidDataException($"Duplicate GPT partition name: {partition.Name}.");
            if (!guids.Add(partition.UniqueGuid))
                throw new InvalidDataException($"Duplicate GPT partition GUID on {partition.Name}.");
            checked { _ = partition.LastLba + 1; }
            ordered.Add(partition);
        }

        ordered.Sort((a, b) => a.FirstLba.CompareTo(b.FirstLba));
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].FirstLba <= ordered[i - 1].LastLba)
                throw new InvalidDataException(
                    $"GPT partitions {ordered[i - 1].Name} and {ordered[i].Name} overlap.");
        }
    }

    private static long ResolveEntriesOffset(byte[] data, int headerOffset, ulong entryLba,
        int sectorSize, long length)
    {
        if (length <= 0) throw new InvalidDataException("GPT partition entries are empty.");
        var currentLba = headerOffset + 24 <= data.Length
            ? BitConverter.ToUInt64(data, headerOffset + 24) : 0;
        var resolvedStart = ResolveBufferStart(data, headerOffset, currentLba, sectorSize, null);
        if (resolvedStart >= 0 && entryLba >= (ulong)resolvedStart)
        {
            var offset = checked((long)(entryLba - (ulong)resolvedStart) * sectorSize);
            if (offset >= 0 && offset + length <= data.Length) return offset;
        }

        // A full-disk buffer whose header is in sector 1 starts at LBA 0.
        if (headerOffset == sectorSize)
        {
            var absolute = checked((long)entryLba * sectorSize);
            if (absolute >= 0 && absolute + length <= data.Length) return absolute;
        }

        // A buffer that starts at the header and also contains the following
        // entry sectors. This is not used for a backup block whose entries
        // precede the header; those are resolved from LBA above.
        if (headerOffset == 0 && entryLba == currentLba + 1
            && sectorSize + length <= data.Length)
            return sectorSize;

        // Compatibility fallback for callers that pass no usable LBA context.
        // It is deliberately last and cannot mask a known physical location.
        if (headerOffset - length >= 0) return headerOffset - length;

        throw new InvalidDataException("GPT partition entries are outside the read buffer.");
    }

    private static long ResolveBufferStart(byte[] data, int headerOffset, ulong currentLba,
        int sectorSize, long? explicitStart)
    {
        if (explicitStart is { } start)
        {
            if (start < 0) throw new ArgumentOutOfRangeException(nameof(explicitStart));
            return start;
        }
        if (headerOffset <= 0 || headerOffset % sectorSize != 0) return -1;
        var headerSectors = headerOffset / sectorSize;
        if (currentLba < (ulong)headerSectors) return -1;
        try
        {
            return checked((long)currentLba - headerSectors);
        }
        catch (OverflowException)
        {
            return -1;
        }
    }

    /// <summary>
    /// Finds the GPT header. A normal EDL readback starts at LBA 0, so the header
    /// is in sector 1; some tools return a buffer that starts at the header itself.
    /// </summary>
    public static int FindHeaderOffset(byte[] data, int sectorSize)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));

        if (HasSignature(data, sectorSize)) return sectorSize;
        if (HasSignature(data, 0)) return 0;

        for (var i = 0; i <= Math.Min(data.Length - 8, 128 * 1024); i += 512)
        {
            if (HasSignature(data, i)) return i;
        }
        return -1;
    }

    /// <summary>
    /// Rebuilds a backup GPT block from a switched primary GPT. gpttool edits only
    /// the primary copy; the backup copy must carry the same entry array or the two
    /// GPTs disagree after a slot change.
    /// </summary>
    public static byte[] RebuildBackupFromPrimary(byte[] primaryData, byte[] backupData, int sectorSize)
    {
        if (primaryData is null) throw new ArgumentNullException(nameof(primaryData));
        if (backupData is null) throw new ArgumentNullException(nameof(backupData));
        if (sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));

        // Both inputs must already be structurally valid before any byte is copied.
        Parse(primaryData, sectorSize);
        Parse(backupData, sectorSize);

        var primaryHeader = FindHeaderOffset(primaryData, sectorSize);
        var backupHeader = FindHeaderOffset(backupData, sectorSize);
        if (primaryHeader < 0 || backupHeader < 0)
            throw new InvalidDataException("GPT header signature not found.");

        var primaryCount = BitConverter.ToUInt32(primaryData, primaryHeader + 80);
        var primarySize = BitConverter.ToUInt32(primaryData, primaryHeader + 84);
        var backupCount = BitConverter.ToUInt32(backupData, backupHeader + 80);
        var backupSize = BitConverter.ToUInt32(backupData, backupHeader + 84);
        if (primaryCount != backupCount || primarySize != backupSize)
            throw new InvalidDataException("Primary and backup GPT entry layouts do not match.");

        var length = checked((long)primaryCount * primarySize);
        if (length <= 0 || length > int.MaxValue)
            throw new InvalidDataException("GPT entry array is too large.");
        var primaryEntries = ResolveEntriesOffset(primaryData, primaryHeader,
            BitConverter.ToUInt64(primaryData, primaryHeader + 72), sectorSize, length);
        var backupEntries = ResolveEntriesOffset(backupData, backupHeader,
            BitConverter.ToUInt64(backupData, backupHeader + 72), sectorSize, length);
        if (primaryEntries < 0 || backupEntries < 0
            || primaryEntries + length > primaryData.Length
            || backupEntries + length > backupData.Length)
            throw new InvalidDataException("GPT entry array is outside the read buffer.");

        var result = (byte[])backupData.Clone();
        Buffer.BlockCopy(primaryData, (int)primaryEntries, result, (int)backupEntries, (int)length);

        var entriesCrc = Crc32(result.AsSpan((int)backupEntries, (int)length));
        BitConverter.GetBytes(entriesCrc).CopyTo(result, backupHeader + 88);

        var headerSize = BitConverter.ToUInt32(result, backupHeader + 12);
        if (headerSize < 92 || headerSize > sectorSize || backupHeader + headerSize > result.Length)
            throw new InvalidDataException("Unsupported GPT header size.");
        result.AsSpan(backupHeader + 16, 4).Clear();
        var headerCrc = Crc32(result.AsSpan(backupHeader, (int)headerSize));
        BitConverter.GetBytes(headerCrc).CopyTo(result, backupHeader + 16);

        Parse(result, sectorSize);
        return result;
    }

    public static ulong ReadAlternateLba(byte[] data, int sectorSize)
    {
        var headerOffset = FindHeaderOffset(data, sectorSize);
        if (headerOffset < 0 || headerOffset + 40 > data.Length) return 0;
        return BitConverter.ToUInt64(data, headerOffset + 32);
    }

    public static GptValidation ValidateCrc(byte[] data, int sectorSize)
    {
        if (data is null || sectorSize <= 0) return new GptValidation(false, false);

        var headerOffset = FindHeaderOffset(data, sectorSize);
        if (headerOffset < 0 || headerOffset + 92 > data.Length) return new GptValidation(false, false);

        var headerSize = BitConverter.ToUInt32(data, headerOffset + 12);
        if (headerSize < 92 || headerSize > sectorSize || headerOffset + headerSize > data.Length)
            return new GptValidation(false, false);

        var storedHeaderCrc = BitConverter.ToUInt32(data, headerOffset + 16);
        var header = new byte[headerSize];
        Buffer.BlockCopy(data, headerOffset, header, 0, (int)headerSize);
        header[16] = header[17] = header[18] = header[19] = 0;
        var headerValid = Crc32(header) == storedHeaderCrc;

        var entryLba = BitConverter.ToUInt64(data, headerOffset + 72);
        var entryCount = BitConverter.ToUInt32(data, headerOffset + 80);
        var entrySize = BitConverter.ToUInt32(data, headerOffset + 84);
        if (entrySize < 128 || entrySize > 4096 || entryCount == 0 || entryCount > 1024)
            return new GptValidation(headerValid, false);

        try
        {
            var length = checked((long)entryCount * entrySize);
            var offset = ResolveEntriesOffset(data, headerOffset, entryLba, sectorSize, length);
            var storedEntriesCrc = BitConverter.ToUInt32(data, headerOffset + 88);
            var entriesValid = Crc32(data.AsSpan((int)offset, (int)length)) == storedEntriesCrc;
            return new GptValidation(headerValid, entriesValid);
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            return new GptValidation(headerValid, false);
        }
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
            crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 0xFF];
        return ~crc;
    }

    private static bool HasSignature(byte[] data, int offset) =>
        offset >= 0 && offset + 8 <= data.Length
        && data[offset] == (byte)'E' && data[offset + 1] == (byte)'F'
        && data[offset + 2] == (byte)'I' && data[offset + 3] == (byte)' '
        && data[offset + 4] == (byte)'P' && data[offset + 5] == (byte)'A'
        && data[offset + 6] == (byte)'R' && data[offset + 7] == (byte)'T';
}
