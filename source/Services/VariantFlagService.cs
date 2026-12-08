using System.Globalization;
using System.IO;
using System.Text;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

/// <summary>
/// Reads the "custom variant" tables that ZTE Family Toolbox 1.3.1 ships in
/// <c>res\{product}\variantflag.csv</c> and knows how to apply them to a <c>ztecfg</c> image.
/// </summary>
public sealed class VariantFlagService
{
    /// <summary>Offset of the 32-byte variant identifier inside the <c>ztecfg</c> partition.</summary>
    public const int FlagOffset = 4320;

    /// <summary>Length of the variant identifier in bytes.</summary>
    public const int FlagLength = 32;

    /// <summary>File name used by the original toolbox.</summary>
    public const string TableFileName = "variantflag.csv";

    private static readonly char[] Brackets = ['[', ']'];

    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    static VariantFlagService()
    {
        // GB18030 (code page 936) is needed for stock tables that were not converted to UTF-8.
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch { /* the provider is optional: UTF-8 tables keep working */ }
    }

    public VariantFlagService(PayloadPaths paths, LogService log)
    {
        _paths = paths;
        _log = log;
    }

    /// <summary>Path of the variant table for the model, or <c>null</c> when the model has none.</summary>
    public string? TablePath(ToolboxModel model)
    {
        if (string.IsNullOrWhiteSpace(model.Product)) return null;
        var path = Path.Combine(_paths.ModelDirectory(model.Product), TableFileName);
        return File.Exists(path) ? path : null;
    }

    public bool Supports(ToolboxModel? model) => model is not null && TablePath(model) is not null;

    /// <summary>Loads every variant of the model. Returns an empty list when the model has no table.</summary>
    public IReadOnlyList<VariantFlagEntry> Load(ToolboxModel? model)
    {
        if (model is null) return [];
        var path = TablePath(model);
        if (path is null) return [];

        string text;
        try
        {
            text = ReadAllText(path);
        }
        catch (Exception ex)
        {
            _log.Warn("variant", $"Cannot read {path}: {ex.Message}");
            return [];
        }

        var lines = text.Split('\n');
        var (codeIndex, nameIndex, hexIndex) = ParseHeader(lines);
        var result = new List<VariantFlagEntry>();
        var hexCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0 || !line.StartsWith('[')) continue;

            var fields = line.Split(',');
            if (fields.Length > 1 && fields[1].TrimStart().StartsWith('[')) continue; // header row

            var code = Field(fields, codeIndex).Trim().Trim(Brackets);
            if (string.IsNullOrWhiteSpace(code) || code.Equals("-", StringComparison.Ordinal)) continue;

            var name = Field(fields, nameIndex).Trim();
            var hex = Field(fields, hexIndex).Trim();
            if (!TryParseHex(hex, out var bytes))
            {
                _log.Warn("variant", $"Skipping {model.Product} variant {code}: the hex value is not 32 bytes.");
                continue;
            }

            hexCounts[hex] = hexCounts.TryGetValue(hex, out var count) ? count + 1 : 1;
            result.Add(new VariantFlagEntry
            {
                Code = code,
                RawName = name,
                Hex = hex.ToUpperInvariant(),
                Bytes = bytes
            });
        }

        if (result.Count == 0) return result;

        return result
            .Select(entry => new VariantFlagEntry
            {
                Code = entry.Code,
                RawName = entry.RawName,
                Hex = entry.Hex,
                Bytes = entry.Bytes,
                HasDuplicateHex = hexCounts.TryGetValue(entry.Hex, out var c) && c > 1
            })
            .ToList();
    }

    /// <summary>Finds the table row that matches the code currently stored in the partition.</summary>
    public static VariantFlagEntry? FindByCode(IReadOnlyList<VariantFlagEntry> entries, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var value = code.Trim();
        return entries.FirstOrDefault(e => e.Code.Equals(value, StringComparison.OrdinalIgnoreCase))
               ?? entries.FirstOrDefault(e => e.AsciiCode.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Decodes the 32 raw bytes into the readable variant code.</summary>
    public static string DecodeFlag(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > FlagLength) buffer = buffer[..FlagLength];
        var builder = new StringBuilder(buffer.Length);
        foreach (var b in buffer)
        {
            if (b == 0) break;
            builder.Append((char)b);
        }
        return builder.ToString().Trim();
    }

    /// <summary>Reads the current variant code out of a <c>ztecfg</c> partition image.</summary>
    public static string ReadFlag(string imagePath)
    {
        using var stream = File.OpenRead(imagePath);
        return ReadFlag(stream);
    }

    public static string ReadFlag(Stream stream)
    {
        if (stream.Length < FlagOffset + FlagLength)
            throw new InvalidOperationException(
                "The ztecfg image is smaller than the variant flag offset (4320 + 32 bytes).");
        stream.Seek(FlagOffset, SeekOrigin.Begin);
        var buffer = new byte[FlagLength];
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);
            if (count == 0)
                throw new InvalidDataException(
                    "The ztecfg image ended before the complete 32-byte variant flag was read.");
            read += count;
        }
        return DecodeFlag(buffer);
    }

    /// <summary>Overwrites the 32 bytes at the offset with the selected variant.</summary>
    public static void WriteFlag(string imagePath, VariantFlagEntry entry)
    {
        if (entry.Bytes.Length != FlagLength)
            throw new ArgumentException("The variant must be exactly 32 bytes.", nameof(entry));

        using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length < FlagOffset + FlagLength)
            throw new InvalidOperationException("The ztecfg image is too small for the variant flag.");
        stream.Seek(FlagOffset, SeekOrigin.Begin);
        stream.Write(entry.Bytes, 0, FlagLength);
        stream.Flush(true);
    }

    /// <summary>Parses a 64-character hex string into 32 bytes; shorter values are zero-padded.</summary>
    public static bool TryParseHex(string? hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var value = hex.Trim();
        if (value.Length > FlagLength * 2) return false;
        value = value.PadRight(FlagLength * 2, '0');
        if (value.Length % 2 != 0) return false;

        var buffer = new byte[value.Length / 2];
        for (var i = 0; i < buffer.Length; i++)
        {
            if (!byte.TryParse(value.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                    out buffer[i]))
                return false;
        }
        if (buffer.Length != FlagLength) return false;
        bytes = buffer;
        return true;
    }

    private static (int Code, int Name, int Hex) ParseHeader(IEnumerable<string> lines)
    {
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0 || !line.StartsWith('[')) continue;
            var fields = line.Split(',').Select(f => f.Trim().Trim(Brackets)).ToArray();
            if (fields.Length < 3) continue;
            if (!fields.Any(f => f.Equals("variantflag_str", StringComparison.OrdinalIgnoreCase))) continue;

            var code = IndexOf(fields, "variantflag_str");
            var name = IndexOf(fields, "variantflag_name");
            var hex = IndexOf(fields, "variantflag_hex");
            if (code < 0 || hex < 0) continue;
            return (code, name < 0 ? code : name, hex);
        }
        return (0, 1, 2);
    }

    private static int IndexOf(string[] fields, string wanted) =>
        Array.FindIndex(fields, f => f.Equals(wanted, StringComparison.OrdinalIgnoreCase));

    private static string Field(string[] fields, int index) =>
        index >= 0 && index < fields.Length ? fields[index] : "";

    private static string ReadAllText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            // Stock files are GB18030; the codes and hex columns are still ASCII either way.
        }

        try { return Encoding.GetEncoding(936).GetString(bytes); }
        catch (Exception) { return Encoding.Latin1.GetString(bytes); }
    }
}