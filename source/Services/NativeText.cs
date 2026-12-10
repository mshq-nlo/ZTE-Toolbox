using System.Runtime.InteropServices;
using System.Text;

namespace ZteToolbox.Services;

/// <summary>
/// Lossless decoding for legacy console tools. Qualcomm utilities can emit OEM
/// code page bytes, ANSI bytes or UTF-8, so ASCII markers are checked against the
/// raw bytes and display text is decoded without assuming UTF-8.
/// </summary>
public static class NativeText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "";

        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            var zeroes = 0;
            for (var i = 1; i < bytes.Length; i += 2)
                if (bytes[i] == 0) zeroes++;
            if (zeroes >= bytes.Length / 4)
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        }

        var allAscii = true;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] < 0x80) continue;
            allAscii = false;
            break;
        }
        if (allAscii) return Encoding.ASCII.GetString(bytes);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var buffer = bytes.ToArray();
            var pathStart = FindWindowsPathStart(buffer);
            if (pathStart >= 0)
            {
                var prefix = pathStart == 0 ? "" : DecodeBest(buffer.AsSpan(0, pathStart), preferCjk: true);
                var suffix = DecodeWindows(buffer.AsSpan(pathStart).ToArray(), GetAnsiCodePage())
                             ?? Encoding.Latin1.GetString(buffer, pathStart, buffer.Length - pathStart);
                return prefix + suffix;
            }
            return DecodeBest(buffer);
        }
    }

    private static string DecodeBest(ReadOnlySpan<byte> bytes, bool preferCjk = false)
    {
        string? best = null;
        var bestScore = int.MinValue;
        foreach (var codePage in new[] { GetAnsiCodePage(), GetOemCodePage(), 936u })
        {
            var candidate = DecodeWindows(bytes.ToArray(), codePage);
            if (candidate is null) continue;
            var score = ScoreText(candidate);
            if (score < bestScore) continue;
            if (score == bestScore && (!preferCjk || best is null || CountCjk(candidate) <= CountCjk(best))) continue;
            best = candidate;
            bestScore = score;
        }
        return best ?? Encoding.Latin1.GetString(bytes);
    }

    private static int CountCjk(string text)
    {
        var count = 0;
        foreach (var c in text)
            if (c >= '\u4E00' && c <= '\u9FFF') count++;
        return count;
    }

    private static int FindWindowsPathStart(byte[] bytes)
    {
        for (var i = 0; i + 2 < bytes.Length; i++)
        {
            var drive = bytes[i];
            if (!((drive >= (byte)'A' && drive <= (byte)'Z') ||
                  (drive >= (byte)'a' && drive <= (byte)'z'))) continue;
            if (bytes[i + 1] == (byte)':' && bytes[i + 2] == (byte)'\\') return i;
        }
        return -1;
    }

    public static string Decode(byte[] bytes, uint codePage)
    {
        if (bytes.Length == 0) return "";
        try
        {
            var value = StrictUtf8.GetString(bytes);
            return value;
        }
        catch (DecoderFallbackException)
        {
            return DecodeWindows(bytes, codePage) ?? Encoding.Latin1.GetString(bytes);
        }
    }

    public static bool ContainsAsciiMarker(byte[]? raw, string marker)
    {
        if (raw is null || raw.Length == 0 || string.IsNullOrEmpty(marker)) return false;
        var needle = Encoding.ASCII.GetBytes(marker);
        for (var i = 0; i + needle.Length <= raw.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                var left = raw[i + j];
                var right = needle[j];
                if (left >= (byte)'a' && left <= (byte)'z') left -= 32;
                if (right >= (byte)'a' && right <= (byte)'z') right -= 32;
                if (left == right) continue;
                match = false;
                break;
            }
            if (match) return true;
        }
        return false;
    }

    public static bool ContainsAsciiMarker(string? text, string marker) =>
        text is not null && text.Contains(marker, StringComparison.OrdinalIgnoreCase);

    private static int ScoreText(string text)
    {
        var score = 0;
        foreach (var c in text)
        {
            if (c is >= '\u4E00' and <= '\u9FFF') score += 8;
            else if (c is >= '\u3040' and <= '\u30FF') score += 6;
            else if (c is >= '\uAC00' and <= '\uD7AF') score += 6;
            else if (c is >= '\u0400' and <= '\u04FF') score += 4;
            else if (c < 0x20)
            {
                if (c is not '\t' and not '\r' and not '\n') score -= 10;
            }
            else if (c < 0x7F)
            {
                if (char.IsLetterOrDigit(c)) score += 1;
            }
            else if (c is >= '\u2500' and <= '\u257F') score -= 8;
            else if (c == '\uFFFD') score -= 12;
            else if (c is >= '\u0080' and <= '\u02FF') score -= 3;
            else if (c is >= '\u2000' and <= '\u2BFF') score -= 2;
            else if (char.IsLetter(c)) score += 2;
            else if (char.IsDigit(c)) score += 1;
        }
        return score;
    }

    private static string? DecodeWindows(byte[] bytes, uint codePage)
    {
        try
        {
            if (bytes.Length == 0) return "";
            var chars = new char[bytes.Length + 1];
            var written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, chars, chars.Length);
            if (written <= 0) return null;
            return new string(chars, 0, written).TrimEnd('\0');
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static uint GetOemCodePage()
    {
        try { return GetOEMCP(); }
        catch { return 437; }
    }

    private static uint GetAnsiCodePage()
    {
        try { return GetACP(); }
        catch { return 1252; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] bytes, int byteCount,
        [Out] char[]? chars, int charCount);
}
