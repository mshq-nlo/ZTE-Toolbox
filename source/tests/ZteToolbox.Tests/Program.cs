using System.IO;
using System.Xml.Linq;
using ZteToolbox.Models;
using ZteToolbox.Services;

namespace ZteToolbox.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("XML plan selects exactly rawprogram/patch files", XmlPlanAsync),
            ("Synthetic GPT: alternate LBA, CRC and vbmeta_a removal", GptAsync),
            ("flashabl unlock on NX769J slot b with fake EDL", UnlockFlashablAsync),
            ("Failed frp write leaves manifest and pending marker", FailedUnlockAsync),
            ("Model database exposes the 1.3.1 models and PQ83A01 alias", ModelDatabaseAsync),
            ("Variant table parses and patches ztecfg at offset 4320", VariantFlagAsync)
        };

        var failures = 0;
        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.WriteLine("PASS  " + name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL  " + name);
                Console.WriteLine("      " + ex.GetType().Name + ": " + ex.Message);
                if (ex.InnerException is not null)
                    Console.WriteLine("      inner: " + ex.InnerException.Message);
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} tests passed.");
        return failures == 0 ? 0 : 1;
    }

    private static Task XmlPlanAsync()
    {
        var root = NewTempFolder();
        try
        {
            for (var i = 0; i < 6; i++)
            {
                File.WriteAllText(Path.Combine(root, $"raw{i}.bin"), new string('Z', 16));
                File.WriteAllText(Path.Combine(root, $"rawprogram{i}.xml"),
                    new XDocument(new XElement("data",
                        new XElement("program",
                            new XAttribute("SECTOR_SIZE_IN_BYTES", 4096),
                            new XAttribute("filename", $"raw{i}.bin"),
                            new XAttribute("label", $"raw{i}"),
                            new XAttribute("physical_partition_number", i),
                            new XAttribute("start_sector", 0),
                            new XAttribute("num_partition_sectors", 16)))).ToString());
                File.WriteAllText(Path.Combine(root, $"patch{i}.xml"),
                    new XDocument(new XElement("patches")).ToString());
            }

            foreach (var ignored in new[]
                     {
                         "rawprogram_BLANK_GPT.xml", "rawprogram_unsparse0.xml",
                         "rawprogram_WIPE_PARTITIONS.xml", "patch_bad.xml"
                     })
            {
                File.WriteAllText(Path.Combine(root, ignored),
                    new XDocument(new XElement("data")).ToString());
            }

            var plan = FlashXmlPlanner.Build(root, EdlStorage.Ufs, requireAllLuns: true);
            TestAssert.Equal(12, plan.Files.Count, "selected XML count");
            var expected = string.Join(",", Enumerable.Range(0, 6)
                .SelectMany(i => new[] { $"rawprogram{i}.xml", $"patch{i}.xml" }));
            TestAssert.Equal(expected, plan.SendXmlArgument, "sendxml order");
            TestAssert.Equal(expected,
                string.Join(",", plan.Files.Select(f => Path.GetFileName(f.Path))),
                "selected file order");

            foreach (var name in new[]
                     {
                         "rawprogram_BLANK_GPT.xml", "rawprogram_unsparse0.xml",
                         "rawprogram_WIPE_PARTITIONS.xml", "patch_bad.xml"
                     })
                TestAssert.True(plan.Ignored.Contains(name), "ignored list contains " + name);
        }
        finally
        {
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    private static async Task GptAsync()
    {
        var gpt = GptSynthetic.CreateDefault();
        TestAssert.Equal(GptSynthetic.BackupHeaderLba,
            GptParser.ReadAlternateLba(gpt, GptSynthetic.SectorSize), "AlternateLBA");
        var validation = GptParser.ValidateCrc(gpt, GptSynthetic.SectorSize);
        TestAssert.True(validation.HeaderCrcValid, "primary header CRC");
        TestAssert.True(validation.EntriesValid, "primary entries CRC");

        var parsed = GptParser.Parse(gpt, GptSynthetic.SectorSize).Select(p => p.Name).ToList();
        foreach (var name in new[] { "abl_b", "frp", "misc", "vbmeta_a", "pvmfw_b" })
            TestAssert.True(parsed.Contains(name), "parsed GPT contains " + name);

        var badEntries = (byte[])gpt.Clone();
        badEntries[2 * GptSynthetic.SectorSize + 56] ^= 0xFF;
        var badEntryValidation = GptParser.ValidateCrc(badEntries, GptSynthetic.SectorSize);
        TestAssert.False(badEntryValidation.EntriesValid, "corrupted entries CRC is rejected");

        var badHeader = (byte[])gpt.Clone();
        badHeader[GptSynthetic.SectorSize + 56] ^= 0xFF;
        var badHeaderValidation = GptParser.ValidateCrc(badHeader, GptSynthetic.SectorSize);
        TestAssert.False(badHeaderValidation.HeaderCrcValid, "corrupted header CRC is rejected");

        var headerOnly = gpt.AsSpan(GptSynthetic.SectorSize).ToArray();
        TestAssert.Equal(0, GptParser.FindHeaderOffset(headerOnly, GptSynthetic.SectorSize),
            "header offset when the buffer starts at the header");

        var root = NewTempFolder();
        try
        {
            var original = Path.Combine(root, "gpt_original.bin");
            var modified = Path.Combine(root, "gpt_modified.bin");
            File.WriteAllBytes(original, gpt);
            File.Copy(original, modified);

            using var env = new TestEnvironment(gpt);
            await env.Gpt.RemovePartitionAsync(modified, "vbmeta_a");

            var modifiedNames = GptParser.Parse(File.ReadAllBytes(modified), GptSynthetic.SectorSize)
                .Select(p => p.Name).ToList();
            TestAssert.False(modifiedNames.Contains("vbmeta_a"), "vbmeta_a removed from GPT");
            TestAssert.True(modifiedNames.Contains("abl_b"), "abl_b survived GPT edit");
            TestAssert.True(modifiedNames.Contains("pvmfw_b"), "pvmfw_b survived GPT edit");
            var modifiedValidation = GptParser.ValidateCrc(
                File.ReadAllBytes(modified), GptSynthetic.SectorSize);
            TestAssert.True(modifiedValidation.HeaderCrcValid, "modified header CRC");
            TestAssert.True(modifiedValidation.EntriesValid, "modified entries CRC");

            ToolboxOperations.ValidateModifiedGpt(original, modified, GptSynthetic.SectorSize, "b");

            var unchanged = Path.Combine(root, "gpt_unchanged.bin");
            File.Copy(original, unchanged);
            await TestAssert.ThrowsAsync<InvalidDataException>(() =>
            {
                ToolboxOperations.ValidateModifiedGpt(original, unchanged, GptSynthetic.SectorSize, "b");
                return Task.CompletedTask;
            }, "GPT still containing vbmeta_a must be rejected");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task UnlockFlashablAsync()
    {
        using var env = new TestEnvironment();
        var model = env.LoadRedMagic9();
        TestAssert.Equal("flashabl", model.BlPlan, "NX769J unlock scheme");
        TestAssert.True(model.IsAB, "NX769J is A/B");
        TestAssert.Equal("ab_rec", model.ParLayout, "NX769J partition layout");
        TestAssert.Equal("init_boot", model.BootPartition, "NX769J boot partition");

        var session = env.NewSession();
        var manifest = await env.Operations.PrepareUnlockAsync(
            session, model, "b", null, CancellationToken.None);

        TestAssert.Equal("b", manifest.Slot, "manifest slot");
        TestAssert.True(manifest.Completed, "manifest completed after prepare");
        TestAssert.True(manifest.CompletedSteps.Contains("abl_b"), "abl_b recorded");
        TestAssert.True(manifest.CompletedSteps.Contains("frp"), "frp recorded");
        TestAssert.True(File.Exists(Path.Combine(manifest.BackupFolder, "unlock-backup.json")),
            "unlock-backup.json exists after prepare");
        TestAssert.True(env.Operations.GetPendingRestore() is not null,
            "pending-restore.json exists after prepare");

        var prepareWrites = env.Process.Writes.ToList();
        TestAssert.Equal(2, prepareWrites.Count, "prepare write count");
        TestAssert.Equal("abl_b", prepareWrites[0].Label, "first prepare write label");
        TestAssert.Equal("abl_unlock.elf", prepareWrites[0].FileName, "first prepare write image");
        TestAssert.Equal("frp", prepareWrites[1].Label, "second prepare write label");
        TestAssert.Equal("frp_unlock.img", prepareWrites[1].FileName, "second prepare write image");

        manifest.EraseDataAfterUnlock = true;
        ToolboxOperations.SaveUnlockManifest(manifest.BackupFolder, manifest);
        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            session, manifest.BackupFolder, manifest, CancellationToken.None);

        var restore = env.Process.Writes.ToList();
        var frpRestore = IndexOf(restore, "frp", "frp.img");
        var ablRestore = IndexOf(restore, "abl_b", "abl_b.img");
        var slotWrite = IndexOf(restore, "PrimaryGPT", "gpt_primary_4.bin");
        var wipe = IndexOf(restore, "misc", "misc_wipedata.img");
        TestAssert.True(frpRestore >= 0, "frp restore write");
        TestAssert.True(ablRestore >= 0, "abl_b restore write");
        TestAssert.True(slotWrite >= 0, "GPT slot write");
        TestAssert.True(wipe >= 0, "wipe write after explicit confirmation");
        TestAssert.True(frpRestore < ablRestore, "frp is restored before abl_b");
        TestAssert.True(ablRestore < slotWrite, "abl_b is restored before the slot switch");
        TestAssert.True(slotWrite < wipe, "wipe happens after the slot switch");
        TestAssert.Equal(2, env.Process.BootableDriveValues.Last(), "setbootablestoragedrive value for slot b");
        TestAssert.True(env.Process.Reboots.Contains("reset"), "reboot after restore");
        TestAssert.True(env.Operations.GetPendingRestore() is null,
            "pending marker cleared after successful restore");

        // A second unlock without explicit wipe confirmation must not touch misc.
        TryDelete(manifest.BackupFolder);
        var secondSession = env.NewSession();
        var second = await env.Operations.PrepareUnlockAsync(
            secondSession, model, "b", null, CancellationToken.None);
        env.Process.Writes.Clear();
        await env.Operations.RestoreUnlockBackupAsync(
            secondSession, second.BackupFolder, second, CancellationToken.None);
        TestAssert.False(env.Process.Writes.Any(w => w.FileName == "misc_wipedata.img"),
            "wipe flag is not written without confirmation");
    }

    private static async Task FailedUnlockAsync()
    {
        using var env = new TestEnvironment();
        env.Process.FailFrpWrite = true;
        var model = env.LoadRedMagic9();
        var session = env.NewSession();

        await TestAssert.ThrowsAsync<InvalidOperationException>(() =>
                env.Operations.PrepareUnlockAsync(session, model, "b", null, CancellationToken.None),
            "frp write failure must abort the unlock");

        var manifestFile = Directory.GetFiles(env.Paths.BackupRoot, "unlock-backup.json",
            SearchOption.AllDirectories).Single();
        var manifest = ToolboxOperations.LoadUnlockManifest(Path.GetDirectoryName(manifestFile)!);
        TestAssert.True(manifest is not null, "manifest is readable after failure");
        TestAssert.False(manifest!.Completed, "manifest is not completed");
        TestAssert.Equal("abl_b", manifest.LastStep, "last successful step");
        TestAssert.True(manifest.CompletedSteps.Contains("abl_b"), "abl_b was completed");
        TestAssert.False(manifest.CompletedSteps.Contains("frp"), "frp was not completed");

        var marker = env.Operations.GetPendingRestore();
        TestAssert.True(marker is not null, "pending-restore.json survives the failure");
        TestAssert.Equal(manifest.BackupFolder, marker!.BackupFolder, "pending marker points to backup");

        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "abl_unlock.elf"),
            "abl write was attempted");
        TestAssert.True(env.Process.Writes.Any(w => w.FileName == "frp_unlock.img"),
            "frp write was attempted");
    }

    private static Task ModelDatabaseAsync()
    {
        using var env = new TestEnvironment();
        var database = new ModelDatabase(env.Paths, env.Log);

        foreach (var product in new[] { "NX711J", "NX721J", "NX769J", "NX733J", "NX799J" })
        {
            var model = database.Find(product);
            TestAssert.True(model is not null, product + " is present in dev.csv");
            TestAssert.Equal(product, model!.Product, product + " product code");
            TestAssert.False(string.IsNullOrWhiteSpace(model.EnglishName), product + " has an English name");
        }

        // 1.3.1 reversed the alias direction: the raw PQ83A01 code belongs to RedMagic 9.
        var redMagic = database.Find("PQ83A01");
        TestAssert.True(redMagic is not null, "PQ83A01 alias resolves");
        TestAssert.Equal("NX769J", redMagic!.Product, "PQ83A01 alias -> NX769J");

        TestAssert.Equal("NX733J", database.Find("NX736J")?.Product, "NX736J alias -> NX733J");
        TestAssert.Equal("NX733J", database.Find("NX733J_NY")?.Product, "NX733J_NY alias -> NX733J");
        TestAssert.Equal("NX711J", database.Find("NX712J")?.Product, "NX712J alias -> NX711J");
        TestAssert.Equal("NX711J", database.Find("PQ82A01")?.Product, "PQ82A01 alias -> NX711J");

        TestAssert.True(database.Models.Count >= 39, "at least 39 models are loaded");
        TestAssert.True(database.Find("NX721J")!.IsAB, "NX721J is A/B");
        TestAssert.Equal("avb", database.Find("NX799J")!.BlPlan, "NX799J unlock scheme");
        TestAssert.Equal("efisp", database.Find("NX809J")!.BlPlan, "NX809J unlock scheme");

        foreach (var model in database.Models)
            TestAssert.True(env.Paths.ProgrammerPath(model.Product) is not null,
                "EDL programmer is missing for " + model.Product);

        return Task.CompletedTask;
    }

    private static Task VariantFlagAsync()
    {
        using var env = new TestEnvironment();
        var database = new ModelDatabase(env.Paths, env.Log);

        var z60 = database.Find("NX721J")!;
        TestAssert.True(env.VariantFlags.Supports(z60), "NX721J has a variant table");
        var entries = env.VariantFlags.Load(z60);
        TestAssert.Equal(3, entries.Count, "NX721J variant count");

        var starry = VariantFlagService.FindByCode(entries, "IP_VG_CN");
        TestAssert.True(starry is not null, "IP_VG_CN is listed");
        TestAssert.Equal(32, starry!.Bytes.Length, "variant identifier is 32 bytes");
        TestAssert.Equal("IP_VG_CN", starry.AsciiCode, "the hex value decodes to the code");
        TestAssert.Equal("IP_VG_CN", VariantFlagService.FindByCode(entries, "ip_vg_cn")!.Code,
            "codes are matched case-insensitively");

        var magic9 = database.Find("NX769J")!;
        var magicEntries = env.VariantFlags.Load(magic9);
        TestAssert.Equal(4, magicEntries.Count, "NX769J variant count");
        TestAssert.True(magicEntries.Any(e => e.HasDuplicateHex),
            "duplicate hex values in the stock NX769J table are flagged");

        var plain = database.Find("P636A01")!;
        TestAssert.False(env.VariantFlags.Supports(plain), "P636A01 has no variant table");
        TestAssert.Equal(0, env.VariantFlags.Load(plain).Count, "missing table yields no entries");

        // Round trip: write the 32-byte identifier at offset 4320 of a ztecfg image.
        var image = Path.Combine(env.Root, "ztecfg.img");
        File.WriteAllBytes(image, new byte[8192]);
        VariantFlagService.WriteFlag(image, starry);
        TestAssert.Equal("IP_VG_CN", VariantFlagService.ReadFlag(image), "written code reads back");
        var bytes = File.ReadAllBytes(image);
        TestAssert.Equal((byte)'I', bytes[VariantFlagService.FlagOffset], "byte at the flag offset");
        TestAssert.Equal((byte)0, bytes[VariantFlagService.FlagOffset + VariantFlagService.FlagLength],
            "byte right after the flag is untouched");

        TestAssert.True(VariantFlagService.FindByCode(entries, "NOPE_XX") is null, "unknown code is not matched");
        TestAssert.False(VariantFlagService.TryParseHex("ZZ", out _), "invalid hex is rejected");
        TestAssert.True(VariantFlagService.TryParseHex("47454E5F434E", out var padded), "short hex is padded");
        TestAssert.Equal(32, padded.Length, "short hex is padded to 32 bytes");
        TestAssert.Equal("GEN_CN", VariantFlagService.DecodeFlag(padded), "padded value decodes to GEN_CN");

        return Task.CompletedTask;
    }

    private static int IndexOf(IReadOnlyList<WriteRecord> writes, string label, string fileName)
    {
        for (var i = 0; i < writes.Count; i++)
        {
            if (writes[i].Label.Equals(label, StringComparison.OrdinalIgnoreCase)
                && writes[i].FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string NewTempFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "zte-toolbox-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // best effort
        }
    }
}

internal static class TestAssert
{
    public static void True(bool value, string what)
    {
        if (!value) throw new InvalidOperationException("Expected true: " + what);
    }

    public static void False(bool value, string what)
    {
        if (value) throw new InvalidOperationException("Expected false: " + what);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException(
                $"{what}: expected '{expected}', got '{actual}'.");
    }

    public static async Task ThrowsAsync<T>(Func<Task> action, string what) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{what}: expected {typeof(T).Name}, got {ex.GetType().Name}.", ex);
        }

        throw new InvalidOperationException($"{what}: expected {typeof(T).Name}, no exception was thrown.");
    }
}
