namespace FsCopilot.Simulation;

using System.IO;
using Connection;
using Network;

/// <summary>
/// Which PC's sim the aircraft's position comes from. It used to be always the pilot in control
/// (Take Control); now it is its own thing:
/// <list type="bullet">
/// <item>Take Control moves it too, as before.</item>
/// <item>Automatic (A350, both pilots have it on): it follows the pilot flying, who has sidestick
/// priority or is the only one moving their stick, so whoever hand-flies sees the aircraft answer at
/// once; the other PC shows it 0.4 s later through the bridge's playout buffer.</item>
/// <item>Safety net: it leaves a PC whose sim keeps freezing for one that runs well, whoever flies.</item>
/// </list>
/// Handovers only above 1,000 ft or on the ground below 30 kt, at most every 2 minutes (30 s for the
/// safety net). Only the PC that has the position decides and announces a handover, so both agree.
/// The PC that has it flies the aircraft; every other one is frozen and follows (bridge control).
/// </summary>
public sealed class PositionAuthority : IDisposable
{
    private static readonly TimeSpan HandoverGap = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SafetyGap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ActiveFor = TimeSpan.FromSeconds(2);
    private const double Moved = 0.1;            // stick past 10 % of its travel
    private const double StallSec = 0.4;         // longer than the bridge's buffer: the other PC sees it
    private const double PoorFps = 20;

    private readonly CompositeDisposable _d = new();
    private readonly INetwork _net;
    private readonly SimClient _sim;
    private readonly Settings _settings;
    private readonly string _self;
    private readonly BehaviorSubject<string?> _owner;
    private readonly ConcurrentDictionary<string, PositionHealth> _others = new();
    private readonly ConcurrentDictionary<string, string> _names = new();
    private readonly object _gate = new();
    private int _lastCount;

    // This PC's sim: frames counted from the position the sim reports each frame it changes.
    private readonly Queue<DateTime> _stalls = new();
    private DateTime _lastFrame = DateTime.MinValue;
    private int _frames;
    private double _fps = 60;
    private bool _moving;

    // Flight state and inputs, read from the sim (the pilots' sticks are shared L vars).
    private double _agl, _groundSpeed;
    private int _gsxDeparture, _gsxPush, _simPush = 3;
    private bool _onGround = true, _a350;
    private int _prio;
    private readonly double[] _stick = new double[4];       // cpt pitch, cpt roll, fo pitch, fo roll
    private DateTime _cptActive = DateTime.MinValue, _foActive = DateTime.MinValue;
    private DateTime _lastHandover = DateTime.MinValue;

    public bool IsOwner => _owner.Value == _self;
    public IObservable<bool> Owner => _owner.Select(o => o == _self).DistinctUntilChanged();
    public string Status { get; private set; } = "";
    public event Action? Changed;

    public PositionAuthority(SimClient sim, INetwork net, MasterSwitch master, Settings settings, string selfId)
    {
        _sim = sim;
        _net = net;
        _settings = settings;
        _self = selfId;
        _owner = new BehaviorSubject<string?>(selfId);

        net.RegisterPacket<PositionClaim, PositionClaim.Codec>();
        net.RegisterPacket<PositionHealth, PositionHealth.Codec>();

        // This PC flies the aircraft only while it has the position; otherwise the bridge freezes it
        // and plays the position it receives (this was MasterSwitch's job).
        _d.Add(_owner.Select(o => o == _self).DistinctUntilChanged()
            .Subscribe(own => sim.SetControl(own ? BehaviorControl.Master : BehaviorControl.Slave)));

        // Take Control (and joining, which gives control away) moves the position with it.
        // From one pilot to another, that is Take Control: the position goes with it. From nobody (this PC
        // just joined) it only fills in a position not known yet: the PC that has it says so itself.
        string? lastHolder = selfId;
        _d.Add(master.Holder.DistinctUntilChanged().Subscribe(holder =>
        {
            var before = lastHolder;
            lastHolder = holder;
            if (holder is null) { if (!master.IsMaster) SetOwner(null, "joining"); return; }
            if (before is not null || _owner.Value is null) SetOwner(holder, "pilot in control");
        }));

        _d.Add(net.Stream<PositionClaim>().Subscribe(c => SetOwner(c.Owner, c.Reason)));
        _d.Add(net.Stream<PositionHealth>().Subscribe(h =>
        {
            if (h.Peer == _self) return;
            _others[h.Peer] = h;
            UpdateStatus();
        }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            var live = peers.Where(p => p.Connected).ToList();
            _names.Clear();
            foreach (var p in live) _names[p.PeerId] = string.IsNullOrWhiteSpace(p.Name) ? p.PeerId : p.Name;
            foreach (var gone in _others.Keys.Where(k => !_names.ContainsKey(k)).ToList()) _others.TryRemove(gone, out _);
            // The PC that had the position left: the one with the lowest id left takes it.
            if (_owner.Value is { } o && o != _self && !_names.ContainsKey(o))
            {
                var next = _names.Keys.Append(_self).OrderBy(x => x, StringComparer.Ordinal).First();
                if (next == _self) Claim(_self, "the other PC left");
            }
            // A pilot who joins has to hear who has it.
            if (IsOwner && live.Count > _lastCount) Send(_self, _reason.Length > 0 ? _reason : "pilot in control");
            _lastCount = live.Count;
            UpdateStatus();
        }));

