using System.Buffers.Binary;
using System.IO;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public static class ManualPartitionTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task PartialWritePreservesTailAndBacksUpAsync()
    {
        using var env = new TestEnvironment(GptSynthetic.Create(
            ("vendor_a", 1200, 1255),
            ("vendor_b", 1300, 1355)));
        var session = env.NewSession();
        var model = env.LoadRedMagic9();
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        var part = ToolboxOperations.FindPartition(tables, "vendor_a")
                   ?? throw new InvalidOperationException("vendor_a is missing from the synthetic GPT.");

        var image = Path.Combine(env.Root, "vendor_a.img");
        var payload = Enumerable.Range(0, 64 * 1024)
            .Select(index => (byte)(index * 31)).ToArray();
        await File.WriteAllBytesAsync(image, payload);

        await env.Operations.WriteManualPartitionAsync(session, model, part, image, None);

        var write = env.Process.Writes.Single(w => w.Label == "vendor_a");
        TestAssert.Equal(part.Lun, write.Lun, "manual write uses the live LUN");
        TestAssert.Equal(part.StartSector, write.StartSector, "manual write uses the live start sector");
        TestAssert.Equal(part.SectorCount, write.Sectors, "manual write uses the whole partition range");

        var stored = env.Process.WrittenPartitions[(part.Lun, part.StartSector, part.SectorCount)];
        TestAssert.Equal((long)part.SizeBytes, stored.LongLength, "manual write covers the full partition");
        TestAssert.True(stored.AsSpan(0, payload.Length).SequenceEqual(payload),
            "manual write stores the image at the start of the partition");
        TestAssert.True(stored.AsSpan(payload.Length).ToArray()
                .All(value => value == (byte)(0x40 + part.Lun)),
            "manual write leaves the bytes after the image untouched");

        var backups = Directory.GetFiles(Path.Combine(env.Paths.BackupRoot, "prewrite"), "vendor_a_*.img");
        TestAssert.Equal(1, backups.Length, "manual write creates one pre-write backup");
        TestAssert.Equal((long)part.SizeBytes, new FileInfo(backups[0]).Length,
            "pre-write backup covers the whole partition");
        TestAssert.True(File.Exists(backups[0] + ".sha256"),
            "pre-write backup has a SHA-256 sidecar");
    }

    public static async Task SparseImageIsExpandedBeforeWriteAsync()
    {
        using var env = new TestEnvironment(GptSynthetic.Create(
            ("vendor_a", 1200, 1255)));
        var session = env.NewSession();
        var model = env.LoadRedMagic9();
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        var part = ToolboxOperations.FindPartition(tables, "vendor_a")
                   ?? throw new InvalidOperationException("vendor_a is missing from the synthetic GPT.");

        var payload = Enumerable.Range(0, 16 * GptSynthetic.SectorSize)
            .Select(index => (byte)(index * 7)).ToArray();
        var sparse = WriteSparseRawImage(env.Root, "vendor_a.sparse.img", payload);

        await env.Operations.WriteManualPartitionAsync(session, model, part, sparse, None);

        var stored = env.Process.WrittenPartitions[(part.Lun, part.StartSector, part.SectorCount)];
        TestAssert.True(stored.AsSpan(0, payload.Length).SequenceEqual(payload),
            "a sparse image is expanded before the manual write");
        TestAssert.True(stored.AsSpan(payload.Length).ToArray()
                .All(value => value == (byte)(0x40 + part.Lun)),
            "the tail after an expanded sparse image stays untouched");
    }

    public static async Task ExactSlotNameIsRequiredAsync()
    {
        using var env = new TestEnvironment(GptSynthetic.Create(
            ("vendor_a", 1200, 1255),
            ("vendor_b", 1300, 1355)));
        var session = env.NewSession();
        var model = env.LoadRedMagic9();
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);

        TestAssert.True(ToolboxOperations.FindPartition(tables, "vendor") is null,
            "an unslotted name does not resolve to a slotted partition");
        TestAssert.Equal("vendor_a", ToolboxOperations.FindPartition(tables, "VENDOR_A")?.Name,
            "the exact slot name resolves case-insensitively");

        var image = Path.Combine(env.Root, "vendor.img");
        await File.WriteAllBytesAsync(image, new byte[4096]);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.WriteManualPartitionAsync(session, model,
                new PartitionLocation("vendor", 4, 1200, 56, GptSynthetic.SectorSize), image, None),
            "manual write refuses an unslotted name even with matching coordinates");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "refusing an unslotted name performs no EDL write");
    }

    public static async Task UnsafeImagesAreRejectedBeforeWriteAsync()
    {
        using var env = new TestEnvironment(GptSynthetic.Create(
            ("vendor_a", 1200, 1255)));
        var session = env.NewSession();
        var model = env.LoadRedMagic9();
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        var part = ToolboxOperations.FindPartition(tables, "vendor_a")
                   ?? throw new InvalidOperationException("vendor_a is missing from the synthetic GPT.");

        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.WriteManualPartitionAsync(session, model,
                new PartitionLocation("PrimaryGPT", 4, 0, 6, GptSynthetic.SectorSize),
                WriteImage(env.Root, "gpt.img", new byte[4096]), None),
            "the manual flow refuses GPT partitions");

        var oversized = WriteImage(env.Root, "oversized.img", new byte[part.SizeBytes + 1]);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, oversized, None),
            "an oversized image is refused");

        var invalidSparse = WriteImage(env.Root, "sparse.img", [0x3A, 0xFF, 0x26, 0xED, 0, 0, 0, 0]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, invalidSparse, None),
            "a malformed sparse image is refused");

        TestAssert.Equal(0, env.Process.Writes.Count,
            "rejected images perform no EDL write");
    }

    private static string WriteImage(string root, string name, byte[] bytes)
    {
        var path = Path.Combine(root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string WriteSparseRawImage(string root, string name, byte[] payload)
    {
        const int blockSize = GptSynthetic.SectorSize;
        if (payload.Length == 0 || payload.Length % blockSize != 0)
            throw new ArgumentException("Sparse payload must be a non-empty multiple of the block size.");
        var path = Path.Combine(root, name);
        using var stream = File.Create(path);
        var header = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0xED26FF3A);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), 28);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), blockSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)(payload.Length / blockSize));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 1);
        stream.Write(header);

        var chunk = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(chunk, 0xCAC1);
        BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)(payload.Length / blockSize));
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(8), (uint)(12 + payload.Length));
        stream.Write(chunk);
        stream.Write(payload);
        return path;
    }
}
