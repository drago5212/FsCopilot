namespace FsCopilot.Simulation;

using System.IO;
using System.Text.Json;
using Connection;
using Network;

/// <summary>
/// iniBuilds dual jetways (the "iniB Jetways" tablet app, at iniBuilds airports that have them).
/// The bridge JS reports every jetway's stage and the door it is connected to. When one pilot's
/// jetway connects to a door or goes back, the other pilot's same jetway is sent to the same door
/// or back, directly through the airport's jetway module: nothing opens on that side.
/// A summon toggles a jetway, so it is sent only when that jetway is at rest and not already
/// where it should be.
/// </summary>
public sealed class JetwaySync : IDisposable
{
    private const string BusType = "jw";
    private const int Idle = 0, Connected = 6;
    private static readonly TimeSpan FollowFor = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan OwnMoveQuiet = TimeSpan.FromSeconds(90);

    private sealed class Jw
    {
        public int Stage;
        public int Door = -1;
        public int Rest = Idle;                  // last stage at rest (0 or 6)
        public bool Sent;                        // this move was already told to the other pilot
        public DateTime FollowedAt;              // we moved it for the other pilot
    }

    private sealed record Want(bool Connect, int Door, DateTime Until);

    private readonly SimClient _sim;
    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private readonly Dictionary<int, Jw> _jw = new();
    private readonly Dictionary<int, Want> _want = new();
    private readonly object _lock = new();
    private int _peers;

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";

    public JetwaySync(SimClient sim, INetwork net, Settings settings)
    {
        _sim = sim;
        _net = net;
        _settings = settings;

        net.RegisterPacket<JetwayMove, JetwayMove.Codec>();

        _d.Add(net.Peers.Subscribe(p => _peers = p.Count));
        _d.Add(sim.BusMessages(BusType).Subscribe(OnBridge, e => Log.Error(e, "[Jetways] Bus error")));
        _d.Add(net.Stream<JetwayMove>().Subscribe(OnPeerMove));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(2)).Subscribe(_ => Follow()));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(15)).StartWith(0L)
            .Subscribe(_ => _sim.SendBus(BusType, w => w.WriteString("op", "get"))));
        Say("Waiting for an iniBuilds airport with dual jetways");
    }

    public void Dispose() => _d.Dispose();

    private void Say(string s)
    {
        if (s == LastStatus) return;
        LastStatus = s;
        Status?.Invoke(s);
        Log.Information("[Jetways] {Status}", s);
    }

    // ---- this sim -----------------------------------------------------------------------------

    private void OnBridge(JsonElement msg)
    {
        try
        {
            switch (msg.String("op"))
            {
                case "hello":
                    Log.Information("[Jetways] Bridge hello");
                    break;
                case "log":
                    Log.Information("[Jetways] Bridge: {Message}", msg.String("m"));
                    break;
                case "state":
                    OnState(msg.GetProperty("j"));
                    break;
            }
        }
        catch (Exception e) { Log.Error(e, "[Jetways] Bad bridge message"); }
    }

    private void OnState(JsonElement list)
    {
        var moves = new List<JetwayMove>();
        lock (_lock)
        {
            var first = _jw.Count == 0;
            foreach (var e in list.EnumerateArray())
            {
                var index = e[0].GetInt32();
                var stage = e[1].GetInt32();
                var door = e[2].GetInt32();
                if (!_jw.TryGetValue(index, out var jw)) _jw[index] = jw = new Jw { Stage = stage, Door = door, Rest = stage == Connected ? Connected : Idle };
                var was = jw.Stage;
                jw.Stage = stage;
                if (door >= 0) jw.Door = door;
                if (stage == was && !(stage != jw.Rest && !jw.Sent && jw.Door >= 0)) continue;

                var ours = DateTime.UtcNow - jw.FollowedAt < OwnMoveQuiet;
                if (stage != Idle && stage != Connected)
                {
                    // Moving: away from where it rested.
                    if (jw.Rest == Idle && !jw.Sent && jw.Door >= 0 && !ours) { moves.Add(new JetwayMove(index, true, jw.Door)); jw.Sent = true; }
                    if (jw.Rest == Connected && !jw.Sent && !ours) { moves.Add(new JetwayMove(index, false, jw.Door)); jw.Sent = true; }
                    continue;
                }
                // At rest.
                if (stage != jw.Rest && !jw.Sent && !ours && !first)
                    moves.Add(new JetwayMove(index, stage == Connected, jw.Door));
                jw.Rest = stage;
                jw.Sent = false;
            }
            if (first && _jw.Count > 0) Say($"{_jw.Count} iniBuilds jetway(s) here");
        }

        foreach (var m in moves)
        {
            var what = m.Connect ? $"Jetway {m.Index} to door {m.Door}" : $"Jetway {m.Index} back";
            if (!_settings.JetwayShare) { Say(what + " (sharing is off)"); continue; }
            if (_peers == 0) { Say(what + " (no other pilot connected)"); continue; }
            try { _net.SendAll(m); Say(what + ": sent to the other pilot"); }
            catch (Exception e) { Log.Warning(e, "[Jetways] Send failed"); }
        }
    }

    // ---- the other pilot ----------------------------------------------------------------------

    private void OnPeerMove(JetwayMove m)
    {
        if (!_settings.JetwayShare) return;
        lock (_lock) _want[m.Index] = new Want(m.Connect, m.Door, DateTime.UtcNow + FollowFor);
        Log.Information("[Jetways] Other pilot: jetway {Index} {What}", m.Index, m.Connect ? $"to door {m.Door}" : "back");
        Follow();
    }

    /// <summary>Moves a jetway the other pilot moved, once it is at rest and not already there.</summary>
    private void Follow()
    {
        var summons = new List<(int index, int door, string what)>();
        lock (_lock)
        {
            foreach (var (index, want) in _want.ToList())
            {
                if (DateTime.UtcNow > want.Until)
                {
                    _want.Remove(index);
                    Say($"Jetway {index}: could not follow the other pilot");
                    continue;
                }
                if (!_jw.TryGetValue(index, out var jw)) continue;           // not here (yet)
                if (jw.Stage != Idle && jw.Stage != Connected) continue;     // moving: wait
                if (want.Connect && jw.Stage == Connected || !want.Connect && jw.Stage == Idle)
                {
                    _want.Remove(index);
                    continue;
                }
                if (DateTime.UtcNow - jw.FollowedAt < TimeSpan.FromSeconds(10)) continue;   // just asked
                jw.FollowedAt = DateTime.UtcNow;
                var door = want.Connect ? want.Door : jw.Door >= 0 ? jw.Door : want.Door;
                summons.Add((index, door, want.Connect ? $"Jetway {index} to door {door} (other pilot)" : $"Jetway {index} back (other pilot)"));
            }
        }
        foreach (var (index, door, what) in summons)
        {
            if (!_sim.SendBus(BusType, w => { w.WriteString("op", "summon"); w.WriteNumber("i", index); w.WriteNumber("d", door); })) continue;
            Say(what);
        }
    }
}

/// <summary>A pilot's jetway went to a door (Connect) or back.</summary>
public record JetwayMove(int Index, bool Connect, int Door)
{
    public class Codec : IPacketCodec<JetwayMove>
    {
        public void Encode(JetwayMove p, BinaryWriter bw) { bw.Write(p.Index); bw.Write(p.Connect); bw.Write(p.Door); }
        public JetwayMove Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadBoolean(), br.ReadInt32());
    }
}
