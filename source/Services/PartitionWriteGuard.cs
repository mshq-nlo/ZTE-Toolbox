using System.IO;
using System.Text;

namespace ZteToolbox.Services;

public static class PartitionWriteGuard
{
    private const int ProbeSize = 4096;

    public static void EnsureWritableImage(string path, bool allowSparse)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An image path is required.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("Image file not found.", path);

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".zip" or ".7z" or ".tar" or ".gz" or ".xz" or ".xml" or ".payload")
            throw Refuse(path, "a firmware archive, package or XML file");

        var sparse = EdlService.IsSparse(path);
        if (sparse && !allowSparse)
            throw new InvalidOperationException(
                "Sparse images are not accepted here: the written size cannot be verified " +
                "byte-for-byte. Use a raw image or the EDL full-flash flow.");

        byte[] header;
        try
        {
            header = sparse
                ? SparseImage.ReadExpandedPrefix(path, ProbeSize)
                : ReadPrefix(path, ProbeSize);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException(
                "The sparse image is invalid: " + ex.Message, ex);
        }

        if (LooksLikeXml(header))
            throw Refuse(path, "an XML file");
        if (StartsWith(header, "PK\x03\x04"u8) || StartsWith(header, "PK\x05\x06"u8)
            || StartsWith(header, "PK\x07\x08"u8))
            throw Refuse(path, "a ZIP archive");
        if (StartsWith(header, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }))
            throw Refuse(path, "a 7z archive");
        if (StartsWith(header, new byte[] { 0x1F, 0x8B }) || StartsWith(header, "BZh"u8)
            || StartsWith(header, new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 })
            || StartsWith(header, new byte[] { 0x04, 0x22, 0x4D, 0x18 })
            || StartsWith(header, new byte[] { 0x28, 0xB5, 0x2F, 0xFD })
            || StartsWith(header, "Rar!"u8))
            throw Refuse(path, "a compressed archive");
        if (header.Length >= 512 && header.AsSpan(257, 5).SequenceEqual("ustar"u8))
            throw Refuse(path, "a TAR archive");
        if (StartsWith(header, "CrAU"u8))
            throw Refuse(path, "a payload.bin package");
        if (StartsWith(header, new byte[] { 0x67, 0x44, 0x6C, 0x61 }))
            throw Refuse(path, "a dynamic super container");

        if (header.Length == 0)
            throw new InvalidDataException("The selected image is empty.");
    }

    private static InvalidDataException Refuse(string path, string kind) =>
        new($"The selected file '{Path.GetFileName(path)}' is {kind}, not a raw partition image. " +
            "Refusing to write it as a single partition.");

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> magic) =>
        data.Length >= magic.Length && data[..magic.Length].SequenceEqual(magic);

    private static bool LooksLikeXml(ReadOnlySpan<byte> data)
    {
        var index = 0;
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            index = 3;
        else if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return ContainsUtf16Xml(data, littleEndian: true);
        else if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return ContainsUtf16Xml(data, littleEndian: false);
        while (index < data.Length && data[index] is (byte)' ' or (byte)'\t'
                   or (byte)'\r' or (byte)'\n')
            index++;
        return index < data.Length && data[index] == (byte)'<';
    }

    private static bool ContainsUtf16Xml(ReadOnlySpan<byte> data, bool littleEndian)
    {
        var index = 2;
        while (index + 1 < data.Length)
        {
            var value = littleEndian
                ? (char)(data[index] | data[index + 1] << 8)
                : (char)(data[index] << 8 | data[index + 1]);
            if (value is not (' ' or '\t' or '\r' or '\n')) return value == '<';
            index += 2;
        }
        return false;
    }

    private static byte[] ReadPrefix(string path, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.SequentialScan);
        var length = (int)Math.Min(count, stream.Length);
        var data = new byte[length];
        var read = 0;
        while (read < length)
        {
            var current = stream.Read(data, read, length - read);
            if (current == 0) break;
            read += current;
        }
        return read == length ? data : data[..read];
    }
}
