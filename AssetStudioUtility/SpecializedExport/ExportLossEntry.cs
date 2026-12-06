using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.SpecializedExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportLossSeverity
    {
        Info = 0,
        Warning = 1,
        Loss = 2
    }

    public sealed record ExportLossEntry(
        string Code,
        string Category,
        ExportLossSeverity Severity,
        string Message,
        string? SourceDetail = null,
        string? TargetDetail = null);

    internal static class SpecializedExportJson
    {
        public static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static readonly JsonSerializerOptions Compact = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };

        public static string NormalizeNewLines(string json)
        {
            return json.Replace("\r\n", "\n").Replace("\r", "\n");
        }
    }
}
