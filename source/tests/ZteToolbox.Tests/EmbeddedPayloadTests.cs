using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

internal static class EmbeddedPayloadTests
{
    private const string CacheTag = "test-2.0.1";

    public static Task ManifestGenerationAsync()
    {
        var files = new (string Path, string Text)[]
        {
            ("db/dev.csv", "product;name\nNX769J;RedMagic 9\n"),
            ("res/NX769J/devprg", "programmer-image"),
            ("res/NX769J/partition.xml", "<partition name=\"x\"/>"),
            ("tools/adb.exe", "adb-binary"),
            ("tools\\sub\\nested.bin", "nested")
        };

        using var zip = CreateArchive(files);
        var json = EmbeddedPayload.BuildManifestJson(zip);
        var manifest = PayloadManifest.Parse(json, "generated");

        TestAssert.Equal(5, manifest.Files.Count, "manifest lists every archive file");
        TestAssert.Equal(
            "db/dev.csv,res/NX769J/devprg,res/NX769J/partition.xml,tools/adb.exe,tools/sub/nested.bin",
            string.Join(",", manifest.Files.Select(f => f.Path)),
            "manifest is sorted and normalizes separators");

        foreach (var entry in manifest.Files)
        {
            var source = files.Single(f => Normalize(f.Path) == entry.Path).Text;
            var bytes = Encoding.UTF8.GetBytes(source);
            TestAssert.Equal((long)bytes.Length, entry.Length, entry.Path + " length");
            TestAssert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), entry.Sha256,
                entry.Path + " SHA-256");
        }

        TestAssert.Equal(64, manifest.Hash.Length, "manifest identity is a SHA-256");
        TestAssert.Equal(manifest.Hash, PayloadManifest.Parse(json, "again").Hash,
            "manifest identity is stable");

        var duplicate = MakeManifest(
            ("db/dev.csv", 1, Sha("x")),
            ("DB/DEV.CSV", 1, Sha("x")));
        Throws<InvalidDataException>(
            () => PayloadManifest.Parse(duplicate, "duplicate"),
            "duplicate manifest paths are rejected");

        var malformed = MakeManifest(("db/dev.csv", 1, "ZZ"));
        Throws<InvalidDataException>(
            () => PayloadManifest.Parse(malformed, "bad-sha"),
            "invalid manifest SHA-256 is rejected");

        var negative = MakeManifest(("db/dev.csv", -1, Sha("x")));
        Throws<InvalidDataException>(
            () => PayloadManifest.Parse(negative, "negative"),
            "negative manifest length is rejected");

        var empty = new JsonObject { ["schema"] = 1, ["files"] = new JsonArray() }.ToJsonString();
        Throws<InvalidDataException>(
            () => PayloadManifest.Parse(empty, "empty"),
            "empty manifest is rejected");

        var wrongSchema = new JsonObject
        {
            ["schema"] = 2,
            ["files"] = new JsonArray(new JsonObject
            {
                ["path"] = "db/dev.csv",
                ["length"] = 1,
                ["sha256"] = Sha("x")
            })
        }.ToJsonString();
        Throws<InvalidDataException>(
            () => PayloadManifest.Parse(wrongSchema, "schema"),
            "unsupported manifest schema is rejected");

        return Task.CompletedTask;
    }

    public static Task ExtractionAndStaleMarkerAsync()
    {
        var cacheRoot = NewCacheRoot();
        try
        {
            using var zip = CreateArchive(StandardPayload());
            var json = EmbeddedPayload.BuildManifestJson(zip);
            var manifest = PayloadManifest.Parse(json, "generated");
            var expectedTarget = Path.Combine(Path.GetFullPath(cacheRoot), CacheTag);

            var target = EmbeddedPayload.EnsureExtracted(zip, manifest, cacheRoot, CacheTag);
            TestAssert.Equal(expectedTarget, target, "extraction target is the versioned cache");
            TestAssert.True(EmbeddedPayload.IsCacheReady(target, CacheTag, manifest.Hash),
                "verified cache is ready");
            TestAssert.Equal("adb-binary", File.ReadAllText(Path.Combine(target, "tools", "adb.exe")),
                "payload content is extracted");
            TestAssert.Equal("<partition name=\"x\"/>",
                File.ReadAllText(Path.Combine(target, "res", "NX769J", "partition.xml")),
                "resource content is extracted");

            var marker = File.ReadAllText(Path.Combine(target, ".ready"));
            TestAssert.True(marker.Contains(manifest.Hash), "marker records the manifest identity");
            TestAssert.True(marker.Contains(CacheTag), "marker records the payload version");

            File.Delete(Path.Combine(target, "tools", "adb.exe"));
            var repaired = EmbeddedPayload.EnsureExtracted(zip, manifest, cacheRoot, CacheTag);
            TestAssert.Equal(target, repaired, "partial cache keeps the same target path");
            TestAssert.True(File.Exists(Path.Combine(target, "tools", "adb.exe")),
                "partial cache is rejected and re-extracted");

            File.WriteAllText(Path.Combine(target, "junk.bin"), "junk");
            File.WriteAllText(Path.Combine(target, "tools", "adb.exe"), "corrupt");
            File.WriteAllText(Path.Combine(target, ".ready"),
                "{\"schema\":1,\"tag\":\"old\",\"manifest\":\"" + new string('0', 64) + "\"}");

            var refreshed = EmbeddedPayload.EnsureExtracted(zip, manifest, cacheRoot, CacheTag);
            TestAssert.Equal(target, refreshed, "stale cache keeps the same target path");
            TestAssert.Equal("adb-binary",
                File.ReadAllText(Path.Combine(target, "tools", "adb.exe")),
                "stale marker forces re-extraction");
            TestAssert.False(File.Exists(Path.Combine(target, "junk.bin")),
                "re-extraction replaces the stale cache contents");
            TestAssert.True(EmbeddedPayload.IsCacheReady(refreshed, CacheTag, manifest.Hash),
                "re-extracted cache is ready");
            TestAssert.Equal(0, Directory.GetDirectories(cacheRoot, "*.tmp-*").Length,
                "temporary extraction folders are cleaned up");

            File.WriteAllText(Path.Combine(target, ".ready"), "not json");
            var recovered = EmbeddedPayload.EnsureExtracted(zip, manifest, cacheRoot, CacheTag);
            TestAssert.True(EmbeddedPayload.IsCacheReady(recovered, CacheTag, manifest.Hash),
                "a corrupt marker is rejected and the cache is re-extracted");
        }
        finally
        {
            TryDelete(Path.GetDirectoryName(cacheRoot)!);
        }

        return Task.CompletedTask;
    }

    public static Task TraversalRejectedAsync()
    {
        var cacheRoot = NewCacheRoot();
        try
        {
            using var zip = CreateArchive(StandardPayload());
            var json = EmbeddedPayload.BuildManifestJson(zip);
            var manifest = PayloadManifest.Parse(json, "generated");
            var target = Path.Combine(Path.GetFullPath(cacheRoot), CacheTag);

            foreach (var badPath in new[]
                     {
                         "../escape.txt",
                         "tools/../../escape.txt",
                         "/absolute.txt",
                         "C:\\absolute.txt",
                         "tools/adb.exe:stream",
                         "a//b.txt",
                         "CON",
                         ".ready"
                     })
            {
                var badManifest = MakeManifest((badPath, 1, Sha("x")));
                Throws<InvalidDataException>(
                    () => PayloadManifest.Parse(badManifest, "traversal"),
                    "manifest path is rejected: " + badPath);
            }

            var payload = StandardPayload();
            using var malicious = CreateArchive([.. payload, ("../escape.txt", "escape")]);
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(malicious, manifest, cacheRoot, CacheTag),
                "archive traversal entry is rejected");
            TestAssert.False(Directory.Exists(target), "traversal leaves no cache");
            TestAssert.False(File.Exists(Path.Combine(Path.GetDirectoryName(cacheRoot)!, "escape.txt")),
                "traversal writes nothing outside the cache");
            TestAssert.Equal(0, Directory.GetDirectories(cacheRoot, "*.tmp-*").Length,
                "traversal leaves no temporary extraction folder");

            using var missing = CreateArchive(payload.Where(f => f.Path != "tools/adb.exe").ToArray());
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(missing, manifest, cacheRoot, CacheTag),
                "missing archive entry is rejected");
            TestAssert.False(Directory.Exists(target), "missing entry leaves no cache");

            using var extra = CreateArchive([.. payload, ("extra/readme.txt", "unexpected")]);
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(extra, manifest, cacheRoot, CacheTag),
                "unexpected archive entry is rejected");
            TestAssert.False(Directory.Exists(target), "unexpected entry leaves no cache");
            TestAssert.False(File.Exists(Path.Combine(cacheRoot, CacheTag, ".ready")),
                "rejected archives never write the ready marker");
        }
        finally
        {
            TryDelete(Path.GetDirectoryName(cacheRoot)!);
        }

        return Task.CompletedTask;
    }

    public static Task WrongHashOrSizeRejectedAsync()
    {
        var cacheRoot = NewCacheRoot();
        try
        {
            var payload = StandardPayload();
            using var zip = CreateArchive(payload);
            var json = EmbeddedPayload.BuildManifestJson(zip);
            var target = Path.Combine(Path.GetFullPath(cacheRoot), CacheTag);

            var badHashJson = Tamper(json, root =>
                FindFile(root, "tools/adb.exe")["sha256"] = new string('0', 64));
            var badHash = PayloadManifest.Parse(badHashJson, "bad-hash");
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(zip, badHash, cacheRoot, CacheTag),
                "wrong SHA-256 is rejected");
            TestAssert.False(Directory.Exists(target), "wrong SHA-256 leaves no cache");
            TestAssert.False(File.Exists(Path.Combine(target, ".ready")),
                "wrong SHA-256 never writes the ready marker");
            TestAssert.Equal(0, Directory.GetDirectories(cacheRoot, "*.tmp-*").Length,
                "wrong SHA-256 cleans the temporary folder");

            var badLengthJson = Tamper(json, root =>
                FindFile(root, "tools/adb.exe")["length"] =
                    FindFile(root, "tools/adb.exe")["length"]!.GetValue<long>() + 1);
            var badLength = PayloadManifest.Parse(badLengthJson, "bad-length");
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(zip, badLength, cacheRoot, CacheTag),
                "wrong length is rejected");
            TestAssert.False(Directory.Exists(target), "wrong length leaves no cache");

            using var tampered = CreateArchive(
                payload.Select(f => f.Path == "tools/adb.exe" ? (f.Path, "changed") : f).ToArray());
            var manifest = PayloadManifest.Parse(json, "generated");
            Throws<InvalidDataException>(
                () => EmbeddedPayload.EnsureExtracted(tampered, manifest, cacheRoot, CacheTag),
                "archive content that does not match the manifest is rejected");
            TestAssert.False(Directory.Exists(target), "tampered archive leaves no cache");

            var extracted = EmbeddedPayload.EnsureExtracted(zip, manifest, cacheRoot, CacheTag);
            TestAssert.True(EmbeddedPayload.IsCacheReady(extracted, CacheTag, manifest.Hash),
                "the untouched payload still extracts after rejected attempts");
        }
        finally
        {
            TryDelete(Path.GetDirectoryName(cacheRoot)!);
        }

        return Task.CompletedTask;
    }

    public static Task UnobservedExceptionLoggingAsync()
    {
        var log = new LogService();
        var failure = new AggregateException(
            new InvalidOperationException("unobserved-task-boom"));
        var args = new UnobservedTaskExceptionEventArgs(failure);

        ZteToolbox.App.HandleUnobservedTaskException(args, log);

        TestAssert.True(args.Observed, "the unobserved exception is marked observed");
        var entry = log.Entries.LastOrDefault(e => e.Level == LogLevel.Error && e.Source == "App");
        TestAssert.True(entry is not null, "the unobserved exception is written to LogService");
        TestAssert.True(entry!.Message.Contains("unobserved-task-boom"),
            "the log contains the exception message");
        TestAssert.True(entry.Message.Contains("System.InvalidOperationException"),
            "the log contains Exception.ToString()");

        return Task.CompletedTask;
    }

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                what + ": expected " + typeof(T).Name + ", got " + ex.GetType().Name + ".", ex);
        }

        throw new InvalidOperationException(what + ": expected " + typeof(T).Name + ", nothing was thrown.");
    }

    private static JsonObject FindFile(JsonObject manifest, string path)
    {
        foreach (var node in manifest["files"]!.AsArray())
            if (node!["path"]!.GetValue<string>() == path)
                return node.AsObject();
        throw new InvalidOperationException("The manifest has no entry for " + path + ".");
    }

    private static string Tamper(string json, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        change(root);
        return root.ToJsonString();
    }

    private static string MakeManifest(params (string Path, long Length, string Sha256)[] files)
    {
        var array = new JsonArray();
        foreach (var file in files)
            array.Add(new JsonObject
            {
                ["path"] = file.Path,
                ["length"] = file.Length,
                ["sha256"] = file.Sha256
            });
        return new JsonObject { ["schema"] = 1, ["files"] = array }.ToJsonString();
    }

    private static (string Path, string Text)[] StandardPayload() =>
    [
        ("db/dev.csv", "product;name\nNX769J;RedMagic 9\n"),
        ("res/NX769J/devprg", "programmer-image"),
        ("res/NX769J/partition.xml", "<partition name=\"x\"/>"),
        ("tools/adb.exe", "adb-binary"),
        ("other/notes.txt", "notes")
    ];

    private static MemoryStream CreateArchive(params (string Path, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
                using var output = entry.Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                output.Write(bytes, 0, bytes.Length);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string NewCacheRoot() =>
        Path.Combine(Path.GetTempPath(), "zte-toolbox-tests",
            Guid.NewGuid().ToString("N"), "payload-cache");

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
        }
    }
}