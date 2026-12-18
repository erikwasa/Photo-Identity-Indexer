using System.Text.Json;

namespace PhotoIdentity.Cli;

/// <summary>Shared, reused serializer options for CLI JSON output (CA1869).</summary>
internal static class CliJsonOptions
{
    public static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static readonly JsonSerializerOptions CamelCaseIndented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
    };
}
