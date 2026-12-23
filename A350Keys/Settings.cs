// Settings: every A350Keys feature with its switch and options, kept in A350Keys.ini and used live.
using System.Globalization;

static class Settings
{
    static readonly object Gate = new();
    static string IniPath => Path.Combine(AppContext.BaseDirectory, "A350Keys.ini");

    // Keyboard typing: your real keyboard typed into the FMS, OIS and EFB fields is shared.
    public static bool Typing = true;
    // Dual input: both pilots fly together (stick, pedals, tiller, toe brakes added; priority by holding the red button).
    public static bool Dual = true;
    // Seat: null follows the iniBuilds tablet's preferred seat; "CPT" or "FO" forces it.
    public static string? Seat;
    // Seconds the red sidestick button must be held for priority.
    public static double TakeoverHold = 1.0;
    // Each stick shows its own pilot's hands (otherwise the aircraft draws only the combined input).
    public static bool DrawSticks = true;
    // Spoken callouts: "dual input", "priority left", "priority right".
    public static bool Callouts = true;
    // GSX sharing (not built yet).

    public static event Action? Changed;

    public static void Load()
    {
        var v = Read();
        Typing = Flag(v, "Typing", true);
        Dual = Flag(v, "DualInput", true);
        DrawSticks = Flag(v, "DrawSticks", true);
        Callouts = Flag(v, "Callouts", true);
        if (v.TryGetValue("TakeoverHold", out var h) && double.TryParse(h, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) TakeoverHold = d;
        v.TryGetValue("Seat", out var s);
        switch (s?.Trim().ToUpperInvariant())
        {
            case "CPT": case "C": case "CAPTAIN": Seat = "CPT"; break;
            case "FO": case "F": Seat = "FO"; break;
            case "OFF": case "N": Dual = false; Seat = null; break;     // older setting: Seat=OFF meant no dual input
            default: Seat = null; break;
        }
    }

    public static void Save()
    {
        lock (Gate)
        {
            File.WriteAllLines(IniPath, new[]
            {
                "# A350Keys settings. Change them in the A350Keys window; they are used straight away.",
                $"Typing={On(Typing)}",
                $"DualInput={On(Dual)}",
                $"Seat={Seat ?? "AUTO"}",
                $"TakeoverHold={TakeoverHold.ToString("0.#", CultureInfo.InvariantCulture)}",
                $"DrawSticks={On(DrawSticks)}",
                $"Callouts={On(Callouts)}",
            });
        }
        Changed?.Invoke();
    }

    static string On(bool b) => b ? "ON" : "OFF";
    static bool Flag(Dictionary<string, string> v, string k, bool def) =>
        v.TryGetValue(k, out var s) ? s.Trim().ToUpperInvariant() is "ON" or "1" or "TRUE" or "YES" : def;
    static Dictionary<string, string> Read()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        lock (Gate)
            if (File.Exists(IniPath))
                foreach (var l in File.ReadAllLines(IniPath))
                {
                    var t = l.Trim();
                    if (t.StartsWith('#') || !t.Contains('=')) continue;
                    var p = t.Split('=', 2); d[p[0].Trim()] = p[1].Trim();
                }
        return d;
    }
}
