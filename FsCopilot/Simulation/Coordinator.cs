namespace FsCopilot.Simulation;

using System.Globalization;
using System.Security.Cryptography;
using Connection;
using Network;

public class Coordinator : IDisposable
{
    // After this long without the peer, sync ends and held history is dropped.
    private static readonly TimeSpan DegradedTimeout = TimeSpan.FromMinutes(5);

    // 2000 events stay under a megabyte. The cap also bounds history held for an acker
    // that never returns.
    private const int HistoryCap = 2000;
    private static readonly TimeSpan AckInterval = TimeSpan.FromSeconds(3);

    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly SimClient _sim;
    private readonly PanelServer _panels;
    private readonly CompositeDisposable _d = new();
    private CompositeDisposable _cSubs = new();
    private readonly string _clientName;
    private readonly ScreenSync _screens;
    private HashSet<string> _ignore = [];
    private volatile PointerFilter _pointer = PointerFilter.Empty;

    private readonly ulong _sessionId;
    private int _pointerSeq;
    private readonly object _stateLock = new();
    private readonly List<PointerEvent> _history = [];        // our unacked events, Seq ascending
    private readonly Dictionary<ulong, uint> _acks = new();   // acker session -> last Seq of ours it has
    private readonly Dictionary<ulong, uint> _lastSeq = new(); // sender session -> last Seq applied
    private readonly Dictionary<ulong, uint> _acked = new();   // sender session -> last Seq we acked
    private bool _hadPeer;
    // Set by PeerLeft, cleared by any tick with a live link, so a third peer leaving
    // does not turn the next real outage into an end of sync.
    private bool _peerLeft;
    private Link _link = Link.None;
    private volatile string _syncState = SyncState.None;
    private IDisposable? _degradedTimer;

    // Current local value of every state-like profile variable, for the load-in snapshot (ragerin).
    private readonly ConcurrentDictionary<string, StateLink> _states = new();
    private readonly EnvironmentSync _env;

    /// <summary>Names of the variables the loaded profile syncs (used to avoid double-syncing them elsewhere).</summary>
    public ICollection<string> ProfileVariables => _states.Keys;

    private readonly PositionAuthority _position;
    // A GSX (or sim) pushback is running: the parking brake then goes one way only, from the PC
    // whose sim moves the aircraft, so two tugs' brake requests can't fight each other.
    private volatile bool _pushActive;
    private int _gsxDeparture, _gsxPush, _simPush = 3;
    private static bool IsParkingBrake(string name) =>
        name.Contains("PARK_BRK", StringComparison.OrdinalIgnoreCase) || name.Contains("BRAKE PARKING", StringComparison.OrdinalIgnoreCase);

