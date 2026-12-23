namespace FsCopilot;

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The app's persisted preferences: <c>settings.json</c> beside the executable, next to the
/// downloaded profiles in <c>Definitions/</c>. Loaded once at start; every change is saved
/// shortly after it happens. A file that cannot be read yields defaults, never a failure.
/// Serialisation is source-generated so trimming cannot remove what it needs.
/// </summary>
public sealed class Settings : IDisposable
{
    public static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private Timer? _pending;

    /// <summary>Exe name of the ATC app the user picked, or null for whichever known app is running.</summary>
    public string? AtcApp { get; set; }
    public double AtcVolume { get; set; } = 1.0;
    public bool AtcMuted { get; set; }
    /// <summary>A350: ATC is heard through this pilot's own radio panel (receive switch and volume).</summary>
    public bool AtcSideVolume { get; set; } = true;
    /// <summary>A350: the aircraft's position follows the pilot flying, and leaves a sim that keeps freezing.</summary>
    public bool PositionAuto { get; set; } = true;
    /// <summary>The ATC app's own mixer level, and the last level FS Copilot set (-1: none), so a
    /// level left lowered by a crash is never taken for the pilot's own.</summary>
    public float AtcAppMixer { get; set; } = -1;
    public float AtcAppMixerSet { get; set; } = -1;

    /// <summary>GSX: a pick in one pilot's GSX menu is made in the other's too.</summary>
    public bool GsxShare { get; set; } = true;
    /// <summary>GSX: pushback picks are shared too (off: the position sync and two tugs could fight).</summary>
    public bool GsxPushback { get; set; }

    /// <summary>ATC: both pilots talk to the ATC app on the PC that shares ATC.</summary>
    public bool AtcTalk { get; set; } = true;
    /// <summary>ATC: the ATC app's push-to-talk key (Windows virtual-key code), pressed for the other pilot.</summary>
    public int AtcPttKey { get; set; } = 0xA2;   // Left Ctrl
    /// <summary>ATC: this pilot's push-to-talk: "key:VK" or "joy:JOYSTICK:BUTTON"; empty = the ATC app's key.</summary>
    public string? AtcMyPtt { get; set; }
    /// <summary>ATC: the virtual microphone's playback side, by name (default Steam Streaming Microphone).</summary>
    public string? AtcVirtualMic { get; set; }
    /// <summary>ATC: hold the ATC app's push-to-talk key while the other pilot talks.</summary>
    public bool AtcPressForOther { get; set; } = true;
    /// <summary>ATC: local port of BeyondATC Bridge's co-pilot link (BeyondATC on another PC).</summary>
    public int AtcBridgePort { get; set; } = 49561;
    /// <summary>CPDLC: the other pilot's aircraft gets BeyondATC's CPDLC messages too.</summary>
    public bool CpdlcShare { get; set; } = true;
    /// <summary>iniBuilds dual jetways: move the other pilot's jetways too.</summary>
    public bool JetwayShare { get; set; } = true;
    /// <summary>A350 EFB: this pilot's seat ("cpt" or "fo"), set on the EFB's preferred seat option; null leaves it alone.</summary>
    public string? Seat { get; set; }

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(Path)) return new Settings();
            var json = File.ReadAllText(Path);
            var settings = JsonSerializer.Deserialize(json, SettingsContext.Default.Settings);
            if (settings is null) return new Settings();
            settings.AtcVolume = Math.Clamp(settings.AtcVolume, 0, 1);
            Log.Information("[Settings] Loaded {Path}", Path);
            return settings;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Settings] Could not read {Path}; using defaults", Path);
            return new Settings();
        }
    }

    /// <summary>Write soon. Several changes in quick succession become one write.</summary>
    public void Save()
    {
        lock (_lock)
        {
            _pending ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            _pending.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Write whatever is pending and stop the timer. For exit.</summary>
    public void Dispose()
    {
        Flush();
        lock (_lock) { _pending?.Dispose(); _pending = null; }
    }

    /// <summary>Write now. For exit, where a pending debounce would be lost.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            _pending?.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                var json = JsonSerializer.Serialize(this, SettingsContext.Default.Settings);
                var temp = Path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, Path, overwrite: true);
            }
            catch (Exception e)
            {
                Log.Warning(e, "[Settings] Could not write {Path}", Path);
            }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Settings))]
internal partial class SettingsContext : JsonSerializerContext;
