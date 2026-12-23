namespace FsCopilot.Simulation;

using System.IO;
using Network;

/// <summary>
/// Each pilot's seat and FS Copilot build, told to the other pilot on joining, on a change and
/// every 15 s. The window warns when both pilots picked the same seat (both sticks, radio panels
/// and cursors would be one side's) or run different builds (fixes on one side only).
/// </summary>
public sealed class CrewCheck : IDisposable
{
    /// <summary>Raised by one for every build handed to the co-pilot.</summary>
    public const int Build = 36;

    private readonly CompositeDisposable _d = new();
    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly string _self;
    private readonly ConcurrentDictionary<string, CrewHello> _others = new();
    private readonly ConcurrentDictionary<string, string> _names = new();

    public string Problem { get; private set; } = "";
    public event Action? Changed;

    public CrewCheck(INetwork net, Settings settings, string selfId)
    {
        _net = net;
        _settings = settings;
        _self = selfId;
        net.RegisterPacket<CrewHello, CrewHello.Codec>();
        _d.Add(net.Stream<CrewHello>().Subscribe(h =>
        {
            if (h.Peer == _self) return;
            var before = _others.TryGetValue(h.Peer, out var old) ? old : null;
            _others[h.Peer] = h;
            if (before is null || before.Build != h.Build)
                Log.Information("[Crew] {Peer}: seat {Seat}, build {Build} (this PC: build {Mine})", h.Peer, h.Seat, h.Build, Build);
            Evaluate();
        }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            var live = peers.Where(p => p.Connected).ToList();
            _names.Clear();
            foreach (var p in live) _names[p.PeerId] = string.IsNullOrWhiteSpace(p.Name) ? p.PeerId : p.Name;
            foreach (var gone in _others.Keys.Where(k => !_names.ContainsKey(k)).ToList()) _others.TryRemove(gone, out _);
            Announce();
            Evaluate();
        }));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(15)).Subscribe(_ => Announce()));
    }

    /// <summary>Call when this pilot's seat changes.</summary>
    public void SeatChanged()
    {
        Announce();
        Evaluate();
    }

    private string MySeat => _settings.Seat == "fo" ? "fo" : "cpt";

    private void Announce()
    {
        try { _net.SendAll(new CrewHello(_self, MySeat, Build)); } catch { }
    }

    private void Evaluate()
    {
        var lines = new List<string>();
        foreach (var (peer, h) in _others)
        {
            var name = _names.GetValueOrDefault(peer, peer);
            if (h.Seat == MySeat)
                lines.Add($"You and {name} are both {(MySeat == "fo" ? "First Officer" : "Captain")}: one of you should switch \"My seat\".");
            if (h.Build < Build)
                lines.Add($"{name} runs an older FS Copilot (build {h.Build}, yours is {Build}): they should install the latest copy.");
            else if (h.Build > Build)
                lines.Add($"{name} runs a newer FS Copilot (build {h.Build}, yours is {Build}): install the latest copy.");
        }
        var problem = string.Join("\n", lines);
        if (problem == Problem) return;
        Problem = problem;
        if (problem.Length > 0) Log.Warning("[Crew] {Problem}", problem.Replace("\n", " | "));
        Changed?.Invoke();
    }

    public void Dispose() => _d.Dispose();
}

public record CrewHello(string Peer, string Seat, int Build)
{
    public class Codec : IPacketCodec<CrewHello>
    {
        public void Encode(CrewHello p, BinaryWriter bw) { bw.Write(p.Peer); bw.Write(p.Seat); bw.Write(p.Build); }
        public CrewHello Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), br.ReadInt32());
    }
}