    public Coordinator(SimClient sim, INetwork net, MasterSwitch masterSwitch, PanelServer panels, EnvironmentSync env, PositionAuthority position, Settings settings)
    {
        _position = position;
        void Push(string name, string units, Action<int> set) =>
            _d.Add(sim.Stream(name, units).Subscribe(v =>
            {
                try { set((int)Math.Round(Convert.ToDouble(v))); } catch { return; }
                var now = _gsxDeparture is 4 or 5 || _gsxPush > 0 || _simPush is >= 0 and < 3;
                if (now == _pushActive) return;
                _pushActive = now;
                Log.Information("[Coordinator] Pushback {State}: parking brake {Way}", now ? "running" : "over",
                    now ? "follows the PC that has the position" : "shared both ways again");
            }));
        Push("L:FSDT_GSX_DEPARTURE_STATE", "Number", v => _gsxDeparture = v);
        Push("L:FSDT_GSX_PUSHBACK_STATUS", "Number", v => _gsxPush = v);
        Push("A:PUSHBACK STATE", "Enum", v => _simPush = v);
        _env = env;
        _net = net;
        _masterSwitch = masterSwitch;
        _sim = sim;
        _clientName = ConnectionConfig.Load().Username;
        _panels = panels;
        var sw = Stopwatch.StartNew();

        Span<byte> sessionBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(sessionBytes);
        var sessionId = BitConverter.ToUInt64(sessionBytes);
        _sessionId = sessionId;

        net.RegisterPacket<Update, Update.Codec>();
        net.RegisterPacket<Interact, InteractCodec>();
        net.RegisterPacket<SnapshotRequest, SnapshotRequest.Codec>();
        net.RegisterPacket<Snapshot, Snapshot.Codec>();

        _sim.Register<Physics>();
        _sim.Register<Surfaces>();
        _net.RegisterPacket<Physics, Physics.Codec>();
        _net.RegisterPacket<Surfaces, Surfaces.Codec>();
        _net.RegisterPacket<PointerEvent, PointerEvent.Codec>();
        _net.RegisterPacket<PointerAck, PointerAck.Codec>();
        _net.RegisterPacket<StateCheck, StateCheck.Codec>();
        _net.RegisterPacket<CheckTake, CheckTake.Codec>();
        _net.RegisterPacket<EfbPage, EfbPage.Codec>();
        _net.RegisterPacket<EfbFailure, EfbFailure.Codec>();
        // Flight controls: a lane of their own (see FlightControlsLink).
        _d.Add(new FlightControlsLink(sim, net, settings, masterSwitch.SelfId));

        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Physics physics) =>
        {
            physics.SessionId = sessionId;
            physics.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        WatchDualInput();
        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Surfaces surfaces) =>
        {
            surfaces.SessionId = sessionId;
            surfaces.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        // Screens whose cursor and input are shared. ScreenSync resolves Definitions/screens.yaml
        // against the displays reported by the bridge (display order is derived from creation time,
        // panel names are not stable) and pushes the result back to the bridge.
        _screens = new ScreenSync(sim);
        _d.Add(_screens);

        _d.Add(_sim.Interactions
            .Where(i => !Listed(_ignore, i.Instrument))
            // Pointer-synced instruments are left out, or one press would actuate twice.
            .Where(i => !Listed(_pointer.Instruments, i.Instrument))
            // Pointer moves are only shared for the configured screens and sampled to 20 fps, so a
            // moving mouse cannot flood the link. Clicks of those screens are shared only when the
            // configuration asks for it (by default the simulator generates them), other events keep
            // their original behavior.
            .Where(_screens.Forward)
            .Do(i => { if (i.Event != "mousemove") Clicked(); })
            .GroupBy(i => i.Instrument)
            .SelectMany(group => group
                .Where(i => i.Event != "mousemove")
                .Merge(group
                    .Where(i => i.Event == "mousemove")
                    .Sample(TimeSpan.FromMilliseconds(50))))
            .Subscribe(interact => _net.SendAll(_screens.ToPeer(interact) with { From = _clientName }, unreliable: interact.Event == "mousemove")));
        _d.Add(_net.Stream<Interact>()
            .Where(i => !Listed(_ignore, i.Instrument) && !Listed(_pointer.Instruments, i.Instrument))
            .Do(i => { if (i.Event != "mousemove") Clicked(); })
            .Subscribe(update =>
            {
                var local = _screens.FromPeer(update);
                if (local is null)
                {
                    // The peer pointed at a display this machine does not have (different add-ons or
                    // aircraft): better to do nothing than to click on the wrong display.
                    Log.Debug("[Coordinator] Ignoring {Event} for unknown display {Instrument}", update.Event, update.Instrument);
                    return;
                }

                _sim.Set(local);
            }));

        // Test only (started with FSC_LOOPBACK=1, never otherwise): this PC plays the other pilot
        // for itself. A tablet or OIS press comes back 1.5 s later, moved aside as if aimed a little
        // off, and the MFD cursor is drawn again beside the real one as the other pilot's. MFD
        // presses are not sent back: by then the page may have changed under them.
        if (Environment.GetEnvironmentVariable("FSC_LOOPBACK") == "1")
        {
            // FSC_LOOPBACK_FAILURE=id (as JSON): that failure arrives from the "other pilot" after a minute and is reset 20 s later.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_FAILURE") is { Length: > 0 } testFailure)
            {
                _d.Add(Observable.Timer(TimeSpan.FromSeconds(60)).Subscribe(_ => panels.SendFailure(testFailure, true, false)));
                _d.Add(Observable.Timer(TimeSpan.FromSeconds(80)).Subscribe(_ => panels.SendFailure(testFailure, false, false)));
            }
            var shift = double.TryParse(Environment.GetEnvironmentVariable("FSC_LOOPBACK_SHIFT"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sh) ? sh : 0.03;
            Log.Warning("[Loopback] Test mode: tablet and OIS presses come back moved by {Shift}, MFD cursor mirrored", shift);
            var lose = int.TryParse(Environment.GetEnvironmentVariable("FSC_LOOPBACK_LOSE"), out var every) ? every : 0;
            var clicks = 0;
            _d.Add(panels.Events
                // Drags too on the cockpit displays (FSC_LOOPBACK_DU_TO), where they come back unmoved.
                .Where(e => (e.Kind == PointerKind.Press || e.Kind == PointerKind.Drag && e.Key.StartsWith("DU_A3", StringComparison.Ordinal) &&
                            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO"))) && e.Button < 240 && (e.Key.StartsWith("iniEfbA350", StringComparison.Ordinal) ||
                            Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU") == "1" && e.Key.StartsWith("DU_A3", StringComparison.Ordinal)))
                .Delay(TimeSpan.FromMilliseconds(1500))
                .Subscribe(e =>
                {
                    // FSC_LOOPBACK_DU_TO=DU_A350_n: a cockpit screen click comes back on that other screen.
                    var to = Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO");
                    var by = shift;
                    if (!string.IsNullOrEmpty(to) && e.Key.StartsWith("DU_A3", StringComparison.Ordinal))
                    {
                        // FSC_LOOPBACK_LOSE=n: every n-th click is lost, so that the page follow has to put it right.
                        if (lose > 0 && ++clicks % lose == 0)
                        {
                            Log.Warning("[Loopback] Click {N} lost on purpose", clicks);
                            return;
                        }
                        // Another screen: the same place, and the page the click was made on is that screen's.
                        by = 0;
                        var extra = e.Extra;
                        if (e.Key == "DU_A380_4" && to == "DU_A380_5") extra = extra.Replace("m1:", "m2:");
                        e = e with { Key = to, Extra = extra };
                    }
                    var moved = e with
                    {
                        DownX = (float)Math.Clamp(e.DownX + by, 0, 1),
                        UpX = (float)Math.Clamp(e.UpX + by, 0, 1),
                        GapMs = 0
                    };
                    Log.Information("[Loopback] {Key}: " + (e.Kind == PointerKind.Drag ? "drag" : "press") + " at {X:0.000},{Y:0.000} comes back at {MX:0.000} for {Extra}",
                        e.Key, e.DownX, e.DownY, moved.DownX, e.Extra);
                    panels.Send(moved);
                }));
            // The captain's MFD page arrives as the "other pilot's" page of the F/O's MFD, through the normal follow.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_DU_TO") == "DU_A380_5")
                _d.Add(_sim.Stream("L:INI_FMC_PAGE1", "Number").Skip(1).Delay(TimeSpan.FromMilliseconds(1500)).Subscribe(page =>
                {
                    if (!_states.TryGetValue("L:INI_FMC_PAGE2", out var link) || !link.Def.Follow) return;
                    link.LastPeer = DateTime.UtcNow;
                    link.Pending = page;
                    ApplyFollow(link);
                }));
            var hover = _sim.Interactions
                .Where(i => i.Event == "mousemove" && i.X is not null && i.Y is not null && i.From is null &&
                            i.Instrument.Split(':').Length >= 3);
            // FSC_LOOPBACK_SCREEN_TO=DU#8: the mirrored pointer moves on that screen, the one the clicks come back on.
            if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_SCREEN_TO") is { Length: > 0 } screenTo)
                _d.Add(hover.Sample(TimeSpan.FromMilliseconds(50)).Subscribe(i =>
                {
                    if (_screens.FromPeer(i with { Instrument = screenTo }) is { } other)
                        _sim.Set(other with { From = "Test pilot" });
                }));
            else if (Environment.GetEnvironmentVariable("FSC_LOOPBACK_DRIVE") == "1")
            {
                // FSC_LOOPBACK_DRIVE=1: the test pilot's pointer moves on its own, in a circle on the right
                // half of the first screen this PC's mouse passes over, whatever this PC's mouse does next.
                Interact? at = null;
                _d.Add(hover.Take(1).Subscribe(i =>
                {
                    at = i;
                    Log.Warning("[Loopback] Test pilot's pointer circles on {Screen}", i.Instrument);
                }));
                var start = DateTime.UtcNow;
                _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(50)).Subscribe(_ =>
                {
                    if (at is null) return;
                    var t = (DateTime.UtcNow - start).TotalSeconds * 2 * Math.PI / 6;
                    _sim.Set(at with { X = 0.75 + 0.12 * Math.Cos(t), Y = 0.5 + 0.25 * Math.Sin(t), From = "Test pilot" });
                }));
            }
            else
                _d.Add(hover
                    .Sample(TimeSpan.FromMilliseconds(50))
                    .Subscribe(i => _sim.Set(i with { X = Math.Clamp(i.X!.Value + 0.06, 0, 1), From = "Test pilot" })));
        }

        // Not gated on master, like Interact. Presses and drags share one stream, so
        // they arrive in capture order. Filtered on receive too, because a panel connects
        // before it learns its mode.
        _d.Add(panels.Events
            .Where(e => _pointer.Contains(e.Key))
            .Do(_ => Clicked())
            .Subscribe(e => SendPointer(e with { Session = _sessionId, Seq = NextSeq() })));
        _d.Add(_net.Stream<PointerEvent>()
            .Where(e => Fresh(e.Session, e.Seq))
            .Where(e => _pointer.Contains(e.Key))
            .Do(_ => Clicked())
            .Subscribe(panels.Send));
        _d.Add(_net.Stream<PointerAck>().Subscribe(OnAck));

        // Tablet pages: each tablet's page goes to the other PC, whose tablet follows if a click was lost.
        _d.Add(panels.Pages
            .Where(p => _pointer.Contains(p.Key) && _link == Link.Live)
            .Subscribe(p =>
            {
                try { _net.SendAll(new EfbPage(p.Key, p.Page, p.Beat)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send tablet page"); }
            }));
        _d.Add(_net.Stream<EfbPage>()
            .Where(p => _pointer.Contains(p.Key))
            .Subscribe(p => panels.SendPage(p.Key, p.Page, p.Beat)));
        // A350 failures: started or reset on either PC, made on the other too.
        _d.Add(panels.Failures
            .Where(_ => _link == Link.Live)
            .Subscribe(f =>
            {
                try { _net.SendAll(new EfbFailure(f.Ids, f.Fail, f.List)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send failure"); }
            }));
        _d.Add(_net.Stream<EfbFailure>().Subscribe(f =>
        {
            if (!f.List) Log.Information("[Coordinator] Failure {Id} {What} by the other pilot", f.Ids, f.Fail ? "started" : "reset");
            panels.SendFailure(f.Ids, f.Fail, f.List);
        }));
        _d.Add(Observable.Interval(AckInterval).Subscribe(_ => SendAcks()));

        // live: a peer is connected. connecting: a join or handshake is in flight.
        // A dropped live link becomes degraded until the peer returns or the timeout ends it.
        _d.Add(Observable.CombineLatest(net.Peers, net.Connecting,
                (peers, joining) => peers.Any(p => p.Connected) ? Link.Live
                    : joining || peers.Count > 0 ? Link.Connecting
                    : Link.None)
            .Subscribe(OnLink));
        _d.Add(net.PeerLeft.Subscribe(_ => { lock (_stateLock) _peerLeft = true; }));
        _d.Add(masterSwitch.Master
            .DistinctUntilChanged()
            .Subscribe(_ => { lock (_stateLock) _panels.SetSync(_syncState, _masterSwitch.IsMaster); }));

        // Load-in: the joiner (not in control) asks; the pilot in control sends every profile state it knows.
        _d.Add(env.SessionReady
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(_ =>
            {
                try { _net.SendAll(new SnapshotRequest(0)); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Failed to request snapshot"); }
            }));
        _d.Add(_net.Stream<SnapshotRequest>()
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(_ => SendSnapshot()));
        _d.Add(_net.Stream<Snapshot>()
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(ApplySnapshot));

        // Every 30 s the pilot in control sends what it has; the other PC repairs what stayed different.
        _d.Add(Observable.Interval(CheckInterval)
            .Where(_ => _masterSwitch.IsMaster && _link == Link.Live)
            .Subscribe(_ => SendCheck()));
        _d.Add(_net.Stream<StateCheck>()
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(ApplyCheck));
        // The other pilot changed it last: the pilot in control's aircraft takes their value.
        _d.Add(_net.Stream<CheckTake>()
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(ApplyTake));
    }

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepairGap = TimeSpan.FromSeconds(20);
    // A value someone touched this recently is left alone: it may still be on its way.
    private static readonly TimeSpan CheckQuiet = TimeSpan.FromSeconds(10);

    private void SendCheck()
    {
        var now = DateTime.UtcNow;
        var list = _states
            .Where(kv => Checkable(kv.Value.Def))
            .Select(kv => (Name: kv.Key, Value: kv.Value.Current(), Own: kv.Value.OwnAt))
            .Where(x => x.Value != null)
            .ToArray();
        if (list.Length == 0) return;
        var items = list.Select(x => new Update(x.Name, x.Value!)).ToArray();
        // How long ago the pilot in control changed each one itself (-1: not this session). Ages, not
        // times: the two PCs' clocks need not agree.
        var ages = list.Select(x => x.Own == DateTime.MinValue ? -1 : (int)Math.Min(int.MaxValue, (now - x.Own).TotalSeconds)).ToArray();
        try { _net.SendAll(new StateCheck(items, ages), Delivery.Bulk); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send state check"); }
    }

    // Presses are never repaired (that would press again), nor the stick values that stream all the time.
    // A conditional set that writes a value whichever way it goes (a guard: 0 or 1 to its _Set) is a value.
    private static bool Checkable(Definition def) =>
        (def.Repair || !def.Conditional || SetsValue(def)) && !def.Get.StartsWith("L:A350K_", StringComparison.OrdinalIgnoreCase);

    private static bool SetsValue(Definition def)
    {
        var set = def.SetText ?? "";
        return set.Contains('?') && !set.Contains("''") && !set.Contains("\"\"") &&
               !set.Contains("_Push", StringComparison.Ordinal) && !set.Contains("_Release", StringComparison.Ordinal) &&
               !set.Contains("_Inc", StringComparison.Ordinal) && !set.Contains("_Dec", StringComparison.Ordinal) &&
               !set.Contains("_Toggle", StringComparison.OrdinalIgnoreCase);
    }

    // A change within this long after the other pilot's value was applied is that value arriving.
    private static readonly TimeSpan OwnAfterPeer = TimeSpan.FromSeconds(3);

    /// <summary>
    /// A value is repaired only when it differed at two checks in a row, with the same value from the pilot in
    /// control both times, and nobody touched it for 10 s. If this pilot changed it last, the change is what
    /// got lost: it is sent again instead of being undone.
    /// </summary>
    private void ApplyCheck(StateCheck check)
    {
        var now = DateTime.UtcNow;
        int pulled = 0, pushed = 0;
        var names = new List<string>();
        var master = check.Items.GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.Last().Value);
        // When the pilot in control last changed each one itself (older builds send no ages).
        var masterOwn = new Dictionary<string, DateTime>();
        if (check.Ages is { } ages && ages.Length == check.Items.Length)
            for (var i = 0; i < ages.Length; i++)
                masterOwn[check.Items[i].Name] = ages[i] < 0 ? DateTime.MinValue : now - TimeSpan.FromSeconds(ages[i]);
        var stuck = new List<string>();
        foreach (var item in check.Items)
        {
            if (!_states.TryGetValue(item.Name, out var link) || !Checkable(link.Def)) continue;
            if (!WhenHolds(link.Def, master)) { link.CheckPeer = null; Matched(link, now); continue; }
            var current = link.Current();
            if (current == null || SameValue(current, item.Value)) { link.CheckPeer = null; Matched(link, now); continue; }

            // Still different a while after the first difference: whatever the repair does, it does
            // not take. Logged once (and once more when it matches again), to find what keeps drifting.
            link.DiffSince ??= now;
            if (!link.DiffLogged && now - link.DiffSince.Value >= StuckAfter)
            {
                link.DiffLogged = true;
                if (stuck.Count < 20) stuck.Add($"{item.Name} here {Show(current)}, pilot in control {Show(item.Value)}");
            }

            var seenBefore = link.CheckPeer != null && SameValue(link.CheckPeer, item.Value);
            link.CheckPeer = item.Value;
            if (!seenBefore) continue;
            if (now - link.LastLocal < CheckQuiet || now - link.LastPeer < (link.Def.Repair ? RepairGap : CheckQuiet)) continue;
            link.CheckPeer = null;

            try
            {
                if (masterOwn.TryGetValue(item.Name, out var theirs))
                {
                    // Whoever changed this one last is right, on either side.
                    if (link.Def.Shared && link.Def.Fix.Length == 0 && !link.Def.Pic && link.OwnAt > theirs)
                    {
                        _net.SendAll(new CheckTake(new Update(item.Name, current)));
                        link.LastLocal = now;
                        Log.Information("[Coordinator] Check: {Name} here {Here} (changed {Mine} s ago), pilot in control {There} ({Theirs}): sent to them",
                            item.Name, Show(current), (int)(now - link.OwnAt).TotalSeconds, Show(item.Value),
                            theirs == DateTime.MinValue ? "never changed" : $"changed {(int)(now - theirs).TotalSeconds} s ago");
                        pushed++;
                    }
                    else
                    {
                        Repair(link, item.Value, current, master);
                        link.LastPeer = now;
                        pulled++;
                    }
                }
                else if (link.Def.Shared && !link.Def.Repair && link.LastLocal > link.LastPeer)
                {
                    _net.SendAll(new Update(item.Name, current));
                    link.LastLocal = now;
                    pushed++;
                }
                else
                {
                    Repair(link, item.Value, current, master);
                    link.LastPeer = now;
                    pulled++;
                }
                if (names.Count < 8) names.Add(item.Name);
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error repairing {Name}", item.Name); }
        }

        if (stuck.Count > 0)
            Log.Warning("[Coordinator] Still different after {Seconds} s, not fixed by the check: {Items}",
                (int)StuckAfter.TotalSeconds, string.Join("; ", stuck));

        if (pulled + pushed == 0) return;
        Log.Information("[Coordinator] State check: {Pulled} value(s) taken from the pilot in control, {Pushed} sent again from here: {Names}",
            pulled, pushed, string.Join(", ", names));
        _env.Write(EnvironmentSync.SyncLevel.Info, $"Fixed {pulled + pushed} cockpit setting(s) that were out of sync");
    }

    private static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(90);

    /// <summary>The pilot in control: the other pilot changed this one after it did, so theirs is taken.</summary>
    private void ApplyTake(CheckTake take)
    {
        var item = take.Item;
        if (!_states.TryGetValue(item.Name, out var link) || !Checkable(link.Def) || !link.Def.Shared || link.Def.Pic) return;
        var now = DateTime.UtcNow;
        // Touched here meanwhile: the next check decides again.
        if (now - link.OwnAt < CheckQuiet || now - link.LastLocal < CheckQuiet) return;
        if (link.Def.Repair && now - link.LastPeer < RepairGap) return;
        var current = link.Current();
        if (current != null && SameValue(current, item.Value)) return;
        try
        {
            Log.Information("[Coordinator] Check: {Name} here {Here}, the other pilot changed it last to {There}: taken",
                item.Name, Show(current ?? "?"), Show(item.Value));
            Repair(link, item.Value, current);
            link.LastPeer = now;
            _env.Write(EnvironmentSync.SyncLevel.Info, "Took a cockpit setting the other pilot changed last");
        }
        catch (Exception e) { Log.Error(e, "[Coordinator] Error taking {Name}", item.Name); }
    }

    private static void Matched(StateLink link, DateTime now)
    {
        if (link.DiffLogged && link.DiffSince is { } since)
            Log.Information("[Coordinator] {Name} matches the pilot in control again after {Seconds} s",
                link.Def.Get, (int)(now - since).TotalSeconds);
        link.DiffSince = null;
        link.DiffLogged = false;
    }

    private static string Show(object value) => value switch
    {
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        float f => f.ToString("0.###", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "?"
    };

    /// <summary>A repair with when: "NAME = VALUE" runs only while the pilot in control has that value.</summary>
    private static bool WhenHolds(Definition def, IReadOnlyDictionary<string, object> master)
    {
        if (string.IsNullOrWhiteSpace(def.When)) return true;
        var parts = def.When.Split('=', 2);
        if (parts.Length != 2) return true;
        var name = parts[0].Trim();
        var i = name.IndexOf(',');
        if (i >= 0) name = name[..i].Trim();
        if (!master.TryGetValue(name, out var value)) return false;
        return double.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var want)
               && SameValue(value, want);
    }

    /// <summary>Applies the other pilot's value; a knob moved by presses is pressed until it matches.</summary>
    private void Repair(StateLink link, object want, object? current, IReadOnlyDictionary<string, object>? master = null)
    {
        // A result: never written. Its inputs are applied again from the pilot in control (at the check;
        // at load-in the snapshot brings the inputs themselves).
        if (link.Def.Fix.Length > 0)
        {
            if (master == null) return;
            var sent = new List<string>();
            foreach (var name in link.Def.Fix)
            {
                if (!_states.TryGetValue(name, out var input) || !master.TryGetValue(name, out var value)) continue;
                Keep(input);
                input.Def.ApplyTo(_sim, value, input.Current() ?? value, fromPeer: true);
                input.LastPeer = DateTime.UtcNow;
                sent.Add($"{name} {Show(value)}");
            }
            Log.Information("[Coordinator] {Name} here {Here}, pilot in control {There}: applied again {Inputs}",
                link.Def.Get, Show(current ?? "?"), Show(want), sent.Count > 0 ? string.Join(", ", sent) : "nothing (inputs not shared)");
            return;
        }
        Keep(link);
        var steps = link.Def.Steps;
        if (!link.Def.Repair || steps <= 0 || current == null)
        {
            link.Def.ApplyTo(_sim, want, current ?? want, fromPeer: true);
            return;
        }
        double target, now;
        try { target = Convert.ToDouble(want); now = Convert.ToDouble(current); }
        catch { return; }
        var presses = (int)Math.Min(40, Math.Round(Math.Abs(target - now) / steps));
        if (presses <= 0) return;
        Log.Information("[Coordinator] {Name}: {Presses} press(es) from {From} to {To}", link.Def.Get, presses, now, target);
        Press(presses);

        void Press(int left)
        {
            var at = link.Value;
            if (at == null || left <= 0 || SameValue(at, want)) return;
            double v;
            try { v = Convert.ToDouble(at); } catch { return; }
            if (Math.Abs(v - target) < steps / 2) return;
            try { link.Def.ApplyTo(_sim, want, at, fromPeer: true); }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error pressing {Name}", link.Def.Get); return; }
            link.LastPeer = DateTime.UtcNow;
            Observable.Timer(TimeSpan.FromMilliseconds(1000)).Subscribe(_ => Press(left - 1));
        }
    }

    private void SendSnapshot()
    {
        var items = _states
            .Select(kv => (Name: kv.Key, Value: kv.Value.Current()))
            .Where(x => x.Value != null)
            .Select(x => new Update(x.Name, x.Value!))
            .ToArray();
        if (items.Length == 0) return;
        Log.Information("[Coordinator] Sending snapshot of {Count} profile states", items.Length);
        try { _net.SendAll(new Snapshot(items)); }
        catch (Exception e) { Log.Error(e, "[Coordinator] Failed to send snapshot"); }
    }

    private void ApplySnapshot(Snapshot snapshot)
    {
        var applied = 0;
        var master = snapshot.Items.GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.Last().Value);
        foreach (var update in snapshot.Items)
        {
            if (!_states.TryGetValue(update.Name, out var link)) continue;
            if (!WhenHolds(link.Def, master)) continue;
            var current = link.Current();
            if (current != null && SameValue(current, update.Value)) continue;
            // A repair press is a toggle: never twice in a row while the first may still be engaging.
            if (link.Def.Repair && (current == null || DateTime.UtcNow - link.LastPeer < RepairGap)) continue;
            try
            {
                Repair(link, update.Value, current!);
                if (link.Def.Repair)
                {
                    link.LastPeer = DateTime.UtcNow;
                    Log.Information("[Coordinator] Snapshot: {Name} was {Current}, the pilot in control has {Value}: pressed once", update.Name, current, update.Value);
                }
                applied++;
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error applying snapshot value {Name}", update.Name); }
        }
        Log.Information("[Coordinator] Snapshot: {Applied} of {Count} profile states differed and were applied",
            applied, snapshot.Items.Length);
        if (applied > 0)
            _env.Write(EnvironmentSync.SyncLevel.Info, $"Matched {applied} cockpit settings to the pilot in control");
    }

    private static bool SameValue(object a, object b)
    {
        if (a is string || b is string) return Equals(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture));
        try { return Math.Abs(Convert.ToDouble(a, CultureInfo.InvariantCulture) - Convert.ToDouble(b, CultureInfo.InvariantCulture)) < 1e-6; }
        catch (Exception) { return Equals(a, b); }
    }

    /// <summary>
    /// True when <paramref name="instrument"/> is in <paramref name="set"/>. Instruments arrive either
    /// as a bare identifier or as a screen address ("VCockpit92:WasmInstrument:RUD", xray447), and
    /// profiles list bare identifiers, so every part of an address is checked as well.
    /// </summary>
    private static bool Listed(ICollection<string> set, string? instrument) =>
        instrument is not null && (set.Contains(instrument) || instrument.Split(':').Any(set.Contains));

    public void Dispose()
    {
        try { RestoreSession(); } catch { /* the sim may be gone */ }
        _d.Dispose();
        _cSubs.Dispose();
    }

    public void Load(Definitions definitions)
    {
        if (!_cSubs.IsDisposed) _cSubs.Dispose();
        _ignore.Clear();
        _states.Clear();
        _cSubs = new();
        foreach (var def in definitions) AddLink(def);
        foreach (var i in definitions.Ignore) _ignore.Add(i);
        _pointer = new PointerFilter(definitions.Pointer);
        _panels.Configure(definitions.Pointer);
    }

    /// <summary>Session entry: keeps this PC's own value the first time the other pilot's is applied.</summary>
    private static void Keep(StateLink link)
    {
        if (!link.Def.Session || link.Saved != null) return;
        var own = link.Value;
        if (own == null) return;
        link.Saved = own;
        Log.Information("[Coordinator] Session option {Name}: kept this PC's {Value}, restored when the session ends", link.Def.Get, own);
    }

    /// <summary>Puts back this PC's own value of every session entry the other pilot changed.</summary>
    private void RestoreSession()
    {
        var restored = 0;
        foreach (var link in _states.Values)
        {
            var own = link.Saved;
            if (own == null) continue;
            link.Saved = null;
            if (link.Value != null && SameValue(link.Value, own)) continue;
            // Written as is: a profile's set may skip some values coming from the other pilot (the
            // CPDLC source, for one), never this pilot's own.
            try
            {
                if (link.Def.Get.StartsWith("L:")) _sim.SetVar(link.Def.Get, link.Def.Units, own);
                else link.Def.ApplyTo(_sim, own, link.Value, fromPeer: false);
                restored++;
            }
            catch (Exception e) { Log.Error(e, "[Coordinator] Error restoring {Name}", link.Def.Get); }
        }
        if (restored == 0) return;
        Log.Information("[Coordinator] Session ended: {Count} aircraft option(s) put back to this PC's own", restored);
        _env.Write(EnvironmentSync.SyncLevel.Info, $"Put back {restored} of your own aircraft options");
    }

    public void EndSync()
    {
        RestoreSession();
        lock (_stateLock)
        {
            _degradedTimer?.Dispose();
            _degradedTimer = null;
            _hadPeer = false;
            _peerLeft = false;
            // Forgotten too, so the departing peer's last tick is not read as a transition.
            _link = Link.None;
            _syncState = SyncState.None;
            _history.Clear();
            _acks.Clear();
            _panels.SetSync(_syncState, _masterSwitch.IsMaster);
        }
    }

    private enum Link { None, Connecting, Live }

    private void OnLink(Link link)
    {
        lock (_stateLock)
        {
            if (link == Link.Live) _peerLeft = false;
            if (link == _link) return;
            _link = link;
            switch (link)
            {
                case Link.Live:
                    _degradedTimer?.Dispose();
                    _degradedTimer = null;
                    var recovered = _hadPeer;
                    _hadPeer = true;
                    _syncState = SyncState.Live;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    // Only on recovery. The receiver drops what it already applied.
                    if (recovered) ResendHistory();
                    break;

                case Link.Connecting:
                    // Mid-session this is an outage with a reconnect in flight, so the timeout runs.
                    _syncState = SyncState.Connecting;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    if (_hadPeer) StartDegradedTimer();
                    break;

                case Link.None:
                    if (!_hadPeer)
                    {
                        _syncState = SyncState.None;
                        _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                        break;
                    }
                    if (_peerLeft)
                    {
                        Log.Information("[Pointer] Peer left; sync ended");
                        EndSync();
                        break;
                    }
                    _syncState = SyncState.Degraded;
                    _panels.SetSync(_syncState, _masterSwitch.IsMaster);
                    StartDegradedTimer();
                    break;
            }
        }
    }

    private void StartDegradedTimer()
    {
        if (_degradedTimer != null) return;
        _degradedTimer = Observable.Timer(DegradedTimeout).Subscribe(_ =>
        {
            Log.Warning("[Pointer] Peer did not return within {Timeout}; sync ended, panels may be desynced", DegradedTimeout);
            EndSync();
        });
    }

    private uint NextSeq() => (uint)Interlocked.Increment(ref _pointerSeq);

    private void SendPointer(PointerEvent e)
    {
        lock (_stateLock)
        {
            // Not before first contact: a new peer must not receive solo input.
            if (_hadPeer)
            {
                _history.Add(e);
                if (_history.Count > HistoryCap) _history.RemoveAt(0);
            }
        }
        _net.SendAll(e);
    }

    private void OnAck(PointerAck ack)
    {
        if (ack.Session != _sessionId) return;
        lock (_stateLock)
        {
            _acks[ack.From] = _acks.TryGetValue(ack.From, out var prev) ? Math.Max(prev, ack.Seq) : ack.Seq;
            var floor = _acks.Values.Min();
            var n = 0;
            while (n < _history.Count && _history[n].Seq <= floor) n++;
            if (n > 0) _history.RemoveRange(0, n);
        }
    }

    /// <summary>Only while live: an ack sent into a dropped link would be lost.</summary>
    private void SendAcks()
    {
        if (_syncState != SyncState.Live) return;
        List<PointerAck> due = [];
        lock (_lastSeq)
        {
            foreach (var (session, seq) in _lastSeq)
            {
                if (_acked.TryGetValue(session, out var acked) && acked == seq) continue;
                _acked[session] = seq;
                due.Add(new PointerAck(session, seq, _sessionId));
            }
        }
        foreach (var ack in due) _net.SendAll(ack);
    }

    private void ResendHistory()
    {
        PointerEvent[] entries;
        lock (_stateLock) entries = _history.OrderBy(e => e.Seq).ToArray();
        foreach (var e in entries) _net.SendAll(e);
        if (entries.Length > 0) Log.Debug("[Pointer] Re-sent {Count} unacknowledged events after reconnect", entries.Length);
    }

    private bool Fresh(ulong session, uint seq)
    {
        lock (_lastSeq)
        {
            if (_lastSeq.TryGetValue(session, out var last))
            {
                if (seq <= last) return false; // already applied; history re-sends overlap by design
                if (seq > last + 1)
                    Log.Warning("[Pointer] {Lost} events from the peer never arrived - panels may be desynced", seq - last - 1);
            }
            _lastSeq[session] = seq;
            return true;
        }
    }

    /* Which panels the profile opted in. An entry without a '|' is an identifier and takes
     * every panel carrying it: the A220 declares DisplayUnits as ?config=[config], so the key
     * carries the livery and no profile can name it. An entry with one names a single panel,
     * for the aircraft that reuses an identifier across four. Routing is by full key either
     * way, so the left CTP reaches the left CTP. */
    private sealed class PointerFilter
    {
        public static readonly PointerFilter Empty = new([]);

        private readonly HashSet<string> _keys;
        private readonly HashSet<string> _identifiers;

        /// <summary>Interact carries the bare identifier, so the double-actuation guard
        /// matches on that.</summary>
        public HashSet<string> Instruments { get; }

        public PointerFilter(string[] entries)
        {
            _keys = [..entries.Where(e => e.Contains('|'))];
            _identifiers = [..entries.Where(e => !e.Contains('|'))];
            Instruments = entries.Select(Identifier).ToHashSet();
        }

        public bool Contains(string key) => _identifiers.Contains(Identifier(key)) || _keys.Contains(key);

        private static string Identifier(string key)
        {
            var i = key.IndexOf('|');
            return i < 0 ? key : key[..i];
        }
    }

    private volatile bool _dualInput;
    private volatile bool _isA350;

    private void WatchDualInput()
    {
        // From the settings and the aircraft, not from "is A350Keys running yet": FS Copilot starts it
        // a moment after itself, and surfaces copied in that moment fight the summed sticks.
        _d.Add(_sim.Aircraft.Subscribe(a => _isA350 = A350.A350Helper.Supports(a)));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(2)).StartWith(0L).Subscribe(_ =>
        {
            bool on;
            try { on = _isA350 && A350.A350Helper.Available && A350.A350Helper.DualInput; } catch { on = false; }
            if (on == _dualInput) return;
            _dualInput = on;
            Log.Information("[Coordinator] A350 dual input {State}: control surfaces {What}", on ? "on" : "off",
                on ? "not copied (each aircraft moves its own from the summed sticks)" : "copied from the pilot in control");
        }));
    }

    private void AddLink<TPacket>(RefAction<TPacket> modify)
        where TPacket : unmanaged
    {
        _d.Add(_sim.Stream<TPacket>()
            .Sample(TimeSpan.FromMilliseconds(50), new EventLoopScheduler()) // 20 fps
            // Position and surfaces come from the PC that has the position, not the pilot in control.
            .Where(_ => _position.IsOwner)
            .Subscribe(update =>
            {
                modify(ref update);
                try { _net.SendAll(update, true); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error while sending packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from sim"); }));

        _d.Add(_net.Stream<TPacket>()
            .Where(_ => !_position.IsOwner)
            // A350 dual input: writing the other PC's surface positions here makes the sim fire stick
            // events, which A350Keys takes for this pilot's stick and adds to the sum again (a loop
            // that drifts to full deflection). Both aircraft get the same summed stick from A350Keys,
            // so each moves its own surfaces.
            .Where(_ => typeof(TPacket) != typeof(Surfaces) || !_dualInput)
            .Subscribe(update =>
            {
                // Position packets travel unreliable and can overtake each other: an older one
                // applied after a newer one makes the aircraft jump back for a frame.
                var stale = update switch
                {
                    Physics p => !InOrder(typeof(Physics), p.SessionId, p.TimeMs),
                    Surfaces s => !InOrder(typeof(Surfaces), s.SessionId, s.TimeMs),
                    _ => false
                };
                if (stale) return;
                try { _sim.Set(update); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error processing packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from client"); }));
    }

    private readonly Dictionary<Type, (ulong Session, uint Time)> _lastPacket = new();
    private long _outOfOrder;

    private bool InOrder(Type type, ulong session, uint time)
    {
        lock (_lastPacket)
        {
            if (_lastPacket.TryGetValue(type, out var last) && last.Session == session && time <= last.Time)
            {
                var n = ++_outOfOrder;
                if (n == 1 || n % 200 == 0)
                    Log.Debug("[Coordinator] Dropped an out-of-order {Packet} packet ({Total} so far)", type.Name, n);
                return false;
            }
            _lastPacket[type] = (session, time);
            return true;
        }
    }

    private void AddLink(Definition def)
    {
        var master = !def.Shared;
        var getVar = def.Get;
        // The pilots' stick, pedal and brake values travel on FlightControlsLink's own lane.
        if (FlightControlsLink.Carries(getVar)) return;
        var link = new StateLink(def);

        // H: events and K: events are actions, not states, so they are not part of the load-in snapshot.
        if (getVar.Length > 2 && getVar[1] == ':' && getVar[0] != 'H' && getVar[0] != 'K')
            _states[getVar] = link;

        if (def.Repair)
        {
            // Watched only: the snapshot and the 30-second check compare it and run its set: once.
            _cSubs.Add(_sim.Stream(getVar, def.Units).Subscribe(value =>
            {
                if (link.Value != null && !SameValue(link.Value, value))
                {
                    link.LastLocal = DateTime.UtcNow;
                    if (link.LastLocal - link.LastPeer > OwnAfterPeer) link.OwnAt = link.LastLocal;
                    Log.Information("[Coordinator] {Name} is now {Value}", getVar, value);
                }
                else if (link.Value == null) Log.Information("[Coordinator] {Name} starts at {Value}", getVar, value);
                link.Value = value;
            }));
            return;
        }

        var simRx = _sim.Stream(getVar, def.Units);
        if (master) simRx = simRx.Sample(TimeSpan.FromMilliseconds(30), DefaultScheduler.Instance); // 33 fps
        simRx = simRx
            .Do(value => link.Value = value)
            .Where(_ => !master || _masterSwitch.IsMaster);
        if (getVar[0] == 'H') simRx = simRx.Delay(TimeSpan.FromMilliseconds(500));
        if (!master) simRx = simRx.Where(value => !Skip.Should(getVar, value));
        var brake = !master && IsParkingBrake(getVar);
        object? peerBrake = null;   // the last value the other PC sent: its arrival here is no press
        if (brake) simRx = simRx.Where(value =>
        {
            if (!_pushActive || _position.IsOwner) return true;
            if (peerBrake != null && SameValue(peerBrake, value)) return false;
            // This PC follows during the pushback: its brake isn't the one the tug listens to.
            Log.Information("[Coordinator] Parking brake {Value} here not shared: pushback running on the other PC's sim", value);
            UiSounds.Play("disconnect");
            Accessibility.Announcer.Say("Pushback: the parking brake is the other pilot's. Ask them to set or release it.");
            return false;
        });

        var sent = new Subject<object>();
        _cSubs.Add(sent);
        var follow = new Subject<Unit>();
        _cSubs.Add(follow);
        _cSubs.Add(simRx
            .Subscribe(value =>
            {
                if (!master && def.Skip != null) Skip.Next(def.Skip);
                _net.SendAll(new Update(getVar, value), unreliable: master);
                link.LastLocal = DateTime.UtcNow;
                if (link.LastLocal - link.LastPeer > OwnAfterPeer) link.OwnAt = link.LastLocal;
                Interlocked.Increment(ref link.Burst);
                sent.OnNext(value);
                Log.Verbose("[PACKET] SENT {Name} {Value}", getVar, value);
            }));

        // Settle resend: a knob or lever that moved (several changes in a row) sends its final value once
        // more a second after it stops, in case the last change was lost or swallowed on the way. Not for
        // presses (a press would be repeated) nor for the A350Keys stick values, which stream all the time.
        if (!master && Resendable(def))
            _cSubs.Add(sent
                .Throttle(TimeSpan.FromSeconds(1))
                .Subscribe(value =>
                {
                    var burst = Interlocked.Exchange(ref link.Burst, 0);
                    if (burst < 3 || link.Value == null || !SameValue(link.Value, value)) return;
                    try { _net.SendAll(new Update(getVar, value)); }
                    catch (Exception e) { Log.Error(e, "[Coordinator] Failed to resend {Name}", getVar); }
                    Log.Debug("[Coordinator] Resent settled {Name} {Value}", getVar, value);
                }));

        _cSubs.Add(_net.Stream<Update>()
            .Where(update => update.Name == getVar)
            .Do(update => Log.Verbose("[PACKET] RECV {Name} {Value}", getVar, update.Value))
            .Where(_ => !master || !_masterSwitch.IsMaster)
            .Where(_ => !brake || !_pushActive || !_position.IsOwner)
            .Subscribe(update =>
            {
                if (brake) peerBrake = update.Value;
                link.LastPeer = DateTime.UtcNow;
                if (def.Follow) { link.Pending = update.Value; follow.OnNext(Unit.Default); return; }
                Keep(link);
                def.ApplyTo(_sim, update.Value, link.Value, fromPeer: true);
            }));

        if (def.Follow)
            _cSubs.Add(follow
                .Throttle(FollowQuiet)
                .Subscribe(_ => ApplyFollow(link)));
    }

    // A followed value waits this long after the last click on either PC and the last local change.
    private static readonly TimeSpan FollowQuiet = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FollowOwn = TimeSpan.FromSeconds(3);
    private long _lastClickTicks = DateTime.MinValue.Ticks;

    private void Clicked() => Interlocked.Exchange(ref _lastClickTicks, DateTime.UtcNow.Ticks);

    private void ApplyFollow(StateLink link)
    {
        var want = link.Pending;
        if (want == null) return;
        var now = DateTime.UtcNow;
        var click = new DateTime(Interlocked.Read(ref _lastClickTicks), DateTimeKind.Utc);
        var wait = Max(click + FollowQuiet - now, link.LastLocal + FollowOwn - now);
        if (wait > TimeSpan.Zero)
        {
            // Still busy: look again once it has settled.
            Observable.Timer(wait + TimeSpan.FromMilliseconds(50)).Subscribe(_ => ApplyFollow(link));
            return;
        }
        if (link.LastLocal > link.LastPeer) return;          // this pilot moved since: theirs goes across
        link.Pending = null;
        if (link.Value != null && SameValue(link.Value, want)) return;
        Log.Information("[Coordinator] Following the other pilot: {Name} {From} -> {To}", link.Def.Get, link.Value, want);
        link.Def.ApplyTo(_sim, want, link.Value, fromPeer: true);

        static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }

    private static bool Resendable(Definition def) =>
        !def.Conditional && def.Get.Length > 2 && def.Get[0] != 'H' && def.Get[0] != 'K'
        && !def.Get.StartsWith("L:A350K_", StringComparison.OrdinalIgnoreCase);

    private sealed class StateLink(Definition def)
    {
        public Definition Def { get; } = def;
        public volatile object? Value;
        public object? Current() => Value;
        public DateTime LastLocal = DateTime.MinValue;   // this pilot changed it (and sent it)
        public DateTime LastPeer = DateTime.MinValue;    // the other pilot's value was applied
        public DateTime OwnAt = DateTime.MinValue;       // this pilot changed it, not the other pilot's value arriving
        public int Burst;                                // local changes since the last settle
        public object? CheckPeer;
        public DateTime? DiffSince;                      // check: first seen different from the pilot in control
        public bool DiffLogged;                          // check: logged as still different
        public volatile object? Saved;                   // session: this PC's own value, put back when the session ends
        public volatile object? Pending;                 // follow: the other pilot's value, not applied yet                        // the pilot in control's value at the last check, if it differed
    }

    private record SnapshotRequest(byte Reserved)
    {
        public class Codec : IPacketCodec<SnapshotRequest>
        {
            public void Encode(SnapshotRequest packet, BinaryWriter bw) => bw.Write(packet.Reserved);

            public SnapshotRequest Decode(BinaryReader br) => new(br.ReadByte());
        }
    }

    private record EfbFailure(string Ids, bool Fail, bool List)
    {
        public class Codec : IPacketCodec<EfbFailure>
        {
            public void Encode(EfbFailure packet, BinaryWriter bw)
            {
                bw.Write(packet.Ids);
                bw.Write(packet.Fail);
                bw.Write(packet.List);
            }

            public EfbFailure Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean(), br.ReadBoolean());
        }
    }

    private record EfbPage(string Key, string Page, bool Beat)
    {
        public class Codec : IPacketCodec<EfbPage>
        {
            public void Encode(EfbPage packet, BinaryWriter bw)
            {
                bw.Write(packet.Key);
                bw.Write(packet.Page);
                bw.Write(packet.Beat);
            }

            public EfbPage Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), br.ReadBoolean());
        }
    }

    private record StateCheck(Update[] Items, int[]? Ages = null)
    {
        public class Codec : IPacketCodec<StateCheck>
        {
            private static readonly Snapshot.Codec Inner = new();
            public void Encode(StateCheck packet, BinaryWriter bw)
            {
                Inner.Encode(new Snapshot(packet.Items), bw);
                // After the values, so a check from an older build (no ages) still reads.
                var ages = packet.Ages ?? [];
                bw.Write(ages.Length);
                foreach (var a in ages) bw.Write(a);
            }

            public StateCheck Decode(BinaryReader br)
            {
                var items = Inner.Decode(br).Items;
                var s = br.BaseStream;
                if (!s.CanSeek || s.Length - s.Position < 4) return new(items);
                var count = br.ReadInt32();
                if (count != items.Length || s.Length - s.Position < 4L * count) return new(items);
                var ages = new int[count];
                for (var i = 0; i < count; i++) ages[i] = br.ReadInt32();
                return new(items, ages);
            }
        }
    }

    private record CheckTake(Update Item)
    {
        public class Codec : IPacketCodec<CheckTake>
        {
            private static readonly Update.Codec Inner = new();
            public void Encode(CheckTake packet, BinaryWriter bw) => Inner.Encode(packet.Item, bw);
            public CheckTake Decode(BinaryReader br) => new(Inner.Decode(br));
        }
    }

    private record Snapshot(Update[] Items)
    {
        public class Codec : IPacketCodec<Snapshot>
        {
            private static readonly Update.Codec Item = new();

            public void Encode(Snapshot packet, BinaryWriter bw)
            {
                bw.Write(packet.Items.Length);
                foreach (var item in packet.Items) Item.Encode(item, bw);
            }

            public Snapshot Decode(BinaryReader br)
            {
                var count = br.ReadInt32();
                // A corrupt count would otherwise allocate whatever it says.
                if (count is < 0 or > 65536) throw new InvalidDataException($"Snapshot item count out of range: {count}");
                var items = new Update[count];
                for (var i = 0; i < items.Length; i++) items[i] = Item.Decode(br);
                return new(items);
            }
        }
    }

    private record Update(string Name, object Value)
    {
        public class Codec : IPacketCodec<Update>
        {
            public void Encode(Update packet, BinaryWriter bw)
            {
                bw.Write(packet.Name);
                var v = packet.Value;
                var type = Type.GetTypeCode(v.GetType());
                bw.Write((byte)type);
                switch (type)
                {
                    case TypeCode.String: bw.Write((string)v); break;
                    case TypeCode.Int32: bw.Write((int)v); break;
                    case TypeCode.Int64: bw.Write((long)v); break;
                    case TypeCode.Double: bw.Write((double)v); break;
                    case TypeCode.Single: bw.Write((float)v); break;
                    case TypeCode.Boolean: bw.Write((bool)v); break;
                    case TypeCode.Int16: bw.Write((short)v); break;
                    case TypeCode.UInt16: bw.Write((ushort)v); break;
                    case TypeCode.UInt32: bw.Write((uint)v); break;
                    case TypeCode.UInt64: bw.Write((ulong)v); break;
                    case TypeCode.Decimal: bw.Write((decimal)v); break;
                    case TypeCode.SByte: bw.Write((sbyte)v); break;
                    case TypeCode.Byte: bw.Write((byte)v); break;
                    default: throw new NotSupportedException( $"Data.Value type '{v.GetType().FullName}' is not supported by codec");
                }
            }

            public Update Decode(BinaryReader br)
            {
                var name = br.ReadString();
                var t = (TypeCode)br.ReadByte();
                object value = t switch
                {
                    TypeCode.String => br.ReadString(),
                    TypeCode.Int32 => br.ReadInt32(),
                    TypeCode.Int64 => br.ReadInt64(),
                    TypeCode.Double => br.ReadDouble(),
                    TypeCode.Single => br.ReadSingle(),
                    TypeCode.Boolean => br.ReadBoolean(),
                    TypeCode.Int16 => br.ReadInt16(),
                    TypeCode.UInt16 => br.ReadUInt16(),
                    TypeCode.UInt32 => br.ReadUInt32(),
                    TypeCode.UInt64 => br.ReadUInt64(),
                    TypeCode.Decimal => br.ReadDecimal(),
                    TypeCode.SByte => br.ReadSByte(),
                    TypeCode.Byte => br.ReadByte(),
                    TypeCode.DateTime => DateTime.FromBinary(br.ReadInt64()),
                    _ => throw new NotSupportedException($"Неизвестный TypeCode={t}")
                };

                return new(name, value);
            }
        }
    }

    private class InteractCodec : IPacketCodec<Interact>
    {
        public void Encode(Interact packet, BinaryWriter bw)
        {
            bw.Write(packet.Instrument);
            bw.Write(packet.Event);
            bw.Write(packet.Id);
            bw.Write(packet.Value != null);
            if (packet.Value != null) bw.Write(packet.Value);
            bw.Write(packet.X.HasValue);
            if (packet.X.HasValue) bw.Write(packet.X.Value);
            bw.Write(packet.Y.HasValue);
            if (packet.Y.HasValue) bw.Write(packet.Y.Value);
            bw.Write(packet.From != null);
            if (packet.From != null) bw.Write(packet.From);
        }

        public Interact Decode(BinaryReader br)
        {
            var instrument = br.ReadString();
            var @event = br.ReadString();
            var id = br.ReadString();
            var hasValue = br.ReadBoolean();
            var value = hasValue ? br.ReadString() : null;
            var hasX = br.ReadBoolean();
            var x = hasX ? br.ReadDouble() : (double?)null;
            var hasY = br.ReadBoolean();
            var y = hasY ? br.ReadDouble() : (double?)null;
            var hasFrom = br.ReadBoolean();
            var from = hasFrom ? br.ReadString() : null;
            return new(instrument, @event, id, value, x, y, from);
        }
    }

    delegate void RefAction<T>(ref T value);
}
