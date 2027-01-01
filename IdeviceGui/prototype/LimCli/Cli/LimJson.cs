using System.Text.Encodings.Web;
using System.Text.Json;

namespace LimCli.Cli;

/// <summary>JSON 信封序列化（schemaVersion=1，键名固定英文，不受 --lang 影响）。</summary>
internal static class LimJson
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Success(string command, object? data)
        => JsonSerializer.Serialize(new LimEnvelope(1, true, command, data, null), s_options);

    public static string Failure(string command, int code, string type, string message, object? data = null)
        => JsonSerializer.Serialize(new LimEnvelope(1, false, command, data, new LimError(code, type, message)), s_options);
}