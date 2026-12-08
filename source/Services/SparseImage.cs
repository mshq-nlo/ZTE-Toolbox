using System.Buffers.Binary;
using System.IO;

namespace ZteToolbox.Services;

public sealed record SparseImageInfo(int BlockSize, long BlockCount, long ExpandedSize, int ChunkCount);

public static class SparseImage
{
    public const uint Magic = 0xED26FF3A;
    private const ushort Raw = 0xCAC1;
    private const ushort Fill = 0xCAC2;
    private const ushort DontCare = 0xCAC3;
    private const ushort Crc32 = 0xCAC4;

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

    public static SparseImageInfo Validate(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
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

        if (fileHeaderSize > 28)
            SkipExactly(stream, fileHeaderSize - 28, length);
        if (fileHeaderSize > length)
            throw new InvalidDataException("Sparse image header exceeds the file length.");

        long expectedBlocks = 0;
        var chunkHeader = new byte[chunkHeaderSize];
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
            if (stream.Position + totalSize - chunkHeaderSize > length)
                throw new InvalidDataException($"Sparse chunk {index} exceeds the file length.");
            expectedBlocks += chunkBlocks;
            if (expectedBlocks > totalBlocks)
                throw new InvalidDataException("Sparse chunks exceed the declared block count.");
            var dataSize = totalSize - chunkHeaderSize;
            var expanded = checked((long)chunkBlocks * blockSize);

            switch (type)
            {
                case Raw:
                    if (dataSize != expanded)
                        throw new InvalidDataException(
                            $"Sparse raw chunk {index} has {dataSize} data bytes, expected {expanded}.");
                    SkipBytes(stream, dataSize, length);
                    break;
                case Fill:
                    if (dataSize != 4)
                        throw new InvalidDataException($"Sparse fill chunk {index} must contain one 32-bit value.");
                    ReadExactly(stream, chunkHeader.AsSpan(0, 4));
                    break;
                case DontCare:
                    if (dataSize != 0)
                        throw new InvalidDataException($"Sparse don't-care chunk {index} must not contain data.");
                    break;
                case Crc32:
                    if (dataSize != 4 || chunkBlocks != 0)
                        throw new InvalidDataException($"Sparse CRC chunk {index} is malformed.");
                    ReadExactly(stream, chunkHeader.AsSpan(0, 4));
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
        return new SparseImageInfo((int)blockSize, totalBlocks, expandedSize, (int)totalChunks);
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