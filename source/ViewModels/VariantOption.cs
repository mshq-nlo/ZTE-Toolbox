using ZteToolbox.Models;

namespace ZteToolbox.ViewModels;

/// <summary>A selectable "custom variant" row shown on the variant page.</summary>
public sealed class VariantOption
{
    public VariantOption(VariantFlagEntry entry, string displayName, string note)
    {
        Entry = entry;
        DisplayName = displayName;
        Note = note;
    }

    public VariantFlagEntry Entry { get; }
    public string Code => Entry.Code;
    public string DisplayName { get; }
    public string Note { get; }
    public string Hex => Entry.Hex;

    public override string ToString() => DisplayName;
}