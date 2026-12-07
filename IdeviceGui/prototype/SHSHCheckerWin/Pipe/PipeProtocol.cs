using System.Text.Json.Serialization;

namespace SHSHCheckerWin.Pipe;

internal sealed record PipeCapabilities(
    [property: JsonPropertyName("i4")] bool I4,
    [property: JsonPropertyName("cydia")] bool Cydia);

internal sealed record PipeErrorInfo(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

internal sealed record PipeBackupEntry(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("build")] string Build,
    [property: JsonPropertyName("model")] string? Model = null);

internal sealed record PipeSourceResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("elapsedMs")] long ElapsedMs,
    [property: JsonPropertyName("items")] IReadOnlyList<PipeBackupEntry> Items);

internal sealed class PipeQueryResponse
{
    [JsonPropertyName("schema")]
    public int Schema { get; init; } = 1;

    [JsonPropertyName("tool")]
    public string Tool { get; init; } = "SHSHChecker";

    [JsonPropertyName("version")]
    public string Version { get; init; } = PipeMode.AssemblyVersion;

    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("capabilities")]
    public PipeCapabilities? Capabilities { get; init; }

    [JsonPropertyName("ecid")]
    public string? Ecid { get; init; }

    [JsonPropertyName("ecidHex")]
    public string? EcidHex { get; init; }

    [JsonPropertyName("product")]
    public string? Product { get; init; }

    [JsonPropertyName("sources")]
    public Dictionary<string, PipeSourceResult>? Sources { get; init; }

    [JsonPropertyName("error")]
    public PipeErrorInfo? Error { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PipeQueryResponse))]
internal sealed partial class PipeJsonContext : JsonSerializerContext;
