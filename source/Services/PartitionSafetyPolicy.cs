namespace ZteToolbox.Services;

public enum PartitionRiskClass
{
    Normal,
    BootChain,
    DeviceSpecific,
    GptMetadata
}

/// <summary>
/// Central policy for manual writes and backup/restore. It classifies GPT labels
/// only; it never changes LUN, start sector, sector count or chooses a target.
/// </summary>
public static class PartitionSafetyPolicy
{
    private static readonly HashSet<string> DeviceSpecificNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "persist", "persistbak", "modem", "modemst1", "modemst2", "fsg", "fsc",
        "nvram", "nvdata", "nvcfg", "nvdef", "protect1", "protect2", "protect3",
        "calibration", "cal", "calib", "devinfo", "frp", "radio", "dsp",
        "bluetooth", "wlan", "wifi", "sensor", "sensors", "factory", "oem",
        "misc", "para", "sp", "sec", "secdata", "metadata"
    };

    private static readonly HashSet<string> BootChainNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "boot", "init_boot", "recovery", "vendor_boot", "dtbo", "dtb", "vbmeta",
        "vbmeta_system", "vbmeta_vendor", "vbmeta_boot", "super", "xbl", "xbl_config",
        "abl", "tz", "hyp", "rpm", "devcfg", "keymaster", "cmnlib", "cmnlib64",
        "uefisecapp", "sbl1", "sbl", "tzbsp", "aop", "qhee", "qsee", "qseecom",
        "spss", "bootloader"
    };

    private static readonly string[] DeviceSpecificPrefixes =
    {
        "efs", "nv", "protect", "modemst"
    };

    private static readonly string[] BootChainPrefixes =
    {
        "aboot", "xbl", "abl", "tz", "hyp", "rpm", "devcfg", "keymaster", "cmnlib",
        "uefisecapp"
    };

    public static PartitionRiskClass Classify(string? label)
    {
        var name = NormalizeLabel(label);
        if (name.Length == 0) return PartitionRiskClass.Normal;
        if (name is "primarygpt" or "backupgpt" or "gpt" or "gpt_main" or "gpt_backup")
            return PartitionRiskClass.GptMetadata;
        if (DeviceSpecificNames.Contains(name)
            || DeviceSpecificPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            return PartitionRiskClass.DeviceSpecific;
        if (BootChainNames.Contains(name)
            || BootChainPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            return PartitionRiskClass.BootChain;
        return PartitionRiskClass.Normal;
    }

    public static bool IsSensitive(string? label) =>
        Classify(label) is not PartitionRiskClass.Normal;

    public static bool RequiresDeviceIdentity(string? label) =>
        Classify(label) == PartitionRiskClass.DeviceSpecific;

    public static bool RequiresFullSizeImage(string? label) =>
        IsSensitive(label);

    public static bool IsGptMetadata(string? label) =>
        Classify(label) == PartitionRiskClass.GptMetadata;

    public static string NormalizeLabel(string? label)
    {
        var name = (label ?? "").Trim().ToLowerInvariant();
        if (name.Length > 2 && (name.EndsWith("_a", StringComparison.Ordinal)
                                || name.EndsWith("_b", StringComparison.Ordinal)))
            name = name[..^2];
        return name.Replace('-', '_');
    }

    public static string CategoryKey(PartitionRiskClass value) => value switch
    {
        PartitionRiskClass.BootChain => "boot-chain",
        PartitionRiskClass.DeviceSpecific => "device-specific",
        PartitionRiskClass.GptMetadata => "gpt-metadata",
        _ => "normal"
    };
}
