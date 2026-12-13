using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDriveMcp.Tools;

/// <summary>Compact JSON for tool results: camelCase, no indentation, nulls left out.</summary>
internal static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}