        _d.Add(sim.Aircraft.Subscribe(a => _a350 = A350.A350Helper.Supports(a)));
        // After the Coordinator has registered the position definition.
        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => _d.Add(sim.Stream<Physics>().Subscribe(OnFrame))));
        Watch("A:PLANE ALT ABOVE GROUND", "Feet", v => _agl = v);
        Watch("A:GROUND VELOCITY", "Knots", v => _groundSpeed = v);
        Watch("A:SIM ON GROUND", "Bool", v => _onGround = v >= 0.5);
        // No handover while a tug has the aircraft: it would land under the other PC's tug.
        Watch("L:FSDT_GSX_DEPARTURE_STATE", "Number", v => _gsxDeparture = (int)Math.Round(v));
        Watch("L:FSDT_GSX_PUSHBACK_STATUS", "Number", v => _gsxPush = (int)Math.Round(v));
        Watch("A:PUSHBACK STATE", "Enum", v => _simPush = (int)Math.Round(v));
        Watch("L:A350K_PRIO", "Number", v => _prio = (int)Math.Round(v));
        string[] sticks = ["L:A350K_CPT_PITCH", "L:A350K_CPT_ROLL", "L:A350K_FO_PITCH", "L:A350K_FO_ROLL"];
        for (var i = 0; i < 4; i++)
        {
            var k = i;
            Watch(sticks[k], "Number", v =>
            {
                _stick[k] = v;
                if (Math.Abs(v) > Moved) { if (k < 2) _cptActive = DateTime.UtcNow; else _foActive = DateTime.UtcNow; }
            });
        }

        _d.Add(Observable.Interval(TimeSpan.FromSeconds(1)).Subscribe(_ => Tick()));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(2)).Subscribe(_ => Announce()));
    }

    private void Watch(string name, string units, Action<double> set) =>
        _d.Add(_sim.Stream(name, units).Subscribe(v => { try { set(Convert.ToDouble(v)); } catch { } }));

    private void OnFrame(Physics p)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            _moving = !_onGround || _groundSpeed > 3;
            if (_lastFrame != DateTime.MinValue && _moving && (now - _lastFrame).TotalSeconds > StallSec)
            {
                _stalls.Enqueue(now);
                Log.Information("[Position] This sim froze for {Ms:0} ms", (now - _lastFrame).TotalMilliseconds);
            }
            _lastFrame = now;
            _frames++;
        }
    }

    private string MySeat => _settings.Seat == "fo" ? "fo" : "cpt";

    /// <summary>Freezes in the last 30 s, and the frame rate over the last second.</summary>
    private (double Fps, int Stalls) Health()
    {
        lock (_gate)
        {
            while (_stalls.Count > 0 && DateTime.UtcNow - _stalls.Peek() > TimeSpan.FromSeconds(30)) _stalls.Dequeue();
            return (_fps, _stalls.Count);
        }
    }

    private static bool Poor(double fps, int stalls, bool moving) => moving && (stalls >= 2 || fps < PoorFps);

    private void Tick()
    {
        lock (_gate)
        {
            // A sim that is not moving reports no frames: its rate is not known then, so not judged.
            _fps = _moving ? _frames : _fps;
            _frames = 0;
        }
        if (!IsOwner || _names.IsEmpty) { UpdateStatus(); return; }
        if (!_settings.PositionAuto || _others.Values.Any(o => !o.Auto) || !_a350) { UpdateStatus(); return; }

        var now = DateTime.UtcNow;
        var pushing = _gsxDeparture is 4 or 5 || _gsxPush > 0 || _simPush is >= 0 and < 3;
        var safe = _agl >= 1000 && !_onGround || _onGround && _groundSpeed < 30 && !pushing;
        var (fps, stalls) = Health();
        var meMoving = _moving;
        var mePoor = Poor(fps, stalls, meMoving);

        // Safety net first: this sim keeps freezing and another runs well.
        if (mePoor && safe && now - _lastHandover >= SafetyGap)
        {
            var good = _others.Values.FirstOrDefault(o => !Poor(o.Fps, o.Stalls, meMoving));
            if (good is not null)
            {
                Claim(good.Peer, $"this sim is struggling ({fps:0} fps, {stalls} freezes in 30 s)");
                return;
            }
        }

        // The pilot flying: priority, or the only stick moved lately.
        string? side = _prio switch { 1 => "cpt", 2 => "fo", _ => null };
        if (side is null)
        {
            var cpt = now - _cptActive < ActiveFor;
            var fo = now - _foActive < ActiveFor;
            side = cpt && !fo ? "cpt" : fo && !cpt ? "fo" : null;
        }
        if (side is null || side == MySeat) { UpdateStatus(); return; }
        var flyer = _others.Values.FirstOrDefault(o => o.Seat == side);
        if (flyer is null || Poor(flyer.Fps, flyer.Stalls, meMoving)) { UpdateStatus(); return; }
        if (!safe || now - _lastHandover < HandoverGap) { UpdateStatus(); return; }
        Claim(flyer.Peer, "pilot flying");
    }

    private void Claim(string owner, string reason)
    {
        Send(owner, reason);
        SetOwner(owner, reason);
    }

    private void Send(string owner, string reason)
    {
        try { _net.SendAll(new PositionClaim(owner, reason)); } catch { }
    }

    private void SetOwner(string? owner, string reason)
    {
        if (_owner.Value == owner) return;
        _lastHandover = DateTime.UtcNow;
        Log.Information("[Position] The aircraft's position now comes from {Who} ({Reason})",
            owner is null ? "nobody yet" : owner == _self ? "this PC" : owner, reason);
        _owner.OnNext(owner);
        UpdateStatus(reason);
    }

    private void Announce()
    {
        var (fps, stalls) = Health();
        try { _net.SendAll(new PositionHealth(_self, MySeat, fps, stalls, _settings.PositionAuto)); } catch { }
    }

    private string _reason = "";

    private void UpdateStatus(string? reason = null)
    {
        if (reason is not null) _reason = reason;
        string text;
        if (_names.IsEmpty) text = "";
        else
        {
            var who = _owner.Value is null ? "not known yet"
                : _owner.Value == _self ? "your sim" : $"{_names.GetValueOrDefault(_owner.Value, _owner.Value)}'s sim";
            text = $"Aircraft position: from {who}" + (_reason.Length > 0 && _owner.Value is not null ? $" ({_reason})." : ".");
            if (!_settings.PositionAuto || _others.Values.Any(o => !o.Auto))
                text += " Automatic handover is off.";
        }
        if (text == Status) return;
        Status = text;
        Changed?.Invoke();
    }

    /// <summary>The window's switch changed.</summary>
    public void AutoChanged()
    {
        Announce();
        UpdateStatus();
    }

    public void Dispose() => _d.Dispose();
}

public record PositionClaim(string Owner, string Reason)
{
    public class Codec : IPacketCodec<PositionClaim>
    {
        public void Encode(PositionClaim p, BinaryWriter bw) { bw.Write(p.Owner); bw.Write(p.Reason); }
        public PositionClaim Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
    }
}

public record PositionHealth(string Peer, string Seat, double Fps, int Stalls, bool Auto)
{
    public class Codec : IPacketCodec<PositionHealth>
    {
        public void Encode(PositionHealth p, BinaryWriter bw)
        {
            bw.Write(p.Peer); bw.Write(p.Seat); bw.Write(p.Fps); bw.Write(p.Stalls); bw.Write(p.Auto);
        }
        public PositionHealth Decode(BinaryReader br) =>
            new(br.ReadString(), br.ReadString(), br.ReadDouble(), br.ReadInt32(), br.ReadBoolean());
    }
}
