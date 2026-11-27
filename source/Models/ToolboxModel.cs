namespace ZteToolbox.Models;

public sealed class ToolboxModel
{
    public string Product { get; init; } = "";
    public string Name { get; init; } = "";
    public string EnglishName { get; init; } = "";
    public string Cpu { get; init; } = "";
    public string StorageType { get; init; } = "";
    public string BlPlan { get; init; } = "";
    public string BlPlanFrp { get; init; } = "";
    public string ParLayout { get; init; } = "";
    public string BootPartition { get; init; } = "boot";
    public bool PressKeyToEdl { get; init; }
    public string EdlConfigurePlan { get; init; } = "common";

    public bool IsAB => ParLayout.StartsWith("ab", StringComparison.OrdinalIgnoreCase);
    public bool IsAOnly => ParLayout.Equals("aonly", StringComparison.OrdinalIgnoreCase);
    public bool IsUfs => StorageType.Equals("ufs", StringComparison.OrdinalIgnoreCase);
    public bool IsEmmc => StorageType.Equals("emmc", StringComparison.OrdinalIgnoreCase);
    public bool SupportsUnlock => !string.IsNullOrWhiteSpace(BlPlan) && !BlPlan.Equals("n", StringComparison.OrdinalIgnoreCase);
    public bool SupportsLock => SupportsUnlock && !BlPlan.StartsWith("special__", StringComparison.OrdinalIgnoreCase) && !BlPlan.Equals("avb", StringComparison.OrdinalIgnoreCase);

    public string DisplayName
    {
        get
        {
            var english = string.IsNullOrWhiteSpace(EnglishName) ? Product : EnglishName;
            return string.IsNullOrWhiteSpace(Product) ? english : $"{Product}  ·  {english}";
        }
    }

    public string ShortName => string.IsNullOrWhiteSpace(EnglishName) ? Product : EnglishName;

    public override string ToString() => DisplayName;
}
