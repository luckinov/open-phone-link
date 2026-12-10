using System.IO;
using System.Text.Json;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Services;

public sealed class SettingsService
{
    private readonly string _filePath;
    private readonly object _lock = new();

    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneBridgePc");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "settings.json");
        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Options);
                if (loaded is not null)
                {
                    if (loaded.SettingsSchemaVersion < 2)
                    {
                        // Migrate away from double-NS conflict & overly aggressive 18ms mic buffer
                        if (string.Equals(loaded.AudioSource, "voice_communication", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.AudioSource = "mic";
                        }
                        if (loaded.TargetLatencyMs < 35)
                        {
                            loaded.TargetLatencyMs = 45;
                        }
                        if (string.Equals(loaded.LatencyProfile, "ultra", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.LatencyProfile = "balanced";
                        }
                        loaded.PhoneBypassEffects = true;
                        loaded.SettingsSchemaVersion = 2;
                        try
                        {
                            File.WriteAllText(_filePath, JsonSerializer.Serialize(loaded, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }));
                        }
                        catch { }
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file
        }
        return new AppSettings();
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                var json = JsonSerializer.Serialize(Current, new JsonSerializerOptions(JsonDefaults.Options)
                {
                    WriteIndented = true
                });
                File.WriteAllText(_filePath, json);
            }
            catch
            {
                // Ignore transient disk write failures
            }
        }
    }
}
