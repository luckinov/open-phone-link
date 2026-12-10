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
                    var needsSave = false;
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
                        needsSave = true;
                    }

                    if (loaded.SettingsSchemaVersion < 3)
                    {
                        // Migrate v1.x single TransportMode + PlaybackEngine -> v2.0 independent dual-channel fields
                        var legacyTransport = (loaded.TransportMode ?? "usb").Trim().ToLowerInvariant();
                        loaded.MicTransportMode = legacyTransport is "wifi" or "bluetooth" ? legacyTransport : "usb";

                        var legacyEngine = (loaded.PlaybackEngine ?? "scrcpy").Trim().ToLowerInvariant();
                        loaded.PlaybackTransportMode = legacyTransport switch
                        {
                            "bluetooth" => "bluetooth",
                            "wifi" => "wifi",
                            _ => legacyEngine == "app" ? "usb_app" : "usb_scrcpy"
                        };

                        loaded.SettingsSchemaVersion = 3;
                        needsSave = true;
                    }

                    // Always sanitize independent channel values
                    var micNorm = (loaded.MicTransportMode ?? "usb").Trim().ToLowerInvariant();
                    if (micNorm is not ("usb" or "wifi" or "bluetooth"))
                    {
                        loaded.MicTransportMode = "usb";
                        needsSave = true;
                    }
                    else
                    {
                        loaded.MicTransportMode = micNorm;
                    }

                    var pbNorm = (loaded.PlaybackTransportMode ?? "usb_scrcpy").Trim().ToLowerInvariant();
                    if (pbNorm is not ("usb_scrcpy" or "usb_app" or "wifi" or "bluetooth"))
                    {
                        loaded.PlaybackTransportMode = "usb_scrcpy";
                        needsSave = true;
                    }
                    else
                    {
                        loaded.PlaybackTransportMode = pbNorm;
                    }

                    if (needsSave)
                    {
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
