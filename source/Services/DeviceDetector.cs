using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ZteToolbox.Models;

namespace ZteToolbox.Services;

public sealed class PnpDeviceNode
{
    public string InstanceId { get; init; } = "";
    public uint DevInst { get; init; }
    public uint ParentDevInst { get; init; }
    public string ParentInstanceId { get; init; } = "";
    public Guid ContainerId { get; init; }
    public string HardwareIds { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string Description { get; init; } = "";
    public string Service { get; init; } = "";
    public string PortName { get; init; } = "";
}

public sealed class PnpComPort
{
    public string PortName { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public uint DevInst { get; init; }
    public uint ParentDevInst { get; init; }
    public string ParentInstanceId { get; init; } = "";
    public Guid ContainerId { get; init; }
    public string FriendlyName { get; init; } = "";
    public string Source { get; init; } = "";
}

public sealed class PnpPortResolution
{
    public PortInfo Port { get; init; } = new();
    public string HardwareId { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string ContainerId { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string MappingSource { get; init; } = "";
    public string PortSource { get; init; } = "";
    public bool AmbiguousCom { get; init; }
}

public sealed partial class DeviceDetector
{
    private readonly IProcessRunner _process;
    private readonly PayloadPaths _paths;
    private readonly LogService _log;
    private readonly Dictionary<string, RootInfo> _rootCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rootCacheGate = new();

    public DeviceDetector(IProcessRunner process, PayloadPaths paths, LogService log)
    {
        _process = process;
        _paths = paths;
        _log = log;
    }

    public async Task<DeviceSnapshot> DetectAsync(CancellationToken cancellationToken = default, bool forceRoot = false)
    {
        var ports = GetPorts();
        var adb = await DetectAdbAsync(cancellationToken, forceRoot);
        if (adb is not null)
            return Enrich(adb, ports);

        var fastboot = await DetectFastbootAsync(cancellationToken);
        if (fastboot is not null)
            return Enrich(fastboot, ports);

        var edl = ports.FirstOrDefault(p => p.IsEdl);
        if (edl is not null)
            return Enrich(new DeviceSnapshot { Mode = DeviceMode.Edl, Serial = "", Description = edl.Description }, ports);

        var diag = ports.FirstOrDefault(p => p.IsDiag);
        if (diag is not null)
            return Enrich(new DeviceSnapshot { Mode = DeviceMode.QcDiag, Description = diag.Description }, ports);

        return new DeviceSnapshot { Ports = ports };
    }

    private static DeviceSnapshot Enrich(DeviceSnapshot snapshot, IReadOnlyList<PortInfo> ports)
    {
        return new DeviceSnapshot
        {
            Mode = snapshot.Mode,
            Serial = snapshot.Serial,
            Product = snapshot.Product,
            DeviceName = snapshot.DeviceName,
            AndroidVersion = snapshot.AndroidVersion,
            Sdk = snapshot.Sdk,
            Slot = snapshot.Slot,
            BootloaderState = snapshot.BootloaderState,
            VerifiedBootState = snapshot.VerifiedBootState,
            BootloaderSource = snapshot.BootloaderSource,
            BootloaderConfidence = snapshot.BootloaderConfidence,
            BootloaderConflict = snapshot.BootloaderConflict,
            BootloaderConflictDetail = snapshot.BootloaderConflictDetail,
            BootloaderRootConflict = snapshot.BootloaderRootConflict,
            BootloaderUnlocked = snapshot.BootloaderUnlocked,
            Root = snapshot.Root,
            Firmware = snapshot.Firmware,
            Description = snapshot.Description,
            FastbootProduct = snapshot.FastbootProduct,
            FastbootUnlocked = snapshot.FastbootUnlocked,
            FastbootSlot = snapshot.FastbootSlot,
            IsUserspaceFastboot = snapshot.IsUserspaceFastboot,
            DeviceCount = snapshot.DeviceCount,
            AmbiguousDevices = snapshot.AmbiguousDevices,
            Ports = ports
        };
    }

    private async Task<DeviceSnapshot?> DetectAdbAsync(CancellationToken ct, bool forceRoot)
    {
        var result = await _process.RunAsync(_paths.Tool("adb.exe"), ["devices", "-l"],
            source: "adb", timeout: TimeSpan.FromSeconds(8), cancellationToken: ct, mirrorOutput: false);
        if (!result.Success) return null;

        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                        && !l.StartsWith("* daemon", StringComparison.OrdinalIgnoreCase)
                        && l.Length > 0)
            .ToList();
        var line = lines.FirstOrDefault();
        if (line is null) return null;
        var ambiguous = lines.Count > 1
            ? string.Join(", ", lines.Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]))
            : "";

        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var serial = parts[0];
        var state = parts[1];
        var mode = state switch
        {
            "recovery" => DeviceMode.AdbRecovery,
            "sideload" => DeviceMode.AdbSideload,
            "unauthorized" => DeviceMode.AdbUnauthorized,
            "device" => DeviceMode.Adb,
            _ => DeviceMode.None
        };
        if (mode == DeviceMode.None) return null;

