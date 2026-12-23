namespace FsCopilot.Audio;

using Connection;

/// <summary>
/// A350: what each pilot hears of ATC, as in the aircraft: only through their own side's radio
/// panel (RMP1 captain, RMP2 F/O), with that panel's receive switch and volume for the channel ATC
/// is on, taken as the channel the panel transmits on.
/// <para>
/// The ATC app already plays at the sim's COM volume, which the A350 sets to the louder of the two
/// sides. So the factor here is this side's volume over that one: 1 when this side is the louder,
/// 0 when its receive switch is off. The other side's knobs never change it.
/// </para>
/// </summary>
public sealed class RadioVolume : IDisposable
{
    private const int Channels = 3;   // VHF 1-3: the channels ATC talks on
    private readonly CompositeDisposable _d = new();
    private readonly Settings _settings;
    private readonly double[] _tx = new double[3];                       // per RMP: transmit channel
    private readonly double[,] _vol = new double[3, Channels + 1];       // per RMP and channel: 0-100
    private readonly double[,] _rx = new double[3, Channels + 1];        // per RMP and channel: 0/1
    private bool _a350, _known;
    private float _factor = 1f;
    private string _status = "";

    /// <summary>What this pilot hears, for the window: empty when not in the A350.</summary>
    public string Status => _settings.AtcSideVolume && _a350 && _known ? _status : "";

    /// <summary>This pilot's share of the ATC volume: 0 to 1.</summary>
    public float Factor => _settings.AtcSideVolume && _a350 && _known ? _factor : 1f;

    public event Action? Changed;
    public event Action? StatusChanged;

    public RadioVolume(SimClient sim, Settings settings)
    {
        _settings = settings;
        _d.Add(sim.Aircraft.Subscribe(a => { _a350 = a.Contains("A350", StringComparison.OrdinalIgnoreCase); Update(); StatusChanged?.Invoke(); }));
        for (var rmp = 1; rmp <= 2; rmp++)
        {
            var r = rmp;
            Watch(sim, $"L:INI_RMP{r}_TRANSMIT_CHANNEL", v => _tx[r] = v);
            for (var c = 1; c <= Channels; c++)
            {
                var ch = c;
                Watch(sim, $"L:INI_RMP{r}_{ch}_VOLUME", v => _vol[r, ch] = v);
                Watch(sim, $"L:INI_RMP{r}_{ch}_RECEIVE_SEL", v => _rx[r, ch] = v);
            }
        }
    }

    private void Watch(SimClient sim, string name, Action<double> set) =>
        _d.Add(sim.Stream(name, "Number").Subscribe(v =>
        {
            try { set(Convert.ToDouble(v)); } catch { return; }
            _known = true;
            Update();
        }));

    /// <summary>Call when the seat changes.</summary>
    public void Update()
    {
        float f;
        lock (_d)
        {
            var mine = _settings.Seat == "fo" ? 2 : 1;
            var other = 3 - mine;
            var ch = (int)Math.Round(_tx[mine]);
            if (ch < 1 || ch > Channels) ch = 1;                 // HF, interphone...: ATC is on VHF 1
            double Heard(int rmp) => _rx[rmp, ch] >= 0.5 || (int)Math.Round(_tx[rmp]) == ch ? _vol[rmp, ch] : 0;
            var own = Heard(mine);
            var loudest = Math.Max(own, Heard(other));
            f = loudest > 0 ? (float)Math.Clamp(own / loudest, 0, 1) : 0f;
            var side = mine == 1 ? "captain's" : "first officer's";
            var status = Heard(mine) <= 0
                ? (_rx[mine, ch] < 0.5 && (int)Math.Round(_tx[mine]) != ch
                    ? $"You hear no ATC: VHF{ch} receive is off on your ({side}) radio panel."
                    : $"You hear no ATC: your VHF{ch} knob ({side} radio panel) is at 0.")
                : $"You hear ATC at {own:0}% (your VHF{ch} knob, {side} radio panel).";
            if (status != _status) { _status = status; StatusChanged?.Invoke(); }
        }
        if (Math.Abs(f - _factor) < 0.005f) return;
        _factor = f;
        Log.Information("[Atc] This pilot's radio panel: ATC at {Percent:0}% of the aircraft's volume", f * 100);
        Changed?.Invoke();
    }

    public void Dispose() => _d.Dispose();
}
