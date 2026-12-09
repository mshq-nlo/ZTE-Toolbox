using System.Buffers.Binary;
using System.IO;

namespace ZteToolbox.Services;

public sealed record SparseImageInfo(int BlockSize, long BlockCount, long ExpandedSize, int ChunkCount)
{
    public int Crc32ChunkCount { get; init; }
    public bool Crc32Verified { get; init; }
    public bool Crc32CoversAllBlocks { get; init; }
    public bool ContentVerified => Crc32Verified && Crc32CoversAllBlocks;
}

public static class SparseImage
{
    public const uint Magic = 0xED26FF3A;
    private const ushort Raw = 0xCAC1;
    private const ushort Fill = 0xCAC2;
    private const ushort DontCare = 0xCAC3;
    private const ushort Crc32 = 0xCAC4;
    private const int CopyBufferSize = 64 * 1024;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    public static bool IsSparse(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> magic = stackalloc byte[4];
            return stream.Read(magic) == 4
                   && BinaryPrimitives.ReadUInt32LittleEndian(magic) == Magic;
        }
        catch
        {
            return false;
        }
    }

    public static long GetExpandedSize(string file) => Validate(file).ExpandedSize;

    public static void ExpandToFile(string source, string destination, CancellationToken ct = default)
    {
        var info = Validate(source);
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                CopyBufferSize, FileOptions.SequentialScan);
            var header = new byte[28];
            ReadExactly(input, header);
            var fileHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
            var chunkHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10));
            var totalChunks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
            if (fileHeaderSize > 28) SkipExactly(input, fileHeaderSize - 28, input.Length);

            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None,
                CopyBufferSize, FileOptions.SequentialScan);
            var chunkHeader = new byte[chunkHeaderSize];
            var buffer = new byte[CopyBufferSize];
            var value = new byte[4];
            long written = 0;
            for (var index = 0u; index < totalChunks; index++)
            {
                ct.ThrowIfCancellationRequested();
                ReadExactly(input, chunkHeader);
                var type = BinaryPrimitives.ReadUInt16LittleEndian(chunkHeader);
                var chunkBlocks = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));
                var totalSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(8));
                var dataSize = (long)totalSize - chunkHeaderSize;
                var expanded = checked((long)chunkBlocks * info.BlockSize);
                switch (type)
                {
                    case Raw:
                        CopyExactly(input, output, dataSize, buffer);
                        written = checked(written + expanded);
                        break;
                    case Fill:
                        ReadExactly(input, value);
                        for (var offset = 0L; offset < expanded; offset += buffer.Length)
                        {
                            var count = (int)Math.Min(expanded - offset, buffer.Length);
                            for (var i = 0; i < count; i++)
                                buffer[i] = value[(offset + i) % 4];
                            output.Write(buffer, 0, count);
                        }
                        written = checked(written + expanded);
                        break;
                    case DontCare:
                        Array.Clear(buffer);
                        for (var offset = 0L; offset < expanded; offset += buffer.Length)
                        {
                            var count = (int)Math.Min(expanded - offset, buffer.Length);
                            output.Write(buffer, 0, count);
                        }
                        written = checked(written + expanded);
                        break;
                    case Crc32:
                        ReadExactly(input, value);
                        break;
                    default:
                        throw new InvalidDataException($"Sparse chunk {index} has unsupported type 0x{type:X4}.");
                }
            }

            if (written != info.ExpandedSize)
                throw new InvalidDataException(
                    $"Sparse image expanded to {written} bytes, expected {info.ExpandedSize}.");
        }
        catch
        {
            try { File.Delete(destination); } catch { }
            throw;
        }
    }

    public static SparseImageInfo Validate(string file)
    {
        var structural = Scan(file, verifyCrc: false);
        if (structural.Crc32ChunkCount == 0)
            return structural;
        return Scan(file, verifyCrc: true);
    }

    private static SparseImageInfo Scan(string file, bool verifyCrc)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.SequentialScan);
        var length = stream.Length;
        if (length < 28)
            throw new InvalidDataException("Sparse image is shorter than its header.");

        var header = new byte[28];
        ReadExactly(stream, header);
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (magic != Magic)
            throw new InvalidDataException("Sparse image magic is invalid.");
        var major = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        var minor = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        var fileHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
        var chunkHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10));
        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        var totalBlocks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        var totalChunks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));

        if (major != 1 || minor != 0)
            throw new InvalidDataException($"Unsupported sparse image version {major}.{minor}.");
        if (fileHeaderSize < 28 || fileHeaderSize > 4096)
            throw new InvalidDataException("Sparse image file header size is invalid.");
        if (chunkHeaderSize < 12 || chunkHeaderSize > 4096)
            throw new InvalidDataException("Sparse image chunk header size is invalid.");
        if (blockSize == 0 || blockSize > 1024 * 1024 || (blockSize & (blockSize - 1)) != 0)
            throw new InvalidDataException("Sparse image block size is invalid.");
        if (totalBlocks == 0 || totalChunks == 0)
            throw new InvalidDataException("Sparse image has no blocks or chunks.");

        if (fileHeaderSize > length)
            throw new InvalidDataException("Sparse image header exceeds the file length.");
        if (fileHeaderSize > 28)
            SkipExactly(stream, fileHeaderSize - 28, length);

        long expectedBlocks = 0;
        var crc = 0u;
        var crcChunks = 0;
        long lastCrcBlock = -1;
        var chunkHeader = new byte[chunkHeaderSize];
        var copyBuffer = new byte[CopyBufferSize];
        var valueBuffer = new byte[4];
        for (var index = 0u; index < totalChunks; index++)
        {
            if (stream.Position + chunkHeaderSize > length)
                throw new InvalidDataException($"Sparse chunk {index} header exceeds the file length.");
            ReadExactly(stream, chunkHeader);
            var type = BinaryPrimitives.ReadUInt16LittleEndian(chunkHeader);
            var chunkBlocks = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));
            var totalSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(8));
            if (totalSize < chunkHeaderSize)
                throw new InvalidDataException($"Sparse chunk {index} has a total size smaller than its header.");
            var dataSize = (long)totalSize - chunkHeaderSize;
            if (stream.Position + dataSize > length)
                throw new InvalidDataException($"Sparse chunk {index} exceeds the file length.");
            var expanded = checked((long)chunkBlocks * blockSize);

            switch (type)
            {
                case Raw:
                    if (chunkBlocks > totalBlocks - expectedBlocks)
                        throw new InvalidDataException("Sparse chunks exceed the declared block count.");
                    expectedBlocks += chunkBlocks;
                    if (dataSize != expanded)
                        throw new InvalidDataException(
                            $"Sparse raw chunk {index} has {dataSize} data bytes, expected {expanded}.");
                    if (verifyCrc)
                        crc = ReadAndCrc(stream, dataSize, copyBuffer, crc);
                    else
                        SkipBytes(stream, dataSize, length);
                    break;
                case Fill:
                    if (chunkBlocks > totalBlocks - expectedBlocks)
                        throw new InvalidDataException("Sparse chunks exceed the declared block count.");
                    expectedBlocks += chunkBlocks;
                    if (dataSize != 4)
                        throw new InvalidDataException($"Sparse fill chunk {index} must contain one 32-bit value.");
                    ReadExactly(stream, valueBuffer);
                    if (verifyCrc)
                        crc = CrcRepeat(crc, valueBuffer, expanded);
                    break;
                case DontCare:
                    if (chunkBlocks > totalBlocks - expectedBlocks)
                        throw new InvalidDataException("Sparse chunks exceed the declared block count.");
                    expectedBlocks += chunkBlocks;
                    if (dataSize != 0)
                        throw new InvalidDataException($"Sparse don't-care chunk {index} must not contain data.");
                    if (verifyCrc)
                        crc = CrcRepeat(crc, ReadOnlySpan<byte>.Empty, expanded);
                    break;
                case Crc32:
                    if (chunkBlocks != 0)
                        throw new InvalidDataException($"Sparse CRC chunk {index} must not declare blocks.");
                    if (dataSize != 4)
                        throw new InvalidDataException($"Sparse CRC chunk {index} is malformed.");
                    ReadExactly(stream, valueBuffer);
                    crcChunks++;
                    lastCrcBlock = expectedBlocks;
                    var stored = BinaryPrimitives.ReadUInt32LittleEndian(valueBuffer);
                    if (verifyCrc && stored != crc)
                        throw new InvalidDataException(
                            $"Sparse CRC32 chunk {index} mismatch: stored 0x{stored:X8}, computed 0x{crc:X8}.");
                    break;
                default:
                    throw new InvalidDataException($"Sparse chunk {index} has unsupported type 0x{type:X4}.");
            }
        }

        if (stream.Position != length)
            throw new InvalidDataException("Sparse image has trailing bytes after its chunks.");
        if (expectedBlocks != totalBlocks)
            throw new InvalidDataException(
                $"Sparse image declares {totalBlocks} blocks but chunks cover {expectedBlocks}.");

        var expandedSize = checked((long)totalBlocks * blockSize);
        return new SparseImageInfo((int)blockSize, totalBlocks, expandedSize, (int)totalChunks)
        {
            Crc32ChunkCount = crcChunks,
            Crc32Verified = verifyCrc && crcChunks > 0,
            Crc32CoversAllBlocks = crcChunks > 0 && lastCrcBlock == totalBlocks
        };
    }

    private static void CopyExactly(Stream input, Stream output, long count, byte[] buffer)
    {
        while (count > 0)
        {
            var want = (int)Math.Min(count, buffer.Length);
            ReadExactly(input, buffer.AsSpan(0, want));
            output.Write(buffer, 0, want);
            count -= want;
        }
    }

    private static uint ReadAndCrc(Stream stream, long count, byte[] buffer, uint crc)
    {
        while (count > 0)
        {
            var want = (int)Math.Min(count, buffer.Length);
            ReadExactly(stream, buffer.AsSpan(0, want));
            crc = UpdateCrc(crc, buffer.AsSpan(0, want));
            count -= want;
        }
        return crc;
    }

    private static uint CrcRepeat(uint crc, ReadOnlySpan<byte> pattern, long length)
    {
        if (length <= 0) return crc;
        var buffer = new byte[CopyBufferSize];
        if (pattern.Length == 0)
        {
            Array.Clear(buffer);
            while (length > 0)
            {
                var count = (int)Math.Min(length, buffer.Length);
                crc = UpdateCrc(crc, buffer.AsSpan(0, count));
                length -= count;
            }
            return crc;
        }

        var patternOffset = 0;
        while (length > 0)
        {
            var count = (int)Math.Min(length, buffer.Length);
            for (var index = 0; index < count; index++)
                buffer[index] = pattern[(patternOffset + index) % pattern.Length];
            crc = UpdateCrc(crc, buffer.AsSpan(0, count));
            patternOffset = (patternOffset + count) % pattern.Length;
            length -= count;
        }
        return crc;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        var value = ~crc;
        foreach (var item in data)
            value = Crc32Table[(value ^ item) & 0xFF] ^ (value >> 8);
        return ~value;
    }

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[index] = value;
        }
        return table;
    }

    private static void SkipBytes(Stream stream, long count, long fileLength)
    {
        if (count < 0 || stream.Position + count > fileLength)
            throw new InvalidDataException("Sparse image chunk exceeds the file.");
        stream.Seek(count, SeekOrigin.Current);
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer[read..]);
            if (count == 0) throw new InvalidDataException("Sparse image ended unexpectedly.");
            read += count;
        }
    }

    private static void SkipExactly(Stream stream, long count, long fileLength)
    {
        if (count < 0 || stream.Position + count > fileLength)
            throw new InvalidDataException("Sparse image header extension exceeds the file.");
        stream.Seek(count, SeekOrigin.Current);
    }
}
