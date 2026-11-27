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

public static class GptParser
{
    private static readonly Guid EfiSystemPartition = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    public static List<GptPartition> Parse(byte[] data, int sectorSize, int lun = 0)
    {
        var result = new List<GptPartition>();
        if (sectorSize <= 0) throw new ArgumentOutOfRangeException(nameof(sectorSize));

        var headerOffset = FindHeaderOffset(data, sectorSize);
        if (headerOffset < 0)
            throw new InvalidDataException("GPT header signature not found.");

        var entryLba = BitConverter.ToUInt64(data, headerOffset + 72);
        var entryCount = BitConverter.ToUInt32(data, headerOffset + 80);
        var entrySize = BitConverter.ToUInt32(data, headerOffset + 84);
        if (entrySize < 128 || entrySize > 4096 || entryCount > 1024)
            throw new InvalidDataException("Unsupported GPT entry layout.");

        var entriesOffset = checked((long)entryLba * sectorSize);
        if (entriesOffset < 0 || entriesOffset + (long)entryCount * entrySize > data.Length)
        {
            // The readback may have been trimmed; try the header area directly.
            entriesOffset = headerOffset + 92;
            if (entriesOffset + (long)entryCount * entrySize > data.Length)
                throw new InvalidDataException("GPT partition entries are outside the read buffer.");
        }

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

        return result;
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

        var offset = checked((long)entryLba * sectorSize);
        var length = checked((long)entryCount * entrySize);
        if (offset < 0 || length <= 0 || offset + length > data.Length)
            return new GptValidation(headerValid, false);

        var storedEntriesCrc = BitConverter.ToUInt32(data, headerOffset + 88);
        var entriesValid = Crc32(data.AsSpan((int)offset, (int)length)) == storedEntriesCrc;
        return new GptValidation(headerValid, entriesValid);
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
