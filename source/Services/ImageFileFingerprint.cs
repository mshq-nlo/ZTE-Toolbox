using System.IO;
using System.Security.Cryptography;

namespace ZteToolbox.Services;

/// <summary>
/// Bounded identity for an analyzer input: full path, length, last-write time,
/// and SHA-256 over the first and last 64 KiB. It is intentionally cheaper than
/// hashing the whole image but detects replacement and most in-place edits.
/// </summary>
public sealed record ImageFileFingerprint(
    string FullPath,
    long Length,
    long LastWriteTicks,
    string HeaderSha256,
    string TailSha256)
{
    private const int SampleBytes = 64 * 1024;

    public static ImageFileFingerprint Capture(string path)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists) throw new FileNotFoundException("Image file not found.", full);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
            SampleBytes, FileOptions.SequentialScan);
        var header = new byte[(int)Math.Min(SampleBytes, stream.Length)];
        var read = 0;
        while (read < header.Length)
        {
            var n = stream.Read(header, read, header.Length - read);
            if (n == 0) break;
            read += n;
        }
        var tail = new byte[header.Length];
        if (stream.Length > 0)
        {
            stream.Seek(-tail.Length, SeekOrigin.End);
            read = 0;
            while (read < tail.Length)
            {
                var n = stream.Read(tail, read, tail.Length - read);
                if (n == 0) break;
                read += n;
            }
        }
        return new ImageFileFingerprint(full, info.Length, info.LastWriteTimeUtc.Ticks,
            Convert.ToHexString(SHA256.HashData(header)),
            Convert.ToHexString(SHA256.HashData(tail)));
    }

    public bool Matches(string path)
    {
        try
        {
            var current = Capture(path);
            return current.Length == Length
                   && current.LastWriteTicks == LastWriteTicks
                   && current.HeaderSha256 == HeaderSha256
                   && current.TailSha256 == TailSha256
                   && current.FullPath.Equals(FullPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
