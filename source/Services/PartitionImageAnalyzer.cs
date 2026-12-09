using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public enum PartitionImageKind
{
    Unknown,
    AndroidBoot,
    VendorBoot,
    Vbmeta,
    Sparse,
    Ext4,
    F2fs,
    Erofs,
    SuperContainer,
    PayloadPackage,
    Archive,
    Lz4Compressed
}

public enum CandidateConfidence
{
    Low,
    Medium,
    High
}

public sealed class PartitionCandidate
{
    public string Label { get; init; } = "";
    public int Lun { get; init; }
    public long SizeBytes { get; init; }
    public string SizeText => FormatSize(SizeBytes);
    public CandidateConfidence Confidence { get; init; }
    public List<string> Reasons { get; init; } = [];
    public List<string> ReasonCodes { get; init; } = [];
    public string? Slot { get; init; }
    public int Score { get; init; }
    public string ConfidenceText => Confidence switch
    {
        CandidateConfidence.High => "High",
        CandidateConfidence.Medium => "Medium",
        _ => "Low"
    };
    public string ReasonsText => string.Join("; ", Reasons);

    internal static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GiB"
            : bytes >= 1024L * 1024
                ? (bytes / (1024.0 * 1024)).ToString("0.##") + " MiB"
                : bytes >= 1024
                    ? (bytes / 1024.0).ToString("0.##") + " KiB"
                    : bytes + " B";
}

public sealed class PartitionImageAnalysis
{
    public string SourcePath { get; init; } = "";
    public PartitionImageKind Kind { get; init; }
    public long OriginalSizeBytes { get; init; }
    public long ExpandedSizeBytes { get; init; }
    public bool IsSparse { get; init; }
    public bool SparseValid { get; init; }
    public string SparseChecksumStatus { get; init; } = "";
    public bool StructuralValid { get; init; } = true;
    public bool HeaderChecksumPresent { get; init; }
    public bool HeaderChecksumVerified { get; init; }
    public bool CrcChunksVerified { get; init; }
    public bool ContentChecksumVerified { get; init; }
    public int? BootHeaderVersion { get; init; }
    public string? MagiskbootSummary { get; init; }
    public bool IsWritableRaw { get; init; } = true;
    /// <summary>Bounded fingerprint of the exact file that was analyzed. Not a full SHA-256.</summary>
    public ImageFileFingerprint? FileFingerprint { get; init; }
    public bool IsSuggestionOnly => true;
    public List<PartitionCandidate> Candidates { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public List<string> WarningCodes { get; init; } = [];
    public DateTimeOffset AnalyzedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string KindText => Kind switch
    {
        PartitionImageKind.AndroidBoot => "Android boot",
        PartitionImageKind.VendorBoot => "Android vendor_boot",
        PartitionImageKind.Vbmeta => "AVB vbmeta",
        PartitionImageKind.Sparse => "Android sparse",
        PartitionImageKind.Ext4 => "ext4 filesystem",
        PartitionImageKind.F2fs => "F2FS filesystem",
        PartitionImageKind.Erofs => "EROFS filesystem",
        PartitionImageKind.SuperContainer => "dynamic super container",
        PartitionImageKind.PayloadPackage => "payload.bin package",
        PartitionImageKind.Archive => "firmware archive",
        PartitionImageKind.Lz4Compressed => "LZ4-compressed image",
        _ => "unknown"
    };
}

/// <summary>
/// Read-only, bounded image classifier. It never writes to a device and never
/// runs a command that modifies the source image. Candidates are hints only:
/// the caller must re-read the live GPT and get explicit user confirmation.
/// </summary>
public sealed class PartitionImageAnalyzer
{
    private const long MagiskbootSizeLimit = 512L * 1024 * 1024;
    private const int MaxCacheEntries = 64;
    private readonly IProcessRunner? _process;
    private readonly PayloadPaths? _paths;
    private readonly Dictionary<string, Lazy<Task<FileProbe>>> _cache =
        new(StringComparer.Ordinal);
    private readonly LinkedList<string> _cacheOrder = new();
    private readonly object _cacheLock = new();

