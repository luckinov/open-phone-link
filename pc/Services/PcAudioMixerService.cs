using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace PhoneBridgePc.Services;

public enum PcMixMode
{
    Mix,  // Keep all PC apps at 100% (normal mix with phone audio)
    Duck, // Lower other PC apps to 30% while phone audio plays
    Solo  // Mute other PC apps while phone audio plays
}

/// <summary>
/// Controls volume/mute of OTHER Windows audio sessions on the target playback device
/// so the user can choose between normal mixing, ducking PC background audio, or soloing phone audio.
/// Always restores original volumes on stop or app exit.
/// </summary>
public sealed class PcAudioMixerService : IDisposable
{
    private readonly object _lock = new();
    private readonly int _selfPid = Environment.ProcessId;
    private readonly Dictionary<string, (float Volume, bool Muted)> _savedSessions = new();
    private string? _appliedDeviceId;
    private PcMixMode _appliedMode = PcMixMode.Mix;

    public void Apply(string? renderDeviceId, PcMixMode mode, bool active, int? extraExcludedPid = null)
    {
        lock (_lock)
        {
            if (!active || mode == PcMixMode.Mix)
            {
                RestoreLocked();
                return;
            }

            if (_appliedDeviceId != renderDeviceId)
            {
                RestoreLocked();
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = !string.IsNullOrWhiteSpace(renderDeviceId)
                    ? enumerator.GetDevice(renderDeviceId)
                    : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

                var sessions = device.AudioSessionManager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    try
                    {
                        var pid = (int)session.GetProcessID;
                        if (pid == 0 || pid == _selfPid || (extraExcludedPid.HasValue && pid == extraExcludedPid.Value)) continue;

                        var key = session.GetSessionInstanceIdentifier;
                        if (string.IsNullOrEmpty(key)) key = $"pid:{pid}:{i}";

                        var vol = session.SimpleAudioVolume;
                        if (!_savedSessions.ContainsKey(key))
                        {
                            _savedSessions[key] = (vol.Volume, vol.Mute);
                        }

                        var orig = _savedSessions[key];
                        if (mode == PcMixMode.Solo)
                        {
                            vol.Mute = true;
                        }
                        else if (mode == PcMixMode.Duck)
                        {
                            vol.Mute = orig.Muted;
                            vol.Volume = MathF.Min(orig.Volume, orig.Volume * 0.30f);
                        }
                    }
                    catch
                    {
                        // Ignore protected/system audio sessions
                    }
                }

                _appliedDeviceId = device.ID;
                _appliedMode = mode;
            }
            catch
            {
                // Device may have been disconnected
            }
        }
    }

    public void Restore()
    {
        lock (_lock)
        {
            RestoreLocked();
        }
    }

    private void RestoreLocked()
    {
        if (_savedSessions.Count == 0)
        {
            _appliedDeviceId = null;
            _appliedMode = PcMixMode.Mix;
            return;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = !string.IsNullOrWhiteSpace(_appliedDeviceId)
                ? enumerator.GetDevice(_appliedDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                try
                {
                    var pid = (int)session.GetProcessID;
                    if (pid == 0 || pid == _selfPid) continue;

                    var key = session.GetSessionInstanceIdentifier;
                    if (string.IsNullOrEmpty(key)) key = $"pid:{pid}:{i}";

                    if (_savedSessions.TryGetValue(key, out var orig))
                    {
                        session.SimpleAudioVolume.Volume = orig.Volume;
                        session.SimpleAudioVolume.Mute = orig.Muted;
                    }
                }
                catch
                {
                    // Ignore exited processes
                }
            }
        }
        catch
        {
            // Ignore device removal on shutdown
        }
        finally
        {
            _savedSessions.Clear();
            _appliedDeviceId = null;
            _appliedMode = PcMixMode.Mix;
        }
    }

    public void Dispose()
    {
        Restore();
    }
}