        string product = "", model = "", android = "", sdk = "", slot = "";
        var root = new RootInfo();
        var firmware = new FirmwareInfo();
        var boot = new BootloaderAnalysis();
        if (mode is DeviceMode.Adb or DeviceMode.AdbRecovery)
        {
            var props = await _process.RunAsync(_paths.Tool("adb.exe"), ["-s", serial, "shell", "getprop"],
                source: "adb", timeout: TimeSpan.FromSeconds(12), cancellationToken: ct, mirrorOutput: false);
            var map = ParseGetProp(props.Output);
            product = First(map, "ro.product.device", "ro.product.vendor.device", "ro.boot.product.hardware.sku",
                "ro.product.name", "ro.build.product").Trim();
            model = First(map, "ro.product.model", "ro.product.vendor.model", "ro.product.marketname").Trim();
            android = First(map, "ro.build.version.release").Trim();
            sdk = First(map, "ro.build.version.sdk").Trim();
            slot = First(map, "ro.boot.slot_suffix", "ro.boot.slot").Trim().TrimStart('_');
            firmware = BuildFirmwareInfo(map);
            root = await DetectRootInfoAsync(serial, map, forceRoot, ct);

            var cmdlineResult = await _process.RunAsync(_paths.Tool("adb.exe"),
                ["-s", serial, "shell", "cat /proc/cmdline"],
                source: "adb", timeout: TimeSpan.FromSeconds(7), cancellationToken: ct, mirrorOutput: false);
            boot = AnalyzeBootloader(map, cmdlineResult.Output, root);

            var bootMode = First(map, "ro.bootmode", "ro.boot.mode").Trim();
            if (mode == DeviceMode.Adb && bootMode.Contains("recovery", StringComparison.OrdinalIgnoreCase))
                mode = DeviceMode.AdbRecovery;
        }

        return new DeviceSnapshot
        {
            Mode = mode,
            Serial = serial,
            Product = product,
            DeviceName = model,
            AndroidVersion = android,
            Sdk = sdk,
            Slot = slot,
            BootloaderState = boot.State,
            VerifiedBootState = boot.VerifiedState,
            BootloaderSource = boot.Source,
            BootloaderConfidence = boot.Confidence,
            BootloaderConflict = boot.Conflict,
            BootloaderConflictDetail = boot.ConflictDetail,
            BootloaderRootConflict = boot.RootConflict,
            BootloaderUnlocked = boot.Unlocked,
            Root = root,
            Firmware = firmware,
            DeviceCount = lines.Count,
            AmbiguousDevices = ambiguous,
            Description = string.Join(" ", parts.Skip(2))
        };
    }

    private async Task<DeviceSnapshot?> DetectFastbootAsync(CancellationToken ct)
    {
        var devices = await _process.RunAsync(_paths.Tool("fastboot.exe"), ["devices"],
            source: "fastboot", timeout: TimeSpan.FromSeconds(6), cancellationToken: ct, mirrorOutput: false);
        if (!devices.Success) return null;

        var lines = devices.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var line = lines.FirstOrDefault();
        if (line is null) return null;
        var ambiguous = lines.Count > 1
            ? string.Join(", ", lines.Select(l => l.Split('\t', ' ')[0]))
            : "";

        var serial = line.Split('\t', ' ')[0];
        var product = await GetVarAsync(serial, "product", ct);
        var unlocked = await GetVarAsync(serial, "unlocked", ct);
        var slot = await GetVarAsync(serial, "current-slot", ct);
        var userspace = await GetVarAsync(serial, "is-userspace", ct);
        var mode = userspace.Equals("yes", StringComparison.OrdinalIgnoreCase) ? DeviceMode.Fastbootd : DeviceMode.Fastboot;
        var isUnlocked = unlocked.Equals("yes", StringComparison.OrdinalIgnoreCase)
            ? true
            : unlocked.Equals("no", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null;

        return new DeviceSnapshot
        {
            Mode = mode,
            Serial = serial,
            FastbootProduct = product,
            FastbootUnlocked = unlocked,
            FastbootSlot = slot,
            BootloaderState = isUnlocked switch
            {
                true => "unlocked",
                false => "locked",
                _ => unlocked
            },
            BootloaderUnlocked = isUnlocked,
            BootloaderSource = "Fastboot getvar",
            BootloaderConfidence = isUnlocked.HasValue ? "high" : "low",
            IsUserspaceFastboot = mode == DeviceMode.Fastbootd,
            DeviceCount = lines.Count,
            AmbiguousDevices = ambiguous,
            Description = mode == DeviceMode.Fastbootd ? "fastbootd" : "fastboot"
        };
    }

    private async Task<string> GetVarAsync(string serial, string variable, CancellationToken ct)
    {
        var result = await _process.RunAsync(_paths.Tool("fastboot.exe"), ["-s", serial, "getvar", variable],
            source: "fastboot", timeout: TimeSpan.FromSeconds(6), cancellationToken: ct, mirrorOutput: false);
        var text = result.Combined;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(variable + ":", StringComparison.OrdinalIgnoreCase))
                return line[(variable.Length + 1)..].Trim();
        }
        return "";
    }

    private async Task<RootInfo> DetectRootInfoAsync(string serial, Dictionary<string, string> props,
        bool forceRoot, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        lock (_rootCacheGate)
        {
            if (!forceRoot && _rootCache.TryGetValue(serial, out var cached))
            {
                var ttl = cached.TimedOut ? TimeSpan.FromSeconds(45) : TimeSpan.FromMinutes(10);
                if (now - cached.DetectedUtc < ttl) return cached;
            }
        }

        const string script = """
id 2>&1
echo __ZTE_SU_PATH__
command -v su 2>/dev/null || which su 2>/dev/null
echo __ZTE_SU_PATHS__
for p in /system/bin/su /system/xbin/su /sbin/su /data/adb/ksu/bin/su /data/adb/ap/bin/su /data/adb/magisk/su; do [ -e "$p" ] && echo "$p"; done
echo __ZTE_PACKAGES__
pm list packages 2>/dev/null | grep -E 'com.topjohnwu.magisk|io.github.huskydg.magisk|me.weishu.kernelsu|com.rifsxd.ksunext|com.sukisu.ultra|me.bmax.apatch|eu.chainfire.supersu|com.kingroot.kinguser'
echo __ZTE_ROOT__
su -c 'echo __ZTE_ROOT_ID__; id 2>&1; echo __ZTE_MAGISK__; magisk -v 2>&1; /data/adb/magisk/magisk64 -v 2>&1; /data/adb/magisk/magisk -v 2>&1; echo __ZTE_KSU__; ksud -V 2>&1; /data/adb/ksu/bin/ksud -V 2>&1; /data/adb/ksud -V 2>&1; echo __ZTE_APATCH__; apd -V 2>&1; /data/adb/ap/bin/apd -V 2>&1; /data/adb/apd -V 2>&1; echo __ZTE_SU_VER__; su -v 2>&1; su --version 2>&1; echo __ZTE_UNAME__; uname -a 2>&1; echo __ZTE_ROOT_END__' 2>&1
echo __ZTE_END__
""";
        var result = await _process.RunAsync(_paths.Tool("adb.exe"),
            ["-s", serial, "shell", script],
            source: "root", timeout: TimeSpan.FromSeconds(18), cancellationToken: ct, mirrorOutput: false);

        var info = ParseRootInfo(result.Combined, props, result.TimedOut);
        lock (_rootCacheGate) _rootCache[serial] = info;

        if (info.IsDetected)
            _log.Info("root", $"{info.Manager} {info.Version} detected ({info.Confidence} confidence).".Trim());
        else if (info.TimedOut)
            _log.Warn("root", "Root probe timed out. Grant root access to ADB shell, then refresh.");
        else
            _log.Trace("root", "No active root detected.");

        return info;
    }

    private static RootInfo ParseRootInfo(string text, Dictionary<string, string> props, bool timedOut)
    {
        var firstMarker = text.IndexOf("__ZTE_SU_PATH__", StringComparison.Ordinal);
        var prefix = firstMarker > 0 ? text[..firstMarker] : text;
        var suPathBlock = Between(text, "__ZTE_SU_PATH__", "__ZTE_SU_PATHS__");
        var suPathsBlock = Between(text, "__ZTE_SU_PATHS__", "__ZTE_PACKAGES__");
        var packageBlock = Between(text, "__ZTE_PACKAGES__", "__ZTE_ROOT__");
        var rootBlock = Between(text, "__ZTE_ROOT__", "__ZTE_END__");
        var rootIdBlock = Between(rootBlock, "__ZTE_ROOT_ID__", "__ZTE_MAGISK__");
        var magiskBlock = Between(rootBlock, "__ZTE_MAGISK__", "__ZTE_KSU__");
        var ksuBlock = Between(rootBlock, "__ZTE_KSU__", "__ZTE_APATCH__");
        var apatchBlock = Between(rootBlock, "__ZTE_APATCH__", "__ZTE_SU_VER__");
        var suVersionBlock = Between(rootBlock, "__ZTE_SU_VER__", "__ZTE_UNAME__");
        var unameBlock = Between(rootBlock, "__ZTE_UNAME__", "__ZTE_ROOT_END__");

        var packages = packageBlock.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
            .Select(line => line[8..].Trim())
            .Where(line => line.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var suPaths = (suPathBlock + "\n" + suPathsBlock)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Contains('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var suPath = suPaths.FirstOrDefault() ?? "";

        var magiskVersion = FindVersion(magiskBlock);
        var ksuVersion = FindVersion(ksuBlock);
        var apatchVersion = FindVersion(apatchBlock);
        var suVersion = FindVersion(suVersionBlock);

        string manager = "", package = "";
        if (packages.Contains("com.sukisu.ultra"))
        {
            manager = "SukiSU Ultra";
            package = "com.sukisu.ultra";
        }
        else if (packages.Contains("com.rifsxd.ksunext"))
        {
            manager = "KernelSU Next";
            package = "com.rifsxd.ksunext";
        }
        else if (packages.Contains("me.weishu.kernelsu"))
        {
            manager = "KernelSU";
            package = "me.weishu.kernelsu";
        }
        else if (packages.Contains("me.bmax.apatch"))
        {
            manager = "APatch";
            package = "me.bmax.apatch";
        }
        else if (packages.Contains("io.github.huskydg.magisk"))
        {
            manager = "Magisk Kitsune / Delta";
            package = "io.github.huskydg.magisk";
        }
        else if (packages.Contains("com.topjohnwu.magisk"))
        {
            manager = "Magisk";
            package = "com.topjohnwu.magisk";
        }
        else if (packages.Contains("eu.chainfire.supersu"))
        {
            manager = "SuperSU";
            package = "eu.chainfire.supersu";
        }
        else if (packages.Contains("com.kingroot.kinguser"))
        {
            manager = "KingRoot";
            package = "com.kingroot.kinguser";
        }
        else if (!string.IsNullOrWhiteSpace(magiskVersion))
        {
            manager = "Magisk";
        }
        else if (!string.IsNullOrWhiteSpace(ksuVersion))
        {
            manager = "KernelSU";
        }
        else if (!string.IsNullOrWhiteSpace(apatchVersion))
        {
            manager = "APatch";
        }
        else if (unameBlock.Contains("KernelSU", StringComparison.OrdinalIgnoreCase)
                 || unameBlock.Contains("SukiSU", StringComparison.OrdinalIgnoreCase))
        {
            manager = unameBlock.Contains("SukiSU", StringComparison.OrdinalIgnoreCase) ? "SukiSU Ultra" : "KernelSU";
        }
        else if (unameBlock.Contains("APatch", StringComparison.OrdinalIgnoreCase))
        {
            manager = "APatch";
        }

        var version = manager switch
        {
            "Magisk" or "Magisk Kitsune / Delta" => magiskVersion,
            "KernelSU" or "KernelSU Next" or "SukiSU Ultra" => ksuVersion,
            "APatch" => apatchVersion,
            "SuperSU" => suVersion,
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(version))
            version = First(props, "ro.magisk.version", "ro.kernelsu.version", "ro.sukisu.version",
                "ro.apatch.version").Trim();
        if (string.IsNullOrWhiteSpace(version)) version = suVersion;

        var rootAccess = rootIdBlock.Contains("uid=0", StringComparison.Ordinal)
                         || rootBlock.Contains("uid=0", StringComparison.Ordinal)
                         || prefix.Contains("uid=0", StringComparison.Ordinal);
        var managerInstalled = packages.Count > 0 || !string.IsNullOrWhiteSpace(manager);
        var artifacts = managerInstalled
                        || suPaths.Count > 0
                        || !string.IsNullOrWhiteSpace(magiskVersion)
                        || !string.IsNullOrWhiteSpace(ksuVersion)
                        || !string.IsNullOrWhiteSpace(apatchVersion);
        var detected = rootAccess || (artifacts && suPath.Length > 0);
        if (detected && string.IsNullOrWhiteSpace(manager))
            manager = rootAccess ? "Generic root (su)" : "Unknown root";
        if (detected && string.IsNullOrWhiteSpace(version) && manager == "Generic root (su)")
            version = suVersion;

        if (!detected)
        {
            manager = managerInstalled ? manager : "";
            version = "";
        }

        var evidence = new List<string>();
        if (rootAccess) evidence.Add("su uid=0");
        if (managerInstalled) evidence.Add("manager package");
        if (suPaths.Count > 0) evidence.Add("su binary");
        if (!string.IsNullOrWhiteSpace(magiskVersion)) evidence.Add("magisk -v");
        if (!string.IsNullOrWhiteSpace(ksuVersion)) evidence.Add("ksud -V");
        if (!string.IsNullOrWhiteSpace(apatchVersion)) evidence.Add("apd -V");
        if (timedOut) evidence.Add("probe timed out");

        var confidence = rootAccess && detected ? "high"
            : detected ? "medium"
            : timedOut ? "low"
            : "high";

        return new RootInfo
        {
            IsDetected = detected,
            ManagerInstalled = managerInstalled,
            Manager = manager,
            Version = version,
            SuPath = suPath,
            Package = package,
            Evidence = string.Join("; ", evidence),
            Confidence = confidence,
            TimedOut = timedOut,
            DetectedUtc = DateTime.UtcNow
        };
    }

    private static string FindVersion(string block)
    {
        foreach (var line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line, @"(?<![A-Za-z0-9])(\d+(?:\.\d+){1,3}(?:[-+][A-Za-z0-9._-]+)?)");
            if (match.Success) return match.Groups[1].Value.Trim();
        }
        return "";
    }

    private static BootloaderAnalysis AnalyzeBootloader(Dictionary<string, string> map, string cmdline, RootInfo root)
    {
        var signals = new List<(string Source, bool Unlocked, int Weight)>();
        void Add(string source, string value, int weight)
        {
            switch (value.Trim().ToLowerInvariant())
            {
                case "1":
                case "locked":
                case "green":
                case "yellow":
                    signals.Add((source, false, weight));
                    break;
                case "0":
                case "unlocked":
                case "orange":
                case "red":
                    signals.Add((source, true, weight));
                    break;
            }
        }

        Add("flash.locked", First(map, "ro.boot.flash.locked"), 2);
        Add("verifiedbootstate", First(map, "ro.boot.verifiedbootstate"), 3);
        Add("vbmeta.device_state", First(map, "ro.boot.vbmeta.device_state"), 3);
        Add("secureboot", First(map, "ro.secureboot.lockstate"), 1);
        Add("cmdline.flash.locked", CmdlineValue(cmdline, "androidboot.flash.locked"), 3);
        Add("cmdline.verifiedbootstate", CmdlineValue(cmdline, "androidboot.verifiedbootstate"), 3);
        Add("cmdline.vbmeta.device_state", CmdlineValue(cmdline, "androidboot.vbmeta.device_state"), 3);

        var verified = First(map, "ro.boot.verifiedbootstate").Trim();
        var source = cmdline.Contains("androidboot.", StringComparison.Ordinal)
            ? "ADB properties + /proc/cmdline"
            : "ADB properties";

        if (signals.Count == 0)
        {
            return new BootloaderAnalysis
            {
                State = verified.Length > 0 ? verified : "unknown",
                VerifiedState = verified,
                Source = source,
                Confidence = "low"
            };
        }

        var conflict = signals.Select(s => s.Unlocked).Distinct().Count() > 1;
        bool unlocked;
        if (!conflict)
        {
            unlocked = signals[0].Unlocked;
        }
        else
        {
            var unlockedWeight = signals.Where(s => s.Unlocked).Sum(s => s.Weight);
            var lockedWeight = signals.Where(s => !s.Unlocked).Sum(s => s.Weight);
            if (unlockedWeight != lockedWeight) unlocked = unlockedWeight > lockedWeight;
            else unlocked = signals.Any(s => s.Unlocked && s.Weight >= 3);
        }

        var rootConflict = root.IsDetected && !unlocked;
        var confidence = conflict || rootConflict ? "low"
            : signals.Count >= 2 ? "high"
            : "medium";
        var detail = string.Join(", ", signals.Select(s => $"{s.Source}={(s.Unlocked ? "unlocked" : "locked")}"));

        return new BootloaderAnalysis
        {
            State = unlocked ? "unlocked" : "locked",
            VerifiedState = verified,
            Source = source,
            Confidence = confidence,
            Conflict = conflict,
            ConflictDetail = conflict ? detail : "",
            RootConflict = rootConflict,
            Unlocked = unlocked
        };
    }

    private static FirmwareInfo BuildFirmwareInfo(Dictionary<string, string> map)
    {
        var android = First(map, "ro.build.version.release", "ro.system.build.version.release").Trim();
        var patch = First(map, "ro.build.version.security_patch", "ro.vendor.build.security_patch").Trim();
        var build = First(map, "ro.build.version.incremental", "ro.system.build.version.incremental",
            "ro.vendor.build.version.incremental", "ro.build.id").Trim();
        var display = First(map, "ro.build.display.id", "ro.system.build.display.id").Trim();
        var fingerprint = First(map, "ro.build.fingerprint", "ro.system.build.fingerprint").Trim();
        var lineage = First(map, "ro.lineage.version", "ro.lineage.build.version", "ro.cm.version").Trim();

        string name = "", version = "", source = "", region = "";
        if (!string.IsNullOrWhiteSpace(lineage))
        {
            name = "LineageOS";
            version = VersionFrom(lineage, name);
            source = "ro.lineage.version";
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            var romName = First(map, "ro.build.nubia.rom.name", "ro.nubia.rom.name",
                "ro.build.redmagic.rom.name", "ro.redmagic.rom.name", "ro.build.nubia.os.name").Trim();
            var romVersion = First(map, "ro.build.nubia.rom.version.display", "ro.build.nubia.rom.version",
                "ro.nubia.rom.version", "ro.build.redmagic.rom.version", "ro.redmagic.rom.version").Trim();
            if (!string.IsNullOrWhiteSpace(romName))
            {
                name = NormalizeRomName(romName);
                version = CleanVersion(romVersion, name);
                source = "Nubia / RedMagic ROM properties";
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            var haystack = string.Join("\n", new[] { display, build, fingerprint,
                string.Join("\n", map.Values) });
            var match = Regex.Match(haystack,
                @"(?<![A-Za-z0-9])(RedMagic\s*OS|Nubia\s*OS|MyOS|LineageOS|Evolution\s*X|Pixel\s*Experience|crDroid|HyperOS|MIUI|Flyme|ColorOS|OriginOS|OxygenOS|One\s*UI)(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase);
            if (match.Success)
            {
                name = NormalizeRomName(match.Groups[1].Value);
                version = VersionFrom(match.Value, name);
                if (string.IsNullOrWhiteSpace(version)) version = VersionFrom(display, name);
                source = "build display / fingerprint";
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = !string.IsNullOrWhiteSpace(display) ? display
                : !string.IsNullOrWhiteSpace(build) ? build
                : fingerprint;
            source = !string.IsNullOrWhiteSpace(display) ? "ro.build.display.id"
                : !string.IsNullOrWhiteSpace(build) ? "ro.build.version.incremental"
                : "ro.build.fingerprint";
        }

        region = First(map, "ro.build.nubia.rom.region", "ro.nubia.rom.region",
            "ro.build.redmagic.rom.region", "ro.redmagic.rom.region", "ro.product.locale.region").Trim();
        if (string.IsNullOrWhiteSpace(region))
            region = ExtractRegion(string.Join(" ", new[] { version, display, build, fingerprint }));

        version = CleanVersion(version, name);
        if (string.IsNullOrWhiteSpace(version) && name.Equals("LineageOS", StringComparison.OrdinalIgnoreCase))
            version = VersionFrom(display, name);
        if (!string.IsNullOrWhiteSpace(region) && !string.IsNullOrWhiteSpace(version)
            && version.EndsWith(region, StringComparison.OrdinalIgnoreCase))
        {
            var prefix = version[..^region.Length].TrimEnd('_', '-', ' ');
            if (prefix.Length > 0 && char.IsLetterOrDigit(prefix[^1]))
                version = prefix + " " + region;
        }

        return new FirmwareInfo
        {
            Name = name,
            Version = version,
            Region = region,
            Build = build,
            Android = android,
            SecurityPatch = patch,
            Source = source
        };
    }

    private static string NormalizeRomName(string raw)
    {
        var value = raw.Trim();
        var lower = value.ToLowerInvariant();
        if (lower.Contains("redmagic") || value.Contains("红魔")) return "RedMagic OS";
        if (lower.Contains("lineage")) return "LineageOS";
        if (lower.Contains("nubia") || value.Contains("努比亚")) return "Nubia OS";
        if (lower.Contains("hyperos")) return "HyperOS";
        if (lower.Contains("miui")) return "MIUI";
        if (lower.Contains("myos")) return "MyOS";
        if (lower.Contains("evolution")) return "Evolution X";
        if (lower.Contains("pixel")) return "Pixel Experience";
        if (lower.Contains("crdroid")) return "crDroid";
        if (lower.Contains("oxygen")) return "OxygenOS";
        if (lower.Contains("color")) return "ColorOS";
        if (lower.Contains("origin")) return "OriginOS";
        if (lower.Contains("one ui")) return "One UI";
        if (lower.Contains("flyme")) return "Flyme";
        return value;
    }

    private static string CleanVersion(string raw, string name)
    {
        var value = raw.Trim().Trim('_', '-', ' ', ':');
        if (!string.IsNullOrWhiteSpace(name) && value.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            value = value[name.Length..].Trim('_', '-', ' ', ':');
        return value.Replace('_', ' ').Trim();
    }

    private static string VersionFrom(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var value = text;
        var index = value.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) value = value[(index + name.Length)..];
        var match = Regex.Match(value, @"(?<![A-Za-z0-9])(\d+(?:\.\d+){1,3}(?:[A-Za-z0-9._-]*)?)");
        return match.Success ? match.Groups[1].Value.Trim('_', '-', '.') : "";
    }

    private static string ExtractRegion(string text)
    {
        var match = Regex.Match(text,
            @"(?<![A-Za-z])(EEA|GLOBAL|LATAM|APAC|MEA|EU|CN|RU|IN|US)(?![A-Za-z])",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : "";
    }

    private static string CmdlineValue(string cmdline, string key)
    {
        var match = Regex.Match(cmdline, @"(?:^|\s)" + Regex.Escape(key) + @"=(\S+)");
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static string Between(string text, string start, string end)
    {
        var index = text.IndexOf(start, StringComparison.Ordinal);
        if (index < 0) return "";
        index += start.Length;
        var finish = text.IndexOf(end, index, StringComparison.Ordinal);
        if (finish < 0) finish = text.Length;
        return text[index..finish].Trim();
    }

    private sealed class BootloaderAnalysis
    {
        public string State { get; init; } = "";
        public string VerifiedState { get; init; } = "";
        public string Source { get; init; } = "";
        public string Confidence { get; init; } = "";
        public bool Conflict { get; init; }
        public string ConflictDetail { get; init; } = "";
        public bool RootConflict { get; init; }
        public bool? Unlocked { get; init; }
    }

    private static Dictionary<string, string> ParseGetProp(string output)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('[') || !line.Contains("]: [")) continue;
            var end = line.IndexOf("]: [", StringComparison.Ordinal);
            if (end <= 1) continue;
            var key = line[1..end];
            var valueStart = end + 4;
            var valueEnd = line.LastIndexOf(']');
            if (valueEnd <= valueStart) continue;
            map[key] = line[valueStart..valueEnd];
        }
        return map;
    }

    private static string First(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
            if (map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return "";
    }

    public async Task<DeviceSnapshot> WaitForModeAsync(
        IReadOnlySet<DeviceMode> modes,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<string>? progress = null)
    {
        var started = DateTime.UtcNow;
        var lastMode = DeviceMode.None;
        while (DateTime.UtcNow - started < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await DetectAsync(cancellationToken);
            if (snapshot.Mode != lastMode)
            {
                lastMode = snapshot.Mode;
                progress?.Invoke($"Detected mode: {snapshot.ModeText}");
            }
            if (modes.Contains(snapshot.Mode)) return snapshot;
            await Task.Delay(1200, cancellationToken);
        }
        throw new TimeoutException("Timed out waiting for the device. Expected: " + string.Join(", ", modes));
    }

    public async Task WaitForEdlAsync(TimeSpan timeout, CancellationToken ct, Action<string>? progress = null)
    {
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < timeout)
        {
            ct.ThrowIfCancellationRequested();
            var port = GetPorts().FirstOrDefault(p => p.IsEdl && p.HasComPort);
            if (port is not null) return;
            progress?.Invoke("Waiting for Qualcomm HS-USB QDLoader 9008 (COM port)...");
            await Task.Delay(1000, ct);
        }
        throw new TimeoutException(
            "Qualcomm 9008 was not found as a COM port. Check the USB cable and install the QDLoader driver.");
    }

    /// <summary>
    /// Finds the single USB PnP container that owns an interface whose USB serial
    /// exactly equals the ADB serial. This is what ties an ADB target to a DIAG
    /// COM port; a count of one ADB and one COM is not accepted as proof.
    /// </summary>
    public string? GetUsbContainerForSerial(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        var devices = new List<PnpDeviceNode>();
        var comPorts = new List<PnpComPort>();
        try
        {
            EnumeratePnpDevices(devices, comPorts, message => _log.Trace("ports", message));
        }
        catch (Exception ex)
        {
            _log.Trace("ports", "SetupAPI enumeration failed: " + ex.Message);
            return null;
        }
        return SelectContainerForSerial(devices, serial);
    }

    public static string? SelectContainerForSerial(IEnumerable<PnpDeviceNode> devices,
        string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return null;
        var wanted = serial.Trim();
        var containers = devices
            .Where(device => IsUsbInstanceWithSerial(device.InstanceId, wanted))
            .Select(device => device.ContainerId)
            .Where(container => container != Guid.Empty)
            .Distinct()
            .ToList();
        return containers.Count == 1 ? containers[0].ToString("D") : null;
    }

    private static bool IsUsbInstanceWithSerial(string instanceId, string serial)
    {
        if (string.IsNullOrWhiteSpace(instanceId)
            || !instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
            return false;
        var split = instanceId.LastIndexOf('\\');
        if (split < 0 || split + 1 >= instanceId.Length) return false;
        return instanceId[(split + 1)..].Equals(serial, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<PortInfo> GetPorts()
    {
        var devices = new List<PnpDeviceNode>();
        var comPorts = new List<PnpComPort>();
        try
        {
            EnumeratePnpDevices(devices, comPorts, message => _log.Trace("ports", message));
        }
        catch (Exception ex)
        {
            _log.Trace("ports", "SetupAPI enumeration failed: " + ex.Message);
        }

        var ports = ResolvePnpPorts(devices, comPorts, message => _log.Trace("ports", message))
            .Select(resolution => resolution.Port)
            .ToList();

        var seenCom = new HashSet<string>(
            ports.Where(port => port.HasComPort).Select(port => port.Name),
            StringComparer.OrdinalIgnoreCase);

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key is not null)
            {
                foreach (var valueName in key.GetValueNames())
                {
                    if (key.GetValue(valueName) is not string portName) continue;
                    var match = ComPortRegex().Match(portName);
                    if (!match.Success || !seenCom.Add(match.Value.ToUpperInvariant())) continue;
                    ports.Add(new PortInfo
                    {
                        Name = match.Value.ToUpperInvariant(),
                        Description = valueName + " (unclassified serial port)",
                        HasComPort = true
                    });
                }
            }
        }
        catch { }

        return ports
            .OrderBy(port => port.IsEdl ? 0 : port.IsDiag ? 1 : 2)
            .ThenBy(port => port.Number)
            .ToList();
    }

    private static void EnumeratePnpDevices(List<PnpDeviceNode> devices, List<PnpComPort> comPorts,
        Action<string> log)
    {
        var set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (set == InvalidHandleValue)
        {
            log("SetupDiGetClassDevs failed: Win32 error " + Marshal.GetLastWin32Error());
            return;
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref data))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ERROR_NO_MORE_ITEMS)
                        log("SetupDiEnumDeviceInfo stopped: Win32 error " + error);
                    break;
                }

                var friendly = GetProperty(set, ref data, SPDRP_FRIENDLYNAME);
                var description = GetProperty(set, ref data, SPDRP_DEVICEDESC);
                var hardware = GetProperty(set, ref data, SPDRP_HARDWAREID);
                var service = GetProperty(set, ref data, SPDRP_SERVICE);
                var instance = GetInstanceId(set, ref data);
                if (string.IsNullOrWhiteSpace(friendly) && string.IsNullOrWhiteSpace(description)
                    && string.IsNullOrWhiteSpace(instance))
                    continue;

                var parent = GetParentDevInst(data.DevInst);
                var node = new PnpDeviceNode
                {
                    InstanceId = instance,
                    DevInst = data.DevInst,
                    ParentDevInst = parent,
                    ParentInstanceId = GetInstanceId(parent),
                    ContainerId = GetContainerId(set, ref data),
                    HardwareIds = hardware,
                    FriendlyName = friendly,
                    Description = description,
                    Service = service,
                    PortName = GetPortName(set, ref data)
                };
                devices.Add(node);

                var directPort = ComPortRegex().Match(node.PortName);
                if (directPort.Success)
                {
                    comPorts.Add(CreateComCandidate(node, directPort.Value.ToUpperInvariant(), "devkey-port-name"));
                    continue;
                }

                var friendlyPort = ComPortRegex().Match(friendly);
                if (friendlyPort.Success)
                    comPorts.Add(CreateComCandidate(node, friendlyPort.Value.ToUpperInvariant(), "friendly-name"));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    public static IReadOnlyList<PnpPortResolution> ResolvePnpPorts(
        IReadOnlyList<PnpDeviceNode> devices,
        IReadOnlyList<PnpComPort> comPorts,
        Action<string>? log = null)
    {
        var results = new List<PnpPortResolution>();
        var parents = new Dictionary<uint, uint>();
        foreach (var device in devices) parents[device.DevInst] = device.ParentDevInst;
        foreach (var port in comPorts) parents[port.DevInst] = port.ParentDevInst;

        var candidates = new List<PnpComPort>();
        var candidateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(PnpComPort candidate)
        {
            if (candidateKeys.Add(candidate.DevInst + "|" + candidate.PortName))
                candidates.Add(candidate);
        }

        foreach (var port in comPorts) AddCandidate(port);
        foreach (var device in devices)
        {
            var direct = ComPortRegex().Match(device.PortName);
            if (direct.Success)
            {
                AddCandidate(CreateComCandidate(device, direct.Value.ToUpperInvariant(), "devnode-port-property"));
                continue;
            }
            var friendly = ComPortRegex().Match(device.FriendlyName);
            if (friendly.Success)
                AddCandidate(CreateComCandidate(device, friendly.Value.ToUpperInvariant(), "friendly-name"));
        }

        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            var (qualcomm, edl, diag) = ClassifyPnpDevice(device);
            if (!qualcomm) continue;
            var key = string.IsNullOrWhiteSpace(device.InstanceId)
                ? "devinst:" + device.DevInst
                : device.InstanceId;
            if (!seenInstances.Add(key)) continue;

            var available = candidates.Where(candidate => !claimed.Contains(candidate.PortName)).ToList();
            var (matches, source) = FindComMatches(device, available, parents);
            var ambiguous = matches.Count > 1;
            var selected = matches.Count == 1 ? matches[0] : null;
            if (selected is not null) claimed.Add(selected.PortName);

            var port = new PortInfo
            {
                Name = selected?.PortName ?? (edl ? "USB 9008" : "USB Diag"),
                Description = string.IsNullOrWhiteSpace(device.FriendlyName)
                    ? (string.IsNullOrWhiteSpace(device.Description) ? device.InstanceId : device.Description)
                    : device.FriendlyName,
                InstanceId = device.InstanceId,
                ContainerId = device.ContainerId == Guid.Empty ? "" : device.ContainerId.ToString("D"),
                MappingSource = selected is not null ? source : ambiguous ? "ambiguous" : "none",
                IsQualcomm = true,
                IsEdl = edl,
                IsDiag = diag,
                HasComPort = selected is not null
            };
            var resolution = new PnpPortResolution
            {
                Port = port,
                HardwareId = device.HardwareIds,
                InstanceId = device.InstanceId,
                ContainerId = device.ContainerId == Guid.Empty ? "" : device.ContainerId.ToString("D"),
                FriendlyName = device.FriendlyName,
                MappingSource = selected is not null ? source : ambiguous ? "ambiguous" : "none",
                PortSource = selected?.Source ?? "",
                AmbiguousCom = ambiguous
            };
            results.Add(resolution);
            LogPnpResolution(resolution, matches, log);
        }

        return results;
    }

    private static PnpComPort CreateComCandidate(PnpDeviceNode node, string portName, string source) => new()
    {
        PortName = portName,
        InstanceId = node.InstanceId,
        DevInst = node.DevInst,
        ParentDevInst = node.ParentDevInst,
        ParentInstanceId = node.ParentInstanceId,
        ContainerId = node.ContainerId,
        FriendlyName = node.FriendlyName,
        Source = source
    };

    private static (bool Qualcomm, bool Edl, bool Diag) ClassifyPnpDevice(PnpDeviceNode node)
    {
        var hardware = node.HardwareIds;
        var instance = node.InstanceId;
        var identity = string.Join(" ", hardware, instance);
        var labels = string.Join(" ", node.FriendlyName, node.Description, node.Service);
        var qualcomm = identity.Contains("VID_05C6", StringComparison.OrdinalIgnoreCase)
                       || hardware.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase)
                       || instance.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase);
        if (!qualcomm) return (false, false, false);