    public PartitionImageAnalyzer(IProcessRunner? process = null, PayloadPaths? paths = null)
    {
        _process = process;
        _paths = paths;
    }

    public Task<PartitionImageAnalysis> AnalyzeAsync(string file,
        IReadOnlyList<PartitionLocation> livePartitions, ToolboxModel? model, CancellationToken ct)
        => AnalyzeCoreAsync(file, livePartitions, model, null, ct);

    internal Task<PartitionImageAnalysis> AnalyzeWithProbeAsync(string file,
        IReadOnlyList<PartitionLocation> livePartitions, ToolboxModel? model,
        string magiskbootPath, CancellationToken ct)
        => AnalyzeCoreAsync(file, livePartitions, model, magiskbootPath, ct);

    private async Task<PartitionImageAnalysis> AnalyzeCoreAsync(string file,
        IReadOnlyList<PartitionLocation> livePartitions, ToolboxModel? model,
        string? magiskbootOverride, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file))
            throw new ArgumentException("An image path is required.", nameof(file));
        var full = Path.GetFullPath(file);
        var info = new FileInfo(full);
        if (!info.Exists) throw new FileNotFoundException("Image file not found.", full);
        if (info.Length == 0)
            return Failure(full, "The selected file is empty.");

        var fingerprint = ImageFileFingerprint.Capture(full);
        var header = ReadHeader(full, 4096, ct);
        var key = string.Join('|', fingerprint.FullPath.ToUpperInvariant(),
            fingerprint.Length, fingerprint.LastWriteTicks,
            fingerprint.HeaderSha256[..16], fingerprint.TailSha256[..16]);
        var lazy = GetOrCreateCacheEntry(key,
            () => new Lazy<Task<FileProbe>>(() => ProbeAsync(full, info, header,
                magiskbootOverride, ct), LazyThreadSafetyMode.ExecutionAndPublication));
        FileProbe probe;
        try
        {
            probe = await lazy.Value;
        }
        catch
        {
            RemoveCacheEntry(key, lazy);
            throw;
        }
        if (!fingerprint.Matches(full))
            throw new InvalidOperationException(
                "The image file changed while it was being analyzed. Analyze it again.");
        return Rank(full, probe, livePartitions, model, fingerprint);
    }

    private Lazy<Task<FileProbe>> GetOrCreateCacheEntry(string key,
        Func<Lazy<Task<FileProbe>>> factory)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var existing))
            {
                _cacheOrder.Remove(key);
                _cacheOrder.AddLast(key);
                return existing;
            }
            var created = factory();
            _cache[key] = created;
            _cacheOrder.AddLast(key);
            while (_cache.Count > MaxCacheEntries && _cacheOrder.First is { } first)
            {
                _cacheOrder.RemoveFirst();
                _cache.Remove(first.Value);
            }
            return created;
        }
    }

    private void RemoveCacheEntry(string key, Lazy<Task<FileProbe>> expected)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var current)
                && ReferenceEquals(current, expected))
            {
                _cache.Remove(key);
                _cacheOrder.Remove(key);
            }
        }
    }

    private async Task<FileProbe> ProbeAsync(string path, FileInfo info, byte[] header,
        string? magiskbootOverride, CancellationToken ct)
    {
        var warnings = new List<string>();
        var warningCodes = new List<string>();
        var kind = DetectKind(path, header, out var evidence);
        var original = info.Length;
        var expanded = original;
        var isSparse = kind == PartitionImageKind.Sparse;
        var sparseValid = true;
        var sparseChecksum = "";
        var structuralValid = true;
        var headerChecksumPresent = false;
        var headerChecksumVerified = false;
        var crcChunksVerified = false;
        var contentChecksumVerified = false;
        int? bootHeaderVersion = null;
        string? magisk = null;

        if (kind == PartitionImageKind.Sparse)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sparse = SparseImage.Validate(path, ct);
                expanded = sparse.ExpandedSize;
                sparseChecksum = sparse.ChecksumStatus;
                headerChecksumPresent = sparse.HeaderChecksumPresent;
                headerChecksumVerified = sparse.HeaderChecksumVerified;
                crcChunksVerified = sparse.Crc32Verified;
                contentChecksumVerified = sparse.ContentVerified;
                var prefix = SparseImage.ReadExpandedPrefix(path, 4, validate: false);
                if (prefix.Length >= 4 && prefix.AsSpan(0, 4).SequenceEqual(
                        new byte[] { 0x67, 0x44, 0x6C, 0x61 }))
                {
                    kind = PartitionImageKind.SuperContainer;
                    warnings.Add(
                        "The sparse image expands to a dynamic super container, not a raw partition image.");
                    warningCodes.Add("super-container");
                }
            }
            catch (Exception ex)
            {
                sparseValid = false;
                structuralValid = false;
                expanded = 0;
                warnings.Add("The sparse image is invalid: " + ex.Message);
                warningCodes.Add("sparse-invalid");
            }
        }
        else if (kind == PartitionImageKind.AndroidBoot && header.Length >= 44)
        {
            bootHeaderVersion = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40));
        }
        else if (kind == PartitionImageKind.VendorBoot && header.Length >= 12)
        {
            bootHeaderVersion = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        }

        var magiskbootPath = magiskbootOverride
                             ?? (_process is not null && _paths is not null
                                 ? _paths.Tool("magiskboot.exe") : null);
        if (kind is PartitionImageKind.AndroidBoot or PartitionImageKind.VendorBoot
            && _process is not null && magiskbootPath is not null
            && original <= MagiskbootSizeLimit)
        {
            var result = await ProbeMagiskbootAsync(path, magiskbootPath, ct);
            magisk = result.Summary;
            if (result.Kind == PartitionImageKind.VendorBoot)
                kind = PartitionImageKind.VendorBoot;
            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                warnings.Add(result.Warning);
                warningCodes.Add(result.WarningCode ?? "magisk-failed");
            }
        }
        else if (kind is PartitionImageKind.AndroidBoot or PartitionImageKind.VendorBoot
                 && original > MagiskbootSizeLimit)
        {
            warnings.Add("The image is larger than the external-analysis limit; magiskboot was not run.");
            warningCodes.Add("magisk-skipped");
        }

        return new FileProbe(kind, original, expanded, isSparse, sparseValid,
            sparseChecksum, structuralValid, headerChecksumPresent, headerChecksumVerified,
            crcChunksVerified, contentChecksumVerified, bootHeaderVersion, magisk, warnings,
            warningCodes);
    }

    private static PartitionImageAnalysis Rank(string path, FileProbe probe,
        IReadOnlyList<PartitionLocation> livePartitions, ToolboxModel? model,
        ImageFileFingerprint fingerprint)
    {
        var warnings = new List<string>(probe.Warnings);
        var warningCodes = new List<string>(probe.WarningCodes);
        var candidates = new List<PartitionCandidate>();
        if (!probe.StructuralValid)
        {
            warnings.Add("The image structure is invalid or incomplete. No target is suggested.");
            if (!warningCodes.Contains("structural-invalid"))
                warningCodes.Add("structural-invalid");
            return Result(path, probe, [], warnings, warningCodes, false, fingerprint);
        }
        var writable = probe.Kind is not (PartitionImageKind.PayloadPackage
            or PartitionImageKind.Archive or PartitionImageKind.SuperContainer
            or PartitionImageKind.Lz4Compressed);
        if (!writable)
        {
            var message = probe.Kind switch
            {
                PartitionImageKind.SuperContainer =>
                    "This is a dynamic super container, not a raw GPT partition image. Use the firmware/super flow.",
                PartitionImageKind.Lz4Compressed =>
                    "This image is LZ4-compressed. Unpack it before flashing; no target is suggested.",
                _ => "This is a firmware package, not a raw partition image. Use the firmware/full-flash flow."
            };
            warnings.Add(message);
            warningCodes.Add(probe.Kind switch
            {
                PartitionImageKind.SuperContainer => "super-container",
                PartitionImageKind.Lz4Compressed => "lz4-compressed",
                _ => "package"
            });
            return new PartitionImageAnalysis
            {
                SourcePath = path,
                Kind = probe.Kind,
                OriginalSizeBytes = probe.OriginalSize,
                ExpandedSizeBytes = probe.ExpandedSize,
                IsSparse = probe.IsSparse,
                SparseValid = probe.SparseValid,
                SparseChecksumStatus = probe.SparseChecksum,
                StructuralValid = probe.StructuralValid,
                HeaderChecksumPresent = probe.HeaderChecksumPresent,
                HeaderChecksumVerified = probe.HeaderChecksumVerified,
                CrcChunksVerified = probe.CrcChunksVerified,
                ContentChecksumVerified = probe.ContentChecksumVerified,
                BootHeaderVersion = probe.BootHeaderVersion,
                MagiskbootSummary = probe.Magiskboot,
                IsWritableRaw = false,
                FileFingerprint = fingerprint,
                Candidates = [],
                Warnings = warnings,
                WarningCodes = warningCodes
            };
        }

        if (livePartitions.Count == 0)
        {
            warnings.Add("The live GPT is empty. Read the partition table before trusting any suggestion.");
            warningCodes.Add("no-gpt");
            return Result(path, probe, candidates, warnings, warningCodes, writable, fingerprint);
        }

        var fileBase = Normalize(path, out var fileSlot);
        var all = livePartitions.ToList();
        var abAmbiguous = fileSlot is null
            && probe.Kind is PartitionImageKind.AndroidBoot
                or PartitionImageKind.VendorBoot or PartitionImageKind.Vbmeta
            && all.Any(p => p.Name.EndsWith("_a", StringComparison.OrdinalIgnoreCase)
                            || p.Name.EndsWith("_b", StringComparison.OrdinalIgnoreCase));
        var largerThanAll = all.All(p => probe.ExpandedSize > p.SizeBytes);
        if (largerThanAll)
        {
            warnings.Add("The image is larger than every live partition. No candidate is safe.");
            warningCodes.Add("image-too-large");
        }

        foreach (var partition in all)
        {
            var labelBase = Normalize(partition.Name, out var labelSlot);
            var exactName = fileBase.Length > 0 && fileBase.Equals(labelBase, StringComparison.Ordinal);
            var family = !exactName && fileBase.Length > 0
                         && (labelBase.Equals(fileBase, StringComparison.Ordinal)
                             || labelBase.StartsWith(fileBase + "_", StringComparison.Ordinal)
                             || fileBase.StartsWith(labelBase + "_", StringComparison.Ordinal));
            var slotMatch = fileSlot is not null && labelSlot is not null
                            && fileSlot.Equals(labelSlot, StringComparison.Ordinal);
            var slotMismatch = fileSlot is not null && labelSlot is not null && !slotMatch;
            var typeFamily = TypeFamily(probe.Kind, labelBase);
            var exactSize = probe.ExpandedSize == partition.SizeBytes;
            var partialSize = probe.ExpandedSize < partition.SizeBytes;
            var tooLarge = probe.ExpandedSize > partition.SizeBytes;
            var nameSignal = exactName || family || typeFamily;
            if (tooLarge) continue;
            if (!nameSignal)
            {
                if (!exactSize
                    || PartitionSafetyPolicy.IsGptMetadata(partition.Name)
                    || PartitionSafetyPolicy.RequiresDeviceIdentity(partition.Name))
                    continue;
                candidates.Add(new PartitionCandidate
                {
                    Label = partition.Name,
                    Lun = partition.Lun,
                    SizeBytes = partition.SizeBytes,
                    Confidence = CandidateConfidence.Low,
                    Reasons = ["exact size only — content/name not identified"],
                    ReasonCodes = ["size-only"],
                    Slot = labelSlot,
                    Score = 3
                });
                continue;
            }

            var score = 0;
            var reasons = new List<string>();
            var reasonCodes = new List<string>();
            if (exactName)
            {
                score += 6;
                reasons.Add("filename exactly matches the GPT label");
                reasonCodes.Add("filename-exact");
            }
            else if (family)
            {
                score += 3;
                reasons.Add("filename matches the partition family");
                reasonCodes.Add("filename-family");
            }
            if (slotMatch)
            {
                score += 2;
                reasons.Add("explicit slot suffix matches");
                reasonCodes.Add("slot-match");
            }
            if (slotMismatch)
            {
                score -= 5;
                reasons.Add("explicit slot suffix does not match");
                reasonCodes.Add("slot-mismatch");
            }
            if (typeFamily)
            {
                score += 2;
                reasons.Add("image type matches this partition family");
                reasonCodes.Add("type-family");
            }
            if (probe.Kind == PartitionImageKind.AndroidBoot
                && labelBase is "boot" or "init_boot" or "recovery" or "vendor_boot")
            {
                reasons.Add("boot magic alone also matches init_boot/recovery");
                reasonCodes.Add("type-ambiguous");
            }
            if (exactSize)
            {
                score += 3;
                reasons.Add("expanded size exactly matches the partition");
                reasonCodes.Add("size-exact");
            }
            else if (partialSize)
            {
                score += 1;
                reasons.Add("image is smaller than the partition; only a partial-size match");
                reasonCodes.Add("size-partial");
            }
            if (model is not null && probe.Kind == PartitionImageKind.AndroidBoot
                && partition.Name.Equals(model.BootPartition, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
                reasons.Add("matches the model's declared boot partition");
                reasonCodes.Add("model-boot");
            }

            var confidence = ScoreConfidence(score,
                exactName, family, slotMatch, slotMismatch, typeFamily, exactSize, probe.Kind,
                fileSlot is not null, abAmbiguous);
            candidates.Add(new PartitionCandidate
            {
                Label = partition.Name,
                Lun = partition.Lun,
                SizeBytes = partition.SizeBytes,
                Confidence = confidence,
                Reasons = reasons,
                ReasonCodes = reasonCodes,
                Slot = labelSlot,
                Score = score
            });
        }

        var candidateCount = candidates.Count;
        candidates = candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.Confidence)
            .ThenBy(c => c.Lun)
            .ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        if (candidateCount > candidates.Count)
        {
            warnings.Add("Only the top 5 candidates are shown. Use the exact partition name for a write.");
            warningCodes.Add("candidates-truncated");
        }

        if (candidates.Count == 0 && !largerThanAll)
        {
            warnings.Add("No live GPT partition matches this image by name, type or size. No target is suggested.");
            warningCodes.Add("no-match");
        }
        if (fileSlot is null && candidates.Any(c => c.Slot is not null)
            && (probe.Kind is PartitionImageKind.AndroidBoot or PartitionImageKind.VendorBoot
                or PartitionImageKind.Vbmeta)
            && livePartitions.Any(p => p.Name.EndsWith("_b", StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add("The filename has no slot suffix and the GPT is A/B. The slot is ambiguous.");
            warningCodes.Add("slot-ambiguous");
        }
        if (probe.Kind == PartitionImageKind.Unknown && candidates.Count > 0)
        {
            warnings.Add("Only filename and size matched; the content signature is unknown.");
            warningCodes.Add("unknown-format");
        }
        if (probe.IsSparse && probe.SparseChecksum is "no-content-checksum")
        {
            warnings.Add("This sparse image has no content checksum; structural validity is not a content proof.");
            warningCodes.Add("sparse-checksum");
        }
        return Result(path, probe, candidates, warnings, warningCodes, writable, fingerprint);
    }

    private static CandidateConfidence ScoreConfidence(int score, bool exactName, bool family,
        bool slotMatch, bool slotMismatch, bool typeFamily, bool exactSize,
        PartitionImageKind kind, bool explicitSlot, bool abAmbiguous)
    {
        if (slotMismatch) return CandidateConfidence.Low;
        if (score >= 11 && exactName && slotMatch && typeFamily && exactSize)
            return CandidateConfidence.High;
        if (!abAmbiguous && score >= 9 && exactName && typeFamily && exactSize && kind
            is PartitionImageKind.AndroidBoot or PartitionImageKind.VendorBoot)
            return CandidateConfidence.High;
        if (!abAmbiguous && score >= 9 && exactName && typeFamily && exactSize && explicitSlot)
            return CandidateConfidence.High;
        if (score >= 6 && (exactName || family) && (typeFamily || kind == PartitionImageKind.Unknown))
            return CandidateConfidence.Medium;
        if (score >= 6 && exactName && exactSize)
            return CandidateConfidence.Medium;
        return CandidateConfidence.Low;
    }

    private static PartitionImageAnalysis Result(string path, FileProbe probe,
        List<PartitionCandidate> candidates, List<string> warnings, List<string> warningCodes,
        bool writable, ImageFileFingerprint fingerprint) =>
        new()
        {
            SourcePath = path,
            Kind = probe.Kind,
            OriginalSizeBytes = probe.OriginalSize,
            ExpandedSizeBytes = probe.ExpandedSize,
            IsSparse = probe.IsSparse,
            SparseValid = probe.SparseValid,
            SparseChecksumStatus = probe.SparseChecksum,
            StructuralValid = probe.StructuralValid,
            HeaderChecksumPresent = probe.HeaderChecksumPresent,
            HeaderChecksumVerified = probe.HeaderChecksumVerified,
            CrcChunksVerified = probe.CrcChunksVerified,
            ContentChecksumVerified = probe.ContentChecksumVerified,
            BootHeaderVersion = probe.BootHeaderVersion,
            MagiskbootSummary = probe.Magiskboot,
            IsWritableRaw = writable,
            FileFingerprint = fingerprint,
            Candidates = candidates,
            Warnings = warnings,
            WarningCodes = warningCodes
        };

    private static PartitionImageAnalysis Failure(string path, string message) =>
        new()
        {
            SourcePath = path,
            Kind = PartitionImageKind.Unknown,
            StructuralValid = false,
            IsWritableRaw = false,
            Warnings = [message],
            WarningCodes = ["unknown-format"]
        };

    private static PartitionImageKind DetectKind(string path, byte[] header, out string evidence)
    {
        evidence = "magic";
        if (header.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(header) == SparseImage.Magic)
            return PartitionImageKind.Sparse;
        if (header.Length >= 8 && header.AsSpan(0, 8).SequenceEqual("ANDROID!"u8))
            return PartitionImageKind.AndroidBoot;
        if (header.Length >= 8 && header.AsSpan(0, 8).SequenceEqual("VNDRBOOT"u8))
            return PartitionImageKind.VendorBoot;
        if (header.Length >= 4 && header.AsSpan(0, 4).SequenceEqual("AVB0"u8))
            return PartitionImageKind.Vbmeta;
        if (header.Length >= 4 && (header.AsSpan(0, 4).SequenceEqual(new byte[]
                { 0x04, 0x22, 0x4D, 0x18 })
            || header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x02, 0x21, 0x4C, 0x18 })))
            return PartitionImageKind.Lz4Compressed;
        if (header.Length >= 4 && header.AsSpan(0, 4).SequenceEqual("CrAU"u8))
            return PartitionImageKind.PayloadPackage;
        if (header.Length >= 4 && header.AsSpan(0, 4).SequenceEqual("PK\x03\x04"u8))
            return PartitionImageKind.Archive;
        if (header.Length >= 6 && header.AsSpan(0, 6).SequenceEqual(new byte[]
                { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }))
            return PartitionImageKind.Archive;
        if (header.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x616C4467)
            return PartitionImageKind.SuperContainer;
        if (header.Length >= 0x438 + 2
            && BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x438)) == 0xEF53)
            return PartitionImageKind.Ext4;
        if (header.Length >= 0x400 + 4
            && BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x400)) == 0xF2F52010)
            return PartitionImageKind.F2fs;
        if (header.Length >= 0x400 + 4
            && BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x400)) == 0xE0F5E1E2)
            return PartitionImageKind.Erofs;
        if (header.Length >= 8 && header.AsSpan(0, 8).SequenceEqual("\x7fELF"u8))
            return PartitionImageKind.Unknown;
        evidence = "none";
        return PartitionImageKind.Unknown;
    }

    private static bool TypeFamily(PartitionImageKind kind, string label)
    {
        if (kind == PartitionImageKind.AndroidBoot)
            return label is "boot" or "init_boot" or "recovery" or "vendor_boot";
        if (kind == PartitionImageKind.VendorBoot)
            return label == "vendor_boot";
        if (kind == PartitionImageKind.Vbmeta)
            return label.StartsWith("vbmeta", StringComparison.Ordinal);
        if (kind is PartitionImageKind.Ext4 or PartitionImageKind.F2fs or PartitionImageKind.Erofs
            or PartitionImageKind.Sparse)
            return label is "system" or "system_ext" or "vendor" or "product" or "odm"
                or "super" or "system_dlkm" or "vendor_dlkm" or "odm_dlkm" or "my_bigball"
                or "my_heytap" or "my_product" or "my_stock" or "my_manifest";
        return false;
    }

    internal static string Normalize(string path, out string? slot)
    {
        var name = StripKnownExtensions(Path.GetFileName(path)).ToLowerInvariant()
            .Replace('-', '_').Replace(' ', '_');
        slot = null;
        if (name.Length > 2 && name.EndsWith("_a", StringComparison.Ordinal))
        {
            slot = "a";
            name = name[..^2];
        }
        else if (name.Length > 2 && name.EndsWith("_b", StringComparison.Ordinal))
        {
            slot = "b";
            name = name[..^2];
        }
        return name;
    }

    private static string StripKnownExtensions(string name)
    {
        var result = name;
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var ext in new[]
                     {
                         ".img", ".bin", ".sparse", ".zip", ".7z", ".tar", ".gz", ".lz4"
                     })
            {
                if (!result.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) continue;
                result = result[..^ext.Length];
                changed = true;
            }
        }
        return result;
    }

    private static byte[] ReadHeader(string path, int max, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.SequentialScan);
        var length = (int)Math.Min(max, stream.Length);
        var data = new byte[length];
        var read = 0;
        while (read < length)
        {
            ct.ThrowIfCancellationRequested();
            var n = stream.Read(data, read, length - read);
            if (n == 0) break;
            read += n;
        }
        return read == length ? data : data[..read];
    }

    private async Task<MagiskProbe> ProbeMagiskbootAsync(string path, string tool,
        CancellationToken ct)
    {
        if (!File.Exists(tool))
            return new MagiskProbe(PartitionImageKind.Unknown, null,
                "The bundled magiskboot.exe is missing; header analysis is incomplete.",
                "magisk-missing");
        var work = Path.Combine(Path.GetTempPath(), "zte-toolbox-analyze-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = await _process!.RunAsync(tool, ["unpack", "-n", "-h", path], work,
                "image-analyze", TimeSpan.FromSeconds(10), ct);
            if (result.Cancelled)
                throw new OperationCanceledException(ct);
            if (result.TimedOut)
                return new MagiskProbe(PartitionImageKind.Unknown, null,
                    "magiskboot timed out; the result is partial.", "magisk-timeout");
            var header = Path.Combine(work, "header");
            var summary = File.Exists(header)
                ? string.Join(" | ", File.ReadLines(header).Take(3)
                    .Where(line => !string.IsNullOrWhiteSpace(line)))
                : result.Output.Trim().Split('\n').FirstOrDefault() ?? "";
            if (result.ExitCode == 3)
                return new MagiskProbe(PartitionImageKind.VendorBoot,
                    string.IsNullOrWhiteSpace(summary) ? "vendor_boot header" : summary, null, null);
            if (result.ExitCode is 0 or 1 or 2)
                return new MagiskProbe(PartitionImageKind.AndroidBoot,
                    string.IsNullOrWhiteSpace(summary) ? "boot header parsed" : summary, null, null);
            return new MagiskProbe(PartitionImageKind.Unknown, null,
                $"magiskboot exited with code {result.ExitCode}; the result is partial.",
                "magisk-failed");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new MagiskProbe(PartitionImageKind.Unknown, null,
                "magiskboot probe failed: " + ex.Message, "magisk-failed");
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    private sealed record FileProbe(PartitionImageKind Kind, long OriginalSize,
        long ExpandedSize, bool IsSparse, bool SparseValid, string SparseChecksum,
        bool StructuralValid, bool HeaderChecksumPresent, bool HeaderChecksumVerified,
        bool CrcChunksVerified, bool ContentChecksumVerified, int? BootHeaderVersion,
        string? Magiskboot, List<string> Warnings, List<string> WarningCodes);

    private sealed record MagiskProbe(PartitionImageKind Kind, string? Summary,
        string? Warning, string? WarningCode);
}
