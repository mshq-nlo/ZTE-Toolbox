using System.Buffers.Binary;
using System.IO;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

public static class ImageAnalyzerTests
{
    public static async Task ClassificationAndCandidatesAsync()
    {
        using var env = new TestEnvironment();
        var analyzer = new PartitionImageAnalyzer(env.Process, env.Paths);
        var boot = Path.Combine(env.Root, "boot_a.img");
        File.WriteAllBytes(boot, AndroidBoot(4096, 4));
        var live = new List<PartitionLocation>
        {
            new("boot_a", 0, 100, 1, 4096),
            new("boot_b", 0, 200, 1, 4096),
            new("system", 0, 300, 1, 4096)
        };
        var tool = Path.Combine(env.Root, "magiskboot.exe");
        File.WriteAllBytes(tool, [0]);

        var analysis = await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool,
            CancellationToken.None);
        TestAssert.True(analysis.Kind == PartitionImageKind.AndroidBoot,
            "ANDROID! is classified as a boot image");
        TestAssert.Equal(4, analysis.BootHeaderVersion ?? -1, "the boot header version is read");
        TestAssert.True(analysis.IsWritableRaw, "a raw boot image is writable");
        TestAssert.True(analysis.Candidates.Count >= 2, "boot family candidates are offered");
        TestAssert.Equal("boot_a", analysis.Candidates[0].Label,
            "the exact filename/label wins the ranking");
        TestAssert.True(analysis.Candidates[0].Confidence == CandidateConfidence.High,
            "an exact name, slot, type and size produce high confidence");
        TestAssert.True(analysis.Candidates[0].ReasonCodes.Contains("filename-exact"),
            "the exact-filename reason is recorded");
        TestAssert.False(analysis.Warnings.Any(w => w.Contains("slot is ambiguous")),
            "an explicit slot is not reported as ambiguous");

