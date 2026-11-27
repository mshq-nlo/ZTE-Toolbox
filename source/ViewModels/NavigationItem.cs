using System.Windows.Media;

namespace ZteToolbox.ViewModels;

public sealed class NavigationItem
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Group { get; init; }
    public required string Glyph { get; init; }
    public required Brush IconBrush { get; init; }
}