        var edl = identity.Contains("PID_9008", StringComparison.OrdinalIgnoreCase)
                  || hardware.Contains("9008", StringComparison.OrdinalIgnoreCase)
                  || labels.Contains("9008", StringComparison.OrdinalIgnoreCase)
                  || labels.Contains("QDLoader", StringComparison.OrdinalIgnoreCase);
        var diag = !edl
                   && (identity.Contains("PID_901D", StringComparison.OrdinalIgnoreCase)
                       || labels.Contains("Diag", StringComparison.OrdinalIgnoreCase)
                       || labels.Contains("Diagnostic", StringComparison.OrdinalIgnoreCase));
        return (true, edl, diag);
    }

    private static (List<PnpComPort> Matches, string Source) FindComMatches(
        PnpDeviceNode device,
        List<PnpComPort> available,
        Dictionary<uint, uint> parents)
    {
        var exact = available.Where(candidate => candidate.DevInst == device.DevInst).ToList();
        if (exact.Count > 0) return (exact, "devnode");

        if (device.ContainerId != Guid.Empty)
        {
            var byContainer = available
                .Where(candidate => candidate.ContainerId == device.ContainerId)
                .ToList();
            if (byContainer.Count > 0) return (byContainer, "container-id");
        }

        var byAncestry = available
            .Where(candidate => IsAncestorOrDescendant(device.DevInst, candidate.DevInst, parents))
            .ToList();
        if (byAncestry.Count > 0) return (byAncestry, "parent-chain");

        if (device.ParentDevInst != 0)
        {
            var siblings = available
                .Where(candidate => candidate.ParentDevInst == device.ParentDevInst
                    && (string.IsNullOrWhiteSpace(device.ParentInstanceId)
                        || string.IsNullOrWhiteSpace(candidate.ParentInstanceId)
                        || device.ParentInstanceId.Equals(candidate.ParentInstanceId,
                            StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (siblings.Count > 0) return (siblings, "parent-chain");
        }

        return ([], "none");
    }

    private static bool IsAncestorOrDescendant(uint left, uint right, Dictionary<uint, uint> parents)
    {
        return IsInParentChain(left, right, parents) || IsInParentChain(right, left, parents);
    }

    private static bool IsInParentChain(uint ancestor, uint descendant, Dictionary<uint, uint> parents)
    {
        if (ancestor == 0 || descendant == 0) return false;
        var current = descendant;
        for (var depth = 0; depth < 64 && current != 0; depth++)
        {
            if (current == ancestor) return true;
            if (!parents.TryGetValue(current, out var parent)) return false;
            current = parent;
        }
        return false;
    }

    private static void LogPnpResolution(PnpPortResolution resolution,
        IReadOnlyList<PnpComPort> matches, Action<string>? log)
    {
        if (log is null) return;
        var friendly = string.IsNullOrWhiteSpace(resolution.FriendlyName)
            ? "(empty)"
            : resolution.FriendlyName;
        var container = string.IsNullOrWhiteSpace(resolution.ContainerId)
            ? "(none)"
            : resolution.ContainerId;
        var outcome = resolution.Port.HasComPort
            ? $"{resolution.Port.Name} (mapping={resolution.MappingSource}, portSource={resolution.PortSource})"
            : resolution.AmbiguousCom
                ? $"no COM (mapping=ambiguous, candidates={string.Join(", ", matches.Select(m => m.PortName))})"
                : "no COM (USB-only, mapping=none)";
        log($"PnP {(resolution.Port.IsEdl ? "EDL" : "Diag")} hardware='{resolution.HardwareId}' " +
            $"instance='{resolution.InstanceId}' container='{container}' friendly='{friendly}' => {outcome}");
    }

    private static string GetProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property)
    {
        var buffer = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, property, out _, buffer, (uint)buffer.Length, out var size))
            return "";
        var length = (int)Math.Min(size, buffer.Length);
        var text = Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0');
        return property == SPDRP_HARDWAREID
            ? string.Join(" ", text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            : text;
    }

    private static string GetInstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceId(set, ref data, sb, (uint)sb.Capacity, out _) ? sb.ToString() : "";
    }

    private static string GetInstanceId(uint devInst)
    {
        if (devInst == 0) return "";
        var sb = new StringBuilder(512);
        return CM_Get_Device_ID(devInst, sb, (uint)sb.Capacity, 0) == 0 ? sb.ToString() : "";
    }

    private static uint GetParentDevInst(uint devInst)
    {
        if (devInst == 0) return 0;
        return CM_Get_Parent(out var parent, devInst, 0) == 0 ? parent : 0;
    }

    private static Guid GetContainerId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var key = DeviceContainerIdKey;
        var buffer = new byte[16];
        if (!SetupDiGetDeviceProperty(set, ref data, ref key, out var type, buffer,
                (uint)buffer.Length, out _, 0))
            return Guid.Empty;
        return type == DEVPROP_TYPE_GUID ? new Guid(buffer.AsSpan(0, 16)) : Guid.Empty;
    }

    private static string GetPortName(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var handle = SetupDiOpenDevRegKey(set, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
        if (handle == IntPtr.Zero || handle == InvalidHandleValue) return "";
        try
        {
            var buffer = new byte[512];
            var size = (uint)buffer.Length;
            if (RegQueryValueEx(handle, "PortName", IntPtr.Zero, out var type, buffer, ref size) != 0)
                return "";
            if (type != REG_SZ || size < 2) return "";
            return Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, buffer.Length)).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(handle);
        }
    }

    [GeneratedRegex(@"COM\d+", RegexOptions.IgnoreCase)]
    private static partial Regex ComPortRegex();

    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_ALLCLASSES = 0x04;
    private const int ERROR_NO_MORE_ITEMS = 259;
    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const uint SPDRP_DEVICEDESC = 0x00;
    private const uint SPDRP_HARDWAREID = 0x01;
    private const uint SPDRP_SERVICE = 0x04;
    private const uint SPDRP_FRIENDLYNAME = 0x0C;
    private const uint DICS_FLAG_GLOBAL = 0x01;
    private const uint DIREG_DEV = 0x01;
    private const uint KEY_READ = 0x20019;
    private const uint DEVPROP_TYPE_GUID = 0x0000000D;
    private const uint REG_SZ = 1;
    private static readonly DEVPROPKEY DeviceContainerIdKey = new()
    {
        FormatId = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"),
        PropertyId = 2
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property,
        out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceProperty(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DEVPROPKEY propertyKey,
        out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize,
        out uint requiredSize, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint scope,
        uint hwProfile, uint keyType, uint samDesired);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Get_Parent(out uint parentDevInst, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CM_Get_Device_ID(
        uint devInst, StringBuilder buffer, uint bufferLength, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueEx(
        IntPtr hKey, string valueName, IntPtr reserved, out uint type,
        byte[] data, ref uint dataSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}