        var before = env.Process.Commands.Count(c => c.Source == "image-analyze");
        await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool, CancellationToken.None);
        await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool, CancellationToken.None);
        TestAssert.Equal(before,
            env.Process.Commands.Count(c => c.Source == "image-analyze"),
            "the bounded probe cache reuses the same file without rerunning magiskboot");

        var zip = Path.Combine(env.Root, "firmware.zip");
        File.WriteAllBytes(zip, "PK\x03\x04"u8.ToArray().Concat(new byte[64]).ToArray());
        var package = await analyzer.AnalyzeWithProbeAsync(zip, live, null, tool,
            CancellationToken.None);
        TestAssert.True(package.Kind == PartitionImageKind.Archive,
            "a ZIP header is classified as a package");
        TestAssert.False(package.IsWritableRaw, "a package must not be written as a raw partition");
        TestAssert.True(package.WarningCodes.Contains("package"), "the package warning is explicit");

        var sparsePath = Path.Combine(env.Root, "system.img");
        File.WriteAllBytes(sparsePath, SparseRaw(4096, new byte[4096]));
        var sparse = await analyzer.AnalyzeWithProbeAsync(sparsePath, live, null, tool,
            CancellationToken.None);
        TestAssert.True(sparse.Kind == PartitionImageKind.Sparse, "sparse magic is detected");
        TestAssert.True(sparse.IsSparse && sparse.SparseValid,
            "the sparse image validates: " + string.Join(" | ", sparse.Warnings));
        TestAssert.True(sparse.StructuralValid, "the sparse structure is explicitly valid");
        TestAssert.False(sparse.HeaderChecksumPresent,
            "a zero sparse header checksum is reported as not provided");
        TestAssert.False(sparse.ContentChecksumVerified,
            "structural validity is not reported as content verification");
        TestAssert.Equal(4096L, sparse.ExpandedSizeBytes, "the sparse expanded size is reported");
        TestAssert.Equal("system", sparse.Candidates[0].Label,
            "a sparse OS image is matched to an OS partition");

        var superData = new byte[4096];
        new byte[] { 0x67, 0x44, 0x6C, 0x61 }.CopyTo(superData, 0);
        var sparseSuperPath = Path.Combine(env.Root, "super.sparse.img");
        File.WriteAllBytes(sparseSuperPath, SparseRaw(4096, superData));
        var sparseSuper = await analyzer.AnalyzeWithProbeAsync(sparseSuperPath, live, null, tool,
            CancellationToken.None);
        TestAssert.True(sparseSuper.Kind == PartitionImageKind.SuperContainer,
            "a sparse image that expands to a super container is classified as super");
        TestAssert.False(sparseSuper.IsWritableRaw,
            "a sparse super container must not be written as a raw partition");
        TestAssert.True(sparseSuper.WarningCodes.Contains("super-container"),
            "the sparse super warning is explicit");

        var invalidSparsePath = Path.Combine(env.Root, "broken.sparse.img");
        File.WriteAllBytes(invalidSparsePath, SparseRaw(4096, new byte[4096]).AsSpan(0, 40).ToArray());
        var invalidSparse = await analyzer.AnalyzeWithProbeAsync(invalidSparsePath, live, null, tool,
            CancellationToken.None);
        TestAssert.False(invalidSparse.StructuralValid,
            "an invalid sparse image is structurally invalid");
        TestAssert.False(invalidSparse.IsWritableRaw,
            "an invalid sparse image is never writable");
        TestAssert.True(invalidSparse.WarningCodes.Contains("sparse-invalid"),
            "the invalid sparse warning is explicit");

        var unknownLive = await analyzer.AnalyzeWithProbeAsync(boot, [], null, tool,
            CancellationToken.None);
        TestAssert.True(unknownLive.WarningCodes.Contains("no-gpt"),
            "analysis without a live GPT warns instead of guessing");
    }

    public static async Task MagiskbootVendorBootAndFailureAsync()
    {
        using var env = new TestEnvironment();
        var analyzer = new PartitionImageAnalyzer(env.Process, env.Paths);
        var boot = Path.Combine(env.Root, "vendor_boot.img");
        File.WriteAllBytes(boot, AndroidBoot(4096, 4));
        var tool = Path.Combine(env.Root, "magiskboot.exe");
        File.WriteAllBytes(tool, [0]);
        var live = new List<PartitionLocation>
        {
            new("boot_a", 0, 100, 1, 4096),
            new("boot_b", 0, 200, 1, 4096),
            new("vendor_boot_a", 0, 300, 1, 4096),
            new("vendor_boot_b", 0, 400, 1, 4096)
        };

        env.Process.MagiskbootExitCode = 3;
        var vendor = await new PartitionImageAnalyzer(env.Process, env.Paths)
            .AnalyzeWithProbeAsync(boot, live, null, tool, CancellationToken.None);
        TestAssert.True(vendor.Kind == PartitionImageKind.VendorBoot,
            "magiskboot exit code 3 identifies a vendor_boot image");
        TestAssert.True(vendor.WarningCodes.Contains("slot-ambiguous"),
            "a no-slot boot image in an A/B GPT is flagged as ambiguous");
        TestAssert.True(vendor.MagiskbootSummary?.Length > 0,
            "the magiskboot summary is retained");
        TestAssert.False(vendor.Candidates.Any(c => c.Confidence == CandidateConfidence.High),
            "a no-slot boot image is never high confidence in an A/B GPT");

        env.Process.MagiskbootExitCode = 9;
        var failed = await new PartitionImageAnalyzer(env.Process, env.Paths)
            .AnalyzeWithProbeAsync(boot, live, null, tool, CancellationToken.None);
        TestAssert.True(failed.WarningCodes.Contains("magisk-failed"),
            "an unknown magiskboot exit code is a partial-analysis warning");

        var missingTool = await new PartitionImageAnalyzer(env.Process, env.Paths)
            .AnalyzeWithProbeAsync(boot, live, null,
                Path.Combine(env.Root, "missing-magiskboot.exe"), CancellationToken.None);
        TestAssert.True(missingTool.WarningCodes.Contains("magisk-missing"),
            "a missing magiskboot is reported as partial analysis");
    }

    public static async Task FingerprintInvalidationAndEvictionAsync()
    {
        using var env = new TestEnvironment();
        var analyzer = new PartitionImageAnalyzer(env.Process, env.Paths);
        var boot = Path.Combine(env.Root, "boot_a.img");
        var originalTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.WriteAllBytes(boot, AndroidBoot(8192, 4));
        File.SetLastWriteTimeUtc(boot, originalTime);
        var tool = Path.Combine(env.Root, "magiskboot.exe");
        File.WriteAllBytes(tool, [0]);
        var live = new List<PartitionLocation> { new("boot_a", 0, 100, 2, 4096) };

        var first = await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool,
            CancellationToken.None);
        TestAssert.True(first.FileFingerprint is not null,
            "the analysis records a bounded file fingerprint");
        var commands = env.Process.Commands.Count(c => c.Source == "image-analyze");
        var cached = await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool,
            CancellationToken.None);
        TestAssert.Equal(commands,
            env.Process.Commands.Count(c => c.Source == "image-analyze"),
            "an unchanged file reuses the cached probe");

        var bytes = AndroidBoot(8192, 9);
        bytes[^1] = 0x7F;
        File.WriteAllBytes(boot, bytes);
        File.SetLastWriteTimeUtc(boot, originalTime);
        var changed = await analyzer.AnalyzeWithProbeAsync(boot, live, null, tool,
            CancellationToken.None);
        TestAssert.False(first.FileFingerprint!.Matches(boot),
            "the old fingerprint is invalid after a same-size, same-mtime edit");
        TestAssert.True(changed.FileFingerprint!.HeaderSha256 != first.FileFingerprint.HeaderSha256
                        || changed.FileFingerprint.TailSha256 != first.FileFingerprint.TailSha256,
            "header or tail hashing detects the replacement");
        TestAssert.Equal(commands + 1,
            env.Process.Commands.Count(c => c.Source == "image-analyze"),
            "a changed file is probed again instead of reusing stale results");

        var firstPath = boot;
        for (var index = 0; index < 65; index++)
        {
            var path = Path.Combine(env.Root, "cache-" + index + ".img");
            File.WriteAllBytes(path, AndroidBoot(4096, (uint)(100 + index)));
            await analyzer.AnalyzeWithProbeAsync(path, live, null, tool,
                CancellationToken.None);
        }
        var beforeOld = env.Process.Commands.Count(c => c.Source == "image-analyze");
        await analyzer.AnalyzeWithProbeAsync(firstPath, live, null, tool,
            CancellationToken.None);
        TestAssert.Equal(beforeOld + 1,
            env.Process.Commands.Count(c => c.Source == "image-analyze"),
            "the bounded LRU evicts old entries instead of growing without limit");
    }

    public static async Task SizeOnlyAndLz4SafetyAsync()
    {
        using var env = new TestEnvironment();
        var analyzer = new PartitionImageAnalyzer(env.Process, env.Paths);
        var live = new List<PartitionLocation>
        {
            new("system", 0, 300, 1, 4096),
            new("vendor_os", 0, 400, 1, 4096)
        };

        var unknown = Path.Combine(env.Root, "mystery.bin");
        File.WriteAllBytes(unknown, new byte[4096]);
        var analysis = await analyzer.AnalyzeAsync(unknown, live, null, CancellationToken.None);
        TestAssert.True(analysis.Candidates.Count >= 2,
            "an unknown image with an exact size lists possible targets");
        TestAssert.True(analysis.Candidates.All(c => c.Confidence == CandidateConfidence.Low),
            "a size-only match is never above low confidence");
        TestAssert.True(analysis.Candidates.All(c => c.ReasonCodes.Contains("size-only")),
            "a size-only match says that content and name were not identified");
        TestAssert.True(analysis.WarningCodes.Contains("unknown-format"),
            "an unknown signature is reported");

        var oversized = Path.Combine(env.Root, "too-large.bin");
        File.WriteAllBytes(oversized, new byte[8192]);
        var tooLarge = await analyzer.AnalyzeAsync(oversized, live, null, CancellationToken.None);
        TestAssert.Equal(0, tooLarge.Candidates.Count,
            "an image larger than every candidate gets no suggestion");
        TestAssert.True(tooLarge.WarningCodes.Contains("image-too-large"),
            "the oversized warning is explicit");

        var lz4 = Path.Combine(env.Root, "boot.img.lz4");
        File.WriteAllBytes(lz4, [0x04, 0x22, 0x4D, 0x18, .. new byte[128]]);
        var compressed = await analyzer.AnalyzeAsync(lz4, live, null, CancellationToken.None);
        TestAssert.True(compressed.Kind == PartitionImageKind.Lz4Compressed,
            "an LZ4 frame is classified as compressed");
        TestAssert.False(compressed.IsWritableRaw,
            "a compressed image is not written as if it were raw");
        TestAssert.Equal(0, compressed.Candidates.Count,
            "a compressed image never guesses a partition");
        TestAssert.True(compressed.WarningCodes.Contains("lz4-compressed"),
            "the compressed-image warning is explicit");

        var invalid = Path.Combine(env.Root, "vendor_boot.img.lz4");
        File.WriteAllBytes(invalid, [0x04, 0x22, 0x4D, 0x18, 0xFF, 0x00, 0x01]);
        var invalidFrame = await analyzer.AnalyzeAsync(invalid, live, null,
            CancellationToken.None);
        TestAssert.Equal(0, invalidFrame.Candidates.Count,
            "an unsupported or invalid LZ4 stream is still never guessed");

        var normalized = PartitionImageAnalyzer.Normalize("boot_a.img.lz4", out var slot);
        TestAssert.Equal("boot", normalized, "nested image extensions are stripped recursively");
        TestAssert.Equal("a", slot, "the slot suffix is still recognized after stripping");
    }

    public static async Task PayloadAndCancellationAsync()
    {
        using var env = new TestEnvironment();
        var analyzer = new PartitionImageAnalyzer(env.Process, env.Paths);
        var payload = Path.Combine(env.Root, "payload.bin");
        File.WriteAllBytes(payload, "CrAU"u8.ToArray().Concat(new byte[64]).ToArray());
        var result = await analyzer.AnalyzeAsync(payload, [], null, CancellationToken.None);
        TestAssert.True(result.Kind == PartitionImageKind.PayloadPackage,
            "a payload header is classified as a payload package");
        TestAssert.False(result.IsWritableRaw, "a payload is not a raw partition image");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await TestAssert.ThrowsAsync<OperationCanceledException>(() =>
                analyzer.AnalyzeAsync(payload, [], null, cts.Token),
            "analysis observes cancellation");
    }

    private static byte[] AndroidBoot(int size, uint version)
    {
        var data = new byte[size];
        "ANDROID!"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(40), version);
        return data;
    }

    private static byte[] SparseRaw(uint blockSize, byte[] data)
    {
        var dataSize = data.Length;
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write(0xED26FF3Au);
        writer.Write((ushort)1);
        writer.Write((ushort)0);
        writer.Write((ushort)28);
        writer.Write((ushort)12);
        writer.Write(blockSize);
        writer.Write(1u);
        writer.Write(1u);
        writer.Write(0u);
        writer.Write((ushort)0xCAC1);
        writer.Write((ushort)0);
        writer.Write(1u);
        writer.Write((uint)(12 + dataSize));
        writer.Write(data);
        return memory.ToArray();
    }
}
