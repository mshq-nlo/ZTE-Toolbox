namespace ZteToolbox.Models;

public sealed class RootInfo
{
    public bool IsDetected { get; init; }
    public bool ManagerInstalled { get; init; }
    public string Manager { get; init; } = "";
    public string Version { get; init; } = "";
    public string SuPath { get; init; } = "";
    public string Package { get; init; } = "";
    public string Evidence { get; init; } = "";
    public string Confidence { get; init; } = "";
    public bool TimedOut { get; init; }
    public DateTime DetectedUtc { get; init; } = DateTime.UtcNow;
}

public sealed class FirmwareInfo
{
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Region { get; init; } = "";
    public string Build { get; init; } = "";
    public string Android { get; init; } = "";
    public string SecurityPatch { get; init; } = "";
    public string Source { get; init; } = "";

    public string DisplayName
    {
        get
        {
            var text = Name.Trim();
            if (string.IsNullOrWhiteSpace(text))
                return "—";
            if (!string.IsNullOrWhiteSpace(Version)
                && !text.Contains(Version, StringComparison.OrdinalIgnoreCase))
                text += " " + Version.Trim();
            if (!string.IsNullOrWhiteSpace(Region)
                && !text.Contains(Region, StringComparison.OrdinalIgnoreCase))
                text += " " + Region.Trim();
            return text;
        }
    }
}

public enum DeviceMode
{
    None,
    Adb,
    AdbRecovery,
    AdbSideload,
    AdbUnauthorized,
    Fastboot,
    Fastbootd,
    Edl,
    QcDiag
}

public sealed class PortInfo
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string InstanceId { get; init; } = "";
    public string ContainerId { get; init; } = "";
    public string MappingSource { get; init; } = "";
    public bool IsQualcomm { get; init; }
    public bool IsEdl { get; init; }
    public bool IsDiag { get; init; }
    public bool HasComPort { get; init; } = true;
    public int Number => Name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(Name[3..], out var n) ? n : 999;

    public string TargetKey => string.IsNullOrWhiteSpace(InstanceId)
        ? Name
        : InstanceId + "|" + Name;

    public override string ToString() => $"{Name} — {Description}";
}

public sealed class DeviceSnapshot
{
    public static DeviceSnapshot Empty { get; } = new();

    public DeviceMode Mode { get; init; }
    public string Serial { get; init; } = "";
    public string Product { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string AndroidVersion { get; init; } = "";
    public string Sdk { get; init; } = "";
    public string Slot { get; init; } = "";
    public string BootloaderState { get; init; } = "";
    public string VerifiedBootState { get; init; } = "";
    public string BootloaderSource { get; init; } = "";
    public string BootloaderConfidence { get; init; } = "";
    public bool BootloaderConflict { get; init; }
    public string BootloaderConflictDetail { get; init; } = "";
    public bool BootloaderRootConflict { get; init; }
    public bool? BootloaderUnlocked { get; init; }
    public RootInfo Root { get; init; } = new();
    public FirmwareInfo Firmware { get; init; } = new();
    public string Description { get; init; } = "";
    public string FastbootProduct { get; init; } = "";
    public string FastbootUnlocked { get; init; } = "";
    public string FastbootSlot { get; init; } = "";
    public bool IsUserspaceFastboot { get; init; }
    public int DeviceCount { get; init; } = 1;
    public string AmbiguousDevices { get; init; } = "";
    public bool HasMultipleDevices => DeviceCount > 1;
    public IReadOnlyList<PortInfo> Ports { get; init; } = Array.Empty<PortInfo>();
    public IReadOnlyList<PortInfo> EdlPorts => Ports.Where(p => p.IsEdl).ToList();
    public IReadOnlyList<PortInfo> DiagPorts => Ports.Where(p => p.IsDiag).ToList();
    public PortInfo? EdlPort => EdlPorts.Count == 1 ? EdlPorts[0] : null;
    public PortInfo? DiagPort => DiagPorts.Count == 1 ? DiagPorts[0] : null;

    public bool IsConnected => Mode != DeviceMode.None;
    public bool IsAdb => Mode is DeviceMode.Adb or DeviceMode.AdbRecovery or DeviceMode.AdbSideload;
    public bool IsFastboot => Mode is DeviceMode.Fastboot or DeviceMode.Fastbootd;

    public bool IsUnlocked => BootloaderUnlocked
        ?? (BootloaderState.Contains("orange", StringComparison.OrdinalIgnoreCase)
            || BootloaderState.Contains("unlocked", StringComparison.OrdinalIgnoreCase)
            || FastbootUnlocked.Equals("yes", StringComparison.OrdinalIgnoreCase));

    public string DisplayModel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Product)) return Product;
            if (!string.IsNullOrWhiteSpace(FastbootProduct)) return FastbootProduct;
            if (!string.IsNullOrWhiteSpace(DeviceName)) return DeviceName;
            return "—";
        }
    }

    public string ModeText => Mode switch
    {
        DeviceMode.Adb => "ADB",
        DeviceMode.AdbRecovery => "ADB · Recovery",
        DeviceMode.AdbSideload => "ADB · Sideload",
        DeviceMode.AdbUnauthorized => "ADB · Unauthorized",
        DeviceMode.Fastboot => "Fastboot",
        DeviceMode.Fastbootd => "Fastbootd",
        DeviceMode.Edl => "EDL 9008",
        DeviceMode.QcDiag => "QDLoader · Diag",
        _ => "—"
    };
}
