using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;
using IdeviceWeb.Views;

namespace IdeviceWeb.Configuration;

internal sealed record WebSettings(
    int HttpPort = 8090,
    int HttpsPort = 8443,
    string? PreferredInterfaceIp = null,
    bool EnableLibrary = true,
    bool EnableRepo = true,
    bool EnableOta = false,
    bool EnableRemote = false,
    bool RequirePinForRead = false,
    string Language = "system",
    string ThemeStyle = "Fluent",
    string ThemeMode = "System")
{
    public ThemeConfig ToThemeConfig()
        => new ThemeConfig(ThemeStyle, ThemeMode, true, true).Normalize();
}

internal static class WebSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static WebSettings Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new WebSettings();

        var read = JsonSettingsFile.Read(path);
        switch (read.Status)
        {
            case JsonSettingsReadStatus.Ok:
                try
                {
                    var loaded = read.Object!.Deserialize<WebSettings>(JsonOptions);
                    return loaded ?? new WebSettings();
                }
                catch
                {
                    JsonSettingsFile.BackupCorrupt(path, move: true);
                    return new WebSettings();
                }
            case JsonSettingsReadStatus.Corrupt:
                JsonSettingsFile.BackupCorrupt(path, move: true);
                return new WebSettings();
            default:
                return new WebSettings();
        }
    }

    public static void Save(string path, WebSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(settings);

        var obj = JsonSerializer.SerializeToNode(settings, JsonOptions) as JsonObject ?? new JsonObject();
        JsonSettingsFile.WriteAtomic(path, obj, JsonOptions);
    }
}
