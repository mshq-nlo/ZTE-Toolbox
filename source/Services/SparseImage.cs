using System.Buffers.Binary;
using System.IO;

namespace ZteToolbox.Services;

public sealed record SparseImageInfo(int BlockSize, long BlockCount, long ExpandedSize, int ChunkCount)
{
    public int Crc32ChunkCount { get; init; }
    public bool Crc32Verified { get; init; }
    public bool Crc32CoversAllBlocks { get; init; }
    public bool HeaderChecksumPresent { get; init; }
    public bool HeaderChecksumVerified { get; init; }
    public bool ContentVerified => HeaderChecksumPresent
        ? HeaderChecksumVerified
        : Crc32Verified && Crc32CoversAllBlocks;

    public string ChecksumStatus => HeaderChecksumPresent
        ? HeaderChecksumVerified ? "header-checksum-verified" : "header-checksum-unverified"
        : ContentVerified ? "crc32-chunks-verified" : "no-content-checksum";
}

public static class SparseImage
{
    public const uint Magic = 0xED26FF3A;
    private const ushort Raw = 0xCAC1;
    private const ushort Fill = 0xCAC2;
    private const ushort DontCare = 0xCAC3;
    private const ushort Crc32 = 0xCAC4;
    private const int CopyBufferSize = 64 * 1024;
    public const long DefaultMaxExpandedBytes = 64L * 1024 * 1024 * 1024;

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

    public static long GetExpandedSize(string file, CancellationToken ct = default,
        long maxExpandedBytes = 0) => Validate(file, ct, maxExpandedBytes).ExpandedSize;

    /// <summary>
    /// Cheap header-only size used for display and pre-checks. It does not prove
    /// that every chunk is valid; call Validate before expanding or writing.
    /// </summary>
    public static long GetDeclaredExpandedSize(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            28, FileOptions.SequentialScan);
        var header = new byte[28];
        ReadExactly(stream, header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
            throw new InvalidDataException("Sparse image magic is invalid.");
        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        var totalBlocks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        if (blockSize == 0 || totalBlocks == 0)
            throw new InvalidDataException("Sparse image has no blocks.");
        var size = checked((long)totalBlocks * blockSize);
        if (size > DefaultMaxExpandedBytes)
            throw new InvalidDataException(
                $"Sparse image declares {size} expanded bytes, above the safety limit.");
        return size;
    }

