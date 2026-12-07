namespace ZteToolbox.Models;

/// <summary>
/// One row of <c>res\{product}\variantflag.csv</c> (the 1.3.1 "custom variant" subsystem).
/// The row describes one branded firmware variant: a 32-byte identifier written into
/// the <c>ztecfg</c> partition at offset 4320 plus its hexadecimal representation.
/// </summary>
public sealed class VariantFlagEntry
{
    /// <summary>Variant code as it appears in the CSV, for example <c>GEN_CN</c> or <c>IP_VG_CN</c>.</summary>
    public string Code { get; init; } = "";

    /// <summary>Untranslated name from the CSV (normally Chinese).</summary>
    public string RawName { get; init; } = "";

    /// <summary>64-character hexadecimal string (32 bytes) written at the offset.</summary>
    public string Hex { get; init; } = "";

    /// <summary>The 32 bytes decoded from <see cref="Hex"/>.</summary>
    public byte[] Bytes { get; init; } = [];

    /// <summary>True when another row of the same table uses the same hex value.</summary>
    public bool HasDuplicateHex { get; init; }

    /// <summary>The ASCII text the 32 bytes encode, for example <c>GEN_CN</c>.</summary>
    public string AsciiCode
    {
        get
        {
            var text = new string(Bytes
                .TakeWhile(b => b != 0)
                .Select(b => (char)b)
                .ToArray()).Trim();
            return string.IsNullOrWhiteSpace(text) ? Code : text;
        }
    }

    public override string ToString() => Code;
}