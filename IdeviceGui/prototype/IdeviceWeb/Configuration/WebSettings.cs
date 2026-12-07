using System.IO;
using System.Text.Json;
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
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new WebSettings();

        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<WebSettings>(json, JsonOptions);
            return loaded ?? new WebSettings();
        }
        catch
        {
            try
            {
                var backup = path + $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
                File.Move(path, backup, overwrite: true);
            }
            catch
            {
                // Ignore backup errors and fall back to defaults.
            }

            return new WebSettings();
        }
    }

    public static void Save(string path, WebSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(settings);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var temp = path + $".tmp.{Environment.ProcessId}";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
