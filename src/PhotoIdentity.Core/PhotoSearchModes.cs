namespace PhotoIdentity.Core;

public static class PhotoSearchModes
{
    public const string Combined = "combined";
    public const string Semantic = "semantic";
    public const string Caption = "caption";

    public static string Normalize(string? value)
    {
        string normalized = value?.Trim().ToLowerInvariant() ?? Combined;
        return normalized switch
        {
            Combined => Combined,
            Semantic => Semantic,
            Caption => Caption,
            _ => throw new ArgumentException(
                "Photo search mode must be 'combined', 'semantic' or 'caption'.",
                nameof(value)),
        };
    }
}
