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
        TestAssert.Equal((ulong)(payload.Length / part.SectorSize), write.Sectors,
            "manual write sends exactly the image sector count, not the whole partition");

        var stored = env.Process.ReadVirtual(part.Lun, part.StartSector, part.SectorCount,
            part.SectorSize);
        TestAssert.Equal((long)part.SizeBytes, stored.LongLength, "readback covers the full partition");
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

    public static async Task SectorBoundaryWritesAreExactAsync()
    {
        using var env = new TestEnvironment(GptSynthetic.Create(
            ("vendor_a", 1200, 1255)));
        var session = env.NewSession();
        var model = env.LoadRedMagic9();
        var tables = await env.Operations.ReadPartitionMapAsync(session, None);
        var part = ToolboxOperations.FindPartition(tables, "vendor_a")
                   ?? throw new InvalidOperationException("vendor_a is missing from the synthetic GPT.");

        var oneSector = Enumerable.Repeat((byte)0x11, part.SectorSize).ToArray();
        var onePath = WriteImage(env.Root, "vendor-one-sector.img", oneSector);
        await env.Operations.WriteManualPartitionAsync(session, model, part, onePath, None);
        var oneWrite = env.Process.Writes.Last();
        TestAssert.Equal(1UL, oneWrite.Sectors, "a one-sector image writes exactly one sector");
        var afterOne = env.Process.ReadVirtual(part.Lun, part.StartSector, part.SectorCount,
            part.SectorSize);
        TestAssert.True(afterOne.AsSpan(part.SectorSize).ToArray()
                .All(value => value == (byte)(0x40 + part.Lun)),
            "a one-sector partial write leaves the rest of the partition untouched");

        var exact = Enumerable.Repeat((byte)0x22, checked((int)part.SizeBytes)).ToArray();
        var exactPath = WriteImage(env.Root, "vendor-exact.img", exact);
        await env.Operations.WriteManualPartitionAsync(session, model, part, exactPath, None);
        var exactWrite = env.Process.Writes.Last();
        TestAssert.Equal(part.SectorCount, exactWrite.Sectors,
            "an exact-size image writes the full partition sector count");
        TestAssert.True(env.Process.ReadVirtual(part.Lun, part.StartSector, part.SectorCount,
                part.SectorSize).SequenceEqual(exact),
            "an exact-size write stores every byte");

        var writes = env.Process.Writes.Count;
        var unaligned = WriteImage(env.Root, "vendor-unaligned.img", new byte[part.SectorSize + 1]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, unaligned, None),
            "an image one byte past a sector boundary is refused before Firehose");
        TestAssert.Equal(writes, env.Process.Writes.Count,
            "an unaligned image performs no EDL write");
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

        var stored = env.Process.ReadVirtual(part.Lun, part.StartSector, part.SectorCount,
            part.SectorSize);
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

        var oversizedSparse = WriteSparseRawImage(env.Root, "too-large.sparse.img",
            new byte[part.SizeBytes + part.SectorSize]);
        await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, oversizedSparse, None),
            "a sparse image larger than the live target is refused before expansion");
        TestAssert.Equal(0, env.Process.Writes.Count,
            "an oversized sparse image performs no EDL write");

        var invalidSparse = WriteImage(env.Root, "sparse.img", [0x3A, 0xFF, 0x26, 0xED, 0, 0, 0, 0]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, invalidSparse, None),
            "a malformed sparse image is refused");

        var payload = WriteImage(env.Root, "payload.bin",
            [.. "CrAU"u8, .. new byte[4092]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, payload, None),
            "a payload.bin package is refused");

        var zip = WriteImage(env.Root, "firmware.bin",
            [.. "PK\x03\x04"u8, .. new byte[4092]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, zip, None),
            "a renamed ZIP archive is refused");

        var sevenZip = WriteImage(env.Root, "firmware.7z",
            [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, .. new byte[4090]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, sevenZip, None),
            "a 7z archive is refused");

        var tar = new byte[4096];
        "ustar"u8.CopyTo(tar.AsSpan(257));
        var tarPath = WriteImage(env.Root, "firmware.tar.bin", tar);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, tarPath, None),
            "a TAR archive is refused");

        var xml = WriteImage(env.Root, "rawprogram.bin",
            [.. "<?xml version=\"1.0\"?><data/>"u8, .. new byte[4000]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, xml, None),
            "an XML file is refused");

        var super = WriteImage(env.Root, "super.img",
            [0x67, 0x44, 0x6C, 0x61, .. new byte[4092]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, super, None),
            "a raw dynamic super container is refused");

        var sparseSuper = WriteSparseRawImage(env.Root, "super.sparse.img",
            [0x67, 0x44, 0x6C, 0x61, .. new byte[GptSynthetic.SectorSize - 4]]);
        await TestAssert.ThrowsAsync<InvalidDataException>(
            () => env.Operations.WriteManualPartitionAsync(session, model, part, sparseSuper, None),
            "a sparse dynamic super container is refused");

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
