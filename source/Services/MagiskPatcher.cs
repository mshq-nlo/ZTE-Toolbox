using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed partial class MagiskPatcher
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;

    public MagiskPatcher(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public async Task<string> PatchBootAsync(string bootImage, string magiskApk, string outputImage,
        string abi = "arm64-v8a", bool legacySar = false, CancellationToken ct = default)
    {
        if (!File.Exists(bootImage)) throw new FileNotFoundException("Boot image not found", bootImage);
        if (!File.Exists(magiskApk)) throw new FileNotFoundException("Magisk APK not found", magiskApk);

        var work = _paths.NewWorkDirectory("magisk");
        _log.Info("magisk", "Patch workspace: " + work);
        try
        {
            var components = await ExtractComponentsAsync(magiskApk, work, abi, ct);
            var boot = Path.Combine(work, "boot.img");
            File.Copy(bootImage, boot, overwrite: true);

            var unpack = await RunMagiskbootAsync(work, ["unpack", bootImage], ct, TimeSpan.FromMinutes(5));
            if (unpack.ExitCode is not (0 or 2) || !File.Exists(Path.Combine(work, "header")))
                throw new InvalidOperationException("magiskboot could not unpack the boot image.\n" + unpack.Combined);
            if (unpack.ExitCode == 2) _log.Warn("magisk", "ChromeOS boot image detected; repack may require additional signing.");

            var ramdisk = Path.Combine(work, "ramdisk.cpio");
            string sha1 = "";
            var skipBackup = false;
            if (File.Exists(ramdisk))
            {
                var test = await RunMagiskbootAsync(work, ["cpio", "ramdisk.cpio", "test"], ct,
                    TimeSpan.FromMinutes(2), throwOnError: false);
                switch (test.ExitCode)
                {
                    case 0:
                        sha1 = await Sha1Async(work, bootImage, ct);
                        File.Copy(ramdisk, Path.Combine(work, "ramdisk.cpio.orig"), overwrite: true);
                        _log.Info("magisk", "Stock boot image detected.");
                        break;
                    case 1:
                        _log.Info("magisk", "Existing Magisk patch detected; restoring original ramdisk first.");
                        var restore = await RunMagiskbootAsync(work,
                            ["cpio", "ramdisk.cpio", "extract .backup/.magisk config.orig", "restore"],
                            ct, TimeSpan.FromMinutes(2));
                        var configOrig = Path.Combine(work, "config.orig");
                        if (File.Exists(configOrig))
                        {
                            sha1 = ReadSha1(configOrig);
                            File.Delete(configOrig);
                        }
                        File.Copy(ramdisk, Path.Combine(work, "ramdisk.cpio.orig"), overwrite: true);
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The ramdisk was patched by an unsupported program. Restore a stock boot image first.");
                }
            }
            else
            {
                skipBackup = true;
                _log.Warn("magisk", "No ramdisk.cpio in boot image; patching kernel-only boot image.");
            }

            await CompressAsync(work, components.Magisk, "magisk.xz", ct);
            await CompressAsync(work, components.Stub, "stub.xz", ct);
            await CompressAsync(work, components.InitLd, "init-ld.xz", ct);

            var config = Path.Combine(work, "config");
            var configLines = new List<string>
            {
                "KEEPVERITY=true",
                "KEEPFORCEENCRYPT=true",
                "RECOVERYMODE=false"
            };
            if (!string.IsNullOrWhiteSpace(sha1)) configLines.Add("SHA1=" + sha1);
            await File.WriteAllLinesAsync(config, configLines, new UTF8Encoding(false), ct);

            var cpioArgs = new List<string>
            {
                "cpio", "ramdisk.cpio",
                $"add 0750 init {components.MagiskInit}",
                "mkdir 0750 overlay.d",
                "mkdir 0750 overlay.d/sbin",
                "add 0644 overlay.d/sbin/magisk.xz magisk.xz",
                "add 0644 overlay.d/sbin/stub.xz stub.xz",
                "add 0644 overlay.d/sbin/init-ld.xz init-ld.xz",
                "patch"
            };
            if (!skipBackup) cpioArgs.Add("backup ramdisk.cpio.orig");
            cpioArgs.Add("mkdir 000 .backup");
            cpioArgs.Add("add 000 .backup/.magisk config");
            var patch = await RunMagiskbootAsync(work, cpioArgs, ct, TimeSpan.FromMinutes(5));
            if (!patch.Success)
                throw new InvalidOperationException("Patching ramdisk.cpio failed.\n" + patch.Combined);

            foreach (var dtb in new[] { "dtb", "kernel_dtb", "extra" })
            {
                var dtbPath = Path.Combine(work, dtb);
                if (!File.Exists(dtbPath)) continue;
                var test = await RunMagiskbootAsync(work, ["dtb", dtb, "test"], ct,
                    TimeSpan.FromMinutes(2), throwOnError: false);
                if (!test.Success)
                    throw new InvalidOperationException(
                        $"Boot image {dtb} was patched by an old unsupported Magisk. Restore a stock image first.");
                var dtbPatch = await RunMagiskbootAsync(work, ["dtb", dtb, "patch"], ct,
                    TimeSpan.FromMinutes(2), throwOnError: false);
                if (!dtbPatch.Success) _log.Warn("magisk", $"Patching {dtb} fstab failed (non-fatal).");
            }

            var kernel = Path.Combine(work, "kernel");
            if (File.Exists(kernel))
            {
                var patched = false;
                foreach (var (from, to) in KernelPatches)
                {
                    var r = await RunMagiskbootAsync(work, ["hexpatch", "kernel", from, to], ct,
                        TimeSpan.FromMinutes(2), throwOnError: false);
                    if (r.Success) patched = true;
                }
                if (legacySar)
                {
                    // Magisk patches skip_initramfs -> want_initramfs only for legacy SAR.
                    // Doing this on a modern two-stage-init image can prevent it from booting.
                    var sar = await RunMagiskbootAsync(work,
                        ["hexpatch", "kernel", "736B69705F696E697472616D667300",
                         "77616E745F696E697472616D667300"],
                        ct, TimeSpan.FromMinutes(2), throwOnError: false);
                    if (sar.Success && !patched) patched = true;
                }
                if (!patched)
                {
                    _log.Info("magisk", "Kernel did not need patching; removing raw kernel before repack.");
                    File.Delete(kernel);
                }
            }

            var repack = await RunMagiskbootAsync(work, ["repack", bootImage, "boot_new.img"], ct,
                TimeSpan.FromMinutes(5));
            var patchedBoot = Path.Combine(work, "boot_new.img");
            if (!repack.Success || !File.Exists(patchedBoot))
                throw new InvalidOperationException("magiskboot repack failed.\n" + repack.Combined);

            var originalSize = new FileInfo(bootImage).Length;
            var newSize = new FileInfo(patchedBoot).Length;
            if (originalSize != newSize)
                _log.Warn("magisk", $"Patched boot size differs from original ({originalSize} -> {newSize} bytes).");

            Directory.CreateDirectory(Path.GetDirectoryName(outputImage)!);
            File.Copy(patchedBoot, outputImage, overwrite: true);
            _log.Success("magisk", "Patched boot image created: " + outputImage);
            return outputImage;
        }
        finally
        {
            // Keep the workspace for diagnostics; it is cleaned by the maintenance action.
        }
    }

    public async Task<string> InjectRecoveryAsync(string bootImage, string recoveryImage, string outputImage,
        CancellationToken ct = default)
    {
        if (!File.Exists(bootImage)) throw new FileNotFoundException("Boot image not found", bootImage);
        if (!File.Exists(recoveryImage)) throw new FileNotFoundException("Recovery image not found", recoveryImage);

        var work = _paths.NewWorkDirectory("recinst");
        var recoveryWork = Path.Combine(work, "recovery");
        Directory.CreateDirectory(recoveryWork);
        try
        {
            string newRamdisk;
            if (recoveryImage.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
            {
                var unpackRec = await RunMagiskbootAsync(recoveryWork, ["unpack", recoveryImage], ct,
                    TimeSpan.FromMinutes(5), throwOnError: false);
                newRamdisk = Path.Combine(recoveryWork, "ramdisk.cpio");
                if (!File.Exists(newRamdisk))
                    throw new InvalidOperationException("Could not extract ramdisk.cpio from the recovery image.\n" + unpackRec.Combined);
            }
            else
            {
                newRamdisk = Path.Combine(recoveryWork, "ramdisk.cpio");
                File.Copy(recoveryImage, newRamdisk, overwrite: true);
            }

            var unpack = await RunMagiskbootAsync(work, ["unpack", "-h", bootImage], ct,
                TimeSpan.FromMinutes(5), throwOnError: false);
            var header = Path.Combine(work, "header");
            if (!File.Exists(header))
                throw new InvalidOperationException("Could not unpack the boot image header.\n" + unpack.Combined);

            var headerLines = await File.ReadAllLinesAsync(header, ct);
            for (var i = 0; i < headerLines.Length; i++)
            {
                if (!headerLines[i].StartsWith("cmdline=", StringComparison.Ordinal)) continue;
                var cleaned = Regex.Replace(headerLines[i], @"\s*skip_override\s*", " ");
                cleaned = Regex.Replace(cleaned, @"\s+", " ").TrimEnd();
                headerLines[i] = cleaned;
            }
            await File.WriteAllLinesAsync(header, headerLines, new UTF8Encoding(false), ct);

            var kernel = Path.Combine(work, "kernel");
            if (File.Exists(kernel))
            {
                var hex = await RunMagiskbootAsync(work,
                    ["hexpatch", "kernel", "77616E745F696E697472616D6673", "736B69705F696E697472616D6673"],
                    ct, TimeSpan.FromMinutes(2), throwOnError: false);
                if (!hex.Success) _log.Warn("recinst", "Recovery kernel hexpatch did not match (non-fatal).");
            }

            File.Copy(newRamdisk, Path.Combine(work, "ramdisk.cpio"), overwrite: true);
            var repack = await RunMagiskbootAsync(work, ["repack", bootImage, "boot_new.img"], ct,
                TimeSpan.FromMinutes(5));
            var patched = Path.Combine(work, "boot_new.img");
            if (!repack.Success || !File.Exists(patched))
                throw new InvalidOperationException("Repacking the boot image failed.\n" + repack.Combined);
            Directory.CreateDirectory(Path.GetDirectoryName(outputImage)!);
            File.Copy(patched, outputImage, overwrite: true);
            _log.Success("recinst", "Recovery-injected boot image created: " + outputImage);
            return outputImage;
        }
        finally { }
    }

    private sealed record Components(string MagiskInit, string Magisk, string Stub, string InitLd);

    private async Task<Components> ExtractComponentsAsync(string apk, string work, string abi, CancellationToken ct)
    {
        var abiDir = abi.Contains("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64-v8a"
            : abi.Contains("x86_64", StringComparison.OrdinalIgnoreCase) ? "x86_64"
            : abi.Contains("x86", StringComparison.OrdinalIgnoreCase) ? "x86"
            : "armeabi-v7a";

        var args = new List<string>
        {
            "e", "-y", "-aoa", "-o" + work, apk,
            $"lib/{abiDir}/libmagiskinit.so",
            $"lib/{abiDir}/libmagisk.so",
            $"lib/{abiDir}/libmagisk64.so",
            $"lib/{abiDir}/libmagisk32.so",
            $"lib/{abiDir}/libinit-ld.so",
            "assets/stub.apk",
            "assets/boot_patch.sh",
            "arm/magiskinit",
            "arm/magiskinit64"
        };
        var result = await _process.RunAsync(_paths.Tool("7z.exe"), args, work, "magisk", TimeSpan.FromMinutes(3), ct);
        if (!result.Success)
            throw new InvalidOperationException("Could not extract Magisk components.\n" + result.Combined);

        var magiskInit = FirstExisting(work, "libmagiskinit.so", "magiskinit64", "magiskinit");
        var magisk = FirstExisting(work, "libmagisk.so", "libmagisk64.so", "libmagisk32.so");
        var stub = FirstExisting(work, "stub.apk");
        var initLd = FirstExisting(work, "libinit-ld.so");
        if (magiskInit is null || magisk is null || stub is null || initLd is null)
            throw new InvalidOperationException("The selected Magisk package does not contain the required patch components.");

        // magiskboot expects the conventional short file names inside the workspace.
        var magiskInitName = "magiskinit";
        var magiskName = "magisk";
        var initLdName = "init-ld";
        File.Copy(magiskInit, Path.Combine(work, magiskInitName), overwrite: true);
        File.Copy(magisk, Path.Combine(work, magiskName), overwrite: true);
        File.Copy(initLd, Path.Combine(work, initLdName), overwrite: true);
        File.Copy(stub, Path.Combine(work, "stub.apk"), overwrite: true);
        _log.Info("magisk", $"Using Magisk components from {abiDir}.");
        return new Components(magiskInitName, magiskName, "stub.apk", initLdName);
    }

    private static string? FirstExisting(string dir, params string[] names)
    {
        foreach (var name in names)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private async Task<string> Sha1Async(string work, string bootImage, CancellationToken ct)
    {
        var result = await RunMagiskbootAsync(work, ["sha1", bootImage], ct, TimeSpan.FromMinutes(1),
            throwOnError: false);
        return Sha1Regex().Match(result.Output).Success
            ? Sha1Regex().Match(result.Output).Value
            : result.Output.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";
    }

    private static string ReadSha1(string configOrig)
    {
        try
        {
            foreach (var line in File.ReadAllLines(configOrig))
            {
                if (!line.StartsWith("SHA1=", StringComparison.Ordinal)) continue;
                var match = Sha1Regex().Match(line[5..]);
                if (match.Success) return match.Value;
            }
        }
        catch { }
        return "";
    }

    private async Task CompressAsync(string work, string source, string output, CancellationToken ct)
    {
        var result = await RunMagiskbootAsync(work, ["compress=xz", source, output], ct,
            TimeSpan.FromMinutes(3));
        if (!result.Success || !File.Exists(Path.Combine(work, output)))
            throw new InvalidOperationException($"Compressing {source} failed.\n" + result.Combined);
    }

    private Task<ProcessResult> RunMagiskbootAsync(string work, IEnumerable<string> args, CancellationToken ct,
        TimeSpan timeout, bool throwOnError = true)
    {
        var list = args.ToList();
        if (list.Count > 0 && !list[0].Contains('=') && list[0] is not "unpack" and not "repack" and not "cpio"
            and not "dtb" and not "hexpatch" and not "sha1" and not "cleanup")
            return RunMagiskbootAsync(work, list, ct, timeout, throwOnError);
        return _process.RunAsync(_paths.Tool("magiskboot.exe"), list, work, "magiskboot", timeout, ct);
    }

    private static readonly (string From, string To)[] KernelPatches =
    [
        ("49010054011440B93FA00F71E9000054010840B93FA00F7189000054001840B91FA00F7188010054",
         "A1020054011440B93FA00F7140020054010840B93FA00F71E0010054001840B91FA00F7181010054"),
        ("821B8012", "E2FF8F12"),
        ("70726F63615F636F6E66696700", "70726F63615F6D616769736B00")
    ];

    [GeneratedRegex("[a-fA-F0-9]{40}")]
    private static partial Regex Sha1Regex();
}
