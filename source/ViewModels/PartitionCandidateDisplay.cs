namespace ZteToolbox.ViewModels;

/// <summary>Localized, read-only projection of an analyzer candidate for the UI.</summary>
public sealed record PartitionCandidateDisplay(
    string Label,
    int Lun,
    string SizeText,
    string ConfidenceText,
    string ReasonsText);
