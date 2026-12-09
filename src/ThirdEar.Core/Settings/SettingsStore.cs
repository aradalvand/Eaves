using System.Text.Json;
using System.Text.Json.Serialization;

namespace ThirdEar.Core.Settings;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext;

public sealed class SettingsStore
{
    private readonly string _settingsPath;
    private readonly Lock _ioLock = new();

    public SettingsStore(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? GetDefaultSettingsPath();
    }

    public string SettingsPath => _settingsPath;

    public static string GetDefaultAppDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThirdEar");

    public static string GetDefaultSettingsPath() =>
        Path.Combine(GetDefaultAppDataDirectory(), "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                var fresh = new AppSettings();
                fresh.EnsureValid();
                return fresh;
            }

            string json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings) ?? new AppSettings();
            // Detect pre-v2 files that lacked SchemaVersion so new copy format defaults migrate cleanly
            if (!json.Contains("\"SchemaVersion\"", StringComparison.OrdinalIgnoreCase))
                settings.SchemaVersion = 1;
            settings.EnsureValid();
            return settings;
        }
        catch
        {
            var fallback = new AppSettings();
            fallback.EnsureValid();
            return fallback;
        }
    }

    public string Serialize(AppSettings settings)
    {
        settings.EnsureValid();
        return JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
    }

    public void Save(AppSettings settings) => SaveRawJson(Serialize(settings));

    public void SaveRawJson(string json)
    {
        lock (_ioLock)
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _settingsPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}