    public static byte[] ReadExpandedPrefix(string file, int count, bool validate = true)
    {
        if (count <= 0) return [];
        var info = validate ? Validate(file) : ReadHeaderInfo(file);
        var length = (int)Math.Min(count, Math.Min(info.ExpandedSize, int.MaxValue));
        var result = new byte[length];
        if (length == 0) return result;

        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.SequentialScan);
        var header = new byte[28];
        ReadExactly(input, header);
        var fileHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
        var chunkHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(10));
        var totalChunks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        if (fileHeaderSize > 28) SkipExactly(input, fileHeaderSize - 28, input.Length);

        var chunkHeader = new byte[chunkHeaderSize];
        var value = new byte[4];
        var filled = 0;
        for (var index = 0u; index < totalChunks && filled < length; index++)
        {
            ReadExactly(input, chunkHeader);
            var type = BinaryPrimitives.ReadUInt16LittleEndian(chunkHeader);
            var chunkBlocks = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));
            var totalSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(8));
            var dataSize = (long)totalSize - chunkHeaderSize;
            var expanded = checked((long)chunkBlocks * info.BlockSize);
            var take = (int)Math.Min(expanded, length - filled);
            switch (type)
            {
                case Raw:
                    var read = (int)Math.Min(dataSize, take);
                    if (read > 0) ReadExactly(input, result.AsSpan(filled, read));
                    if (dataSize > read) SkipExactly(input, dataSize - read, input.Length);
                    filled += take;
                    break;
                case Fill:
                    ReadExactly(input, value);
                    for (var offset = 0; offset < take; offset++)
                        result[filled + offset] = value[offset % 4];
                    if (dataSize > 4) SkipExactly(input, dataSize - 4, input.Length);
                    filled += take;
                    break;
                case DontCare:
                    filled += take;
                    if (dataSize > 0) SkipExactly(input, dataSize, input.Length);
                    break;
                case Crc32:
                    if (dataSize > 0) SkipExactly(input, dataSize, input.Length);
                    break;
                default:
                    throw new InvalidDataException(
                        $"Sparse chunk {index} has unsupported type 0x{type:X4}.");
            }
        }
        return result;
    }

    public static void ExpandToFile(string source, string destination,
        CancellationToken ct = default, long maxExpandedBytes = 0,
        SparseImageInfo? validated = null)
    {
        var info = validated ?? Validate(source, ct, maxExpandedBytes);
        if (maxExpandedBytes > 0 && info.ExpandedSize > maxExpandedBytes)
            throw new InvalidDataException(
                $"Sparse image expands to {info.ExpandedSize} bytes, above the allowed " +
                $"{maxExpandedBytes} bytes.");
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
                        CopyExactly(input, output, dataSize, buffer, ct);
                        written = checked(written + expanded);
                        break;
                    case Fill:
                        ReadExactly(input, value);
                        for (var offset = 0L; offset < expanded; offset += buffer.Length)
                        {
                            ct.ThrowIfCancellationRequested();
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
                            ct.ThrowIfCancellationRequested();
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

    public static SparseImageInfo Validate(string file, CancellationToken ct = default,
        long maxExpandedBytes = 0)
    {
        var limit = maxExpandedBytes > 0 ? maxExpandedBytes : DefaultMaxExpandedBytes;
        var structural = Scan(file, verifyCrc: false, ct, limit);
        if (structural.Crc32ChunkCount == 0 && !structural.HeaderChecksumPresent)
            return structural;
        return Scan(file, verifyCrc: true, ct, limit);
    }

    private static SparseImageInfo Scan(string file, bool verifyCrc, CancellationToken ct,
        long maxExpandedBytes)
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
        var headerChecksum = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24));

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
        var declaredExpanded = checked((long)totalBlocks * blockSize);
        if (maxExpandedBytes > 0 && declaredExpanded > maxExpandedBytes)
            throw new InvalidDataException(
                $"Sparse image declares {declaredExpanded} expanded bytes, above the allowed " +
                $"{maxExpandedBytes} bytes.");

        if (fileHeaderSize > length)
            throw new InvalidDataException("Sparse image header exceeds the file length.");
        if (fileHeaderSize > 28)
            SkipExactly(stream, fileHeaderSize - 28, length);

        var needCrc = verifyCrc || headerChecksum != 0;
        long expectedBlocks = 0;
        var crc = 0u;
        var crcChunks = 0;
        long lastCrcBlock = -1;
        var chunkHeader = new byte[chunkHeaderSize];
        var copyBuffer = new byte[CopyBufferSize];
        var valueBuffer = new byte[4];
        for (var index = 0u; index < totalChunks; index++)
        {
            ct.ThrowIfCancellationRequested();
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
                    if (needCrc)
                        crc = ReadAndCrc(stream, dataSize, copyBuffer, crc, ct);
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
                    if (needCrc)
                        crc = CrcRepeat(crc, valueBuffer, expanded, ct);
                    break;
                case DontCare:
                    if (chunkBlocks > totalBlocks - expectedBlocks)
                        throw new InvalidDataException("Sparse chunks exceed the declared block count.");
                    expectedBlocks += chunkBlocks;
                    if (dataSize != 0)
                        throw new InvalidDataException($"Sparse don't-care chunk {index} must not contain data.");
                    if (needCrc)
                        crc = CrcRepeat(crc, ReadOnlySpan<byte>.Empty, expanded, ct);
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

        if (headerChecksum != 0 && headerChecksum != crc)
            throw new InvalidDataException(
                $"Sparse image header checksum mismatch: stored 0x{headerChecksum:X8}, computed 0x{crc:X8}.");

        var expandedSize = checked((long)totalBlocks * blockSize);
        return new SparseImageInfo((int)blockSize, totalBlocks, expandedSize, (int)totalChunks)
        {
            Crc32ChunkCount = crcChunks,
            Crc32Verified = verifyCrc && crcChunks > 0,
            Crc32CoversAllBlocks = crcChunks > 0 && lastCrcBlock == totalBlocks,
            HeaderChecksumPresent = headerChecksum != 0,
            HeaderChecksumVerified = headerChecksum != 0 && headerChecksum == crc
        };
    }

    private static SparseImageInfo ReadHeaderInfo(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.SequentialScan);
        var header = new byte[28];
        ReadExactly(stream, header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
            throw new InvalidDataException("The sparse image has an invalid magic.");
        var major = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        var minor = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        if (major != 1 || minor != 0)
            throw new InvalidDataException($"Unsupported sparse image version {major}.{minor}.");
        var fileHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8));
        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        var totalBlocks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        var totalChunks = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        if (fileHeaderSize < 28 || fileHeaderSize > 4096 || blockSize == 0
            || totalBlocks == 0 || totalChunks == 0)
            throw new InvalidDataException("The sparse image header is invalid.");
        return new SparseImageInfo((int)blockSize, totalBlocks,
            checked((long)totalBlocks * blockSize), (int)totalChunks);
    }

    private static void CopyExactly(Stream input, Stream output, long count, byte[] buffer,
        CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var want = (int)Math.Min(count, buffer.Length);
            ReadExactly(input, buffer.AsSpan(0, want));
            output.Write(buffer, 0, want);
            count -= want;
        }
    }

    private static uint ReadAndCrc(Stream stream, long count, byte[] buffer, uint crc,
        CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var want = (int)Math.Min(count, buffer.Length);
            ReadExactly(stream, buffer.AsSpan(0, want));
            crc = UpdateCrc(crc, buffer.AsSpan(0, want));
            count -= want;
        }
        return crc;
    }

    private static uint CrcRepeat(uint crc, ReadOnlySpan<byte> pattern, long length,
        CancellationToken ct)
    {
        if (length <= 0) return crc;
        var buffer = new byte[CopyBufferSize];
        if (pattern.Length == 0)
        {
            Array.Clear(buffer);
            while (length > 0)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min(length, buffer.Length);
                crc = UpdateCrc(crc, buffer.AsSpan(0, count));
                length -= count;
            }
            return crc;
        }

        var patternOffset = 0;
        while (length > 0)
        {
            ct.ThrowIfCancellationRequested();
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
