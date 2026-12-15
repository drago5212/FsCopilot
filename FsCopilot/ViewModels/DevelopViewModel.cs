using System.Security.Cryptography;
using Avalonia.VisualTree;

namespace FsCopilot.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text;
using Avalonia.Threading;
using Connection;
using Serilog;
using Simulation;
using System.Reactive;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Subjects;
using ReactiveUI;

public class DevelopViewModel : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _d = new();
    private readonly Dictionary<string, ScreenEvent> _discovered = new(StringComparer.OrdinalIgnoreCase);
    // private readonly SimClient _sim;
    private readonly Subject<Unit> _reload = new();
    private readonly SerialDisposable _recording = new();
    private readonly SerialDisposable _playing = new();

    private string _loaded = string.Empty;
    private string _status = string.Empty;
    private bool _isPlaying;
    private bool _isRecording;
    private string _search = string.Empty;
    private Node? _foundNode;
    private string? _selectedScreen;
    private string _screenX = "0.5";
    private string _screenY = "0.5";
    private Definitions? _definitions;

    public string Loaded
    {
        get => _loaded;
        set => this.RaiseAndSetIfChanged(ref _loaded, value);
    }

    public string Status
    {
        get => _status;
        set => this.RaiseAndSetIfChanged(ref _status, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set => this.RaiseAndSetIfChanged(ref _isPlaying, value);
    }

    public bool IsRecording
    {
        get => _isRecording;
        set => this.RaiseAndSetIfChanged(ref _isRecording, value);
    }

    public ObservableCollection<Node> Nodes { get; set; } = [];
    public ReactiveCommand<Unit, Unit> ReloadCommand { get; }
    public ReactiveCommand<Unit, Unit> RecordCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayCommand { get; }

    /// <summary>Instrument identifiers reported by the bridge (screen discovery).</summary>
    public ObservableCollection<string> ScreenNames { get; } = [];

    /// <summary>Screen messages received from the bridge: info, hit, moved, clicked.</summary>
    public ObservableCollection<ScreenEvent> Screens { get; } = [];

    /// <summary>Instrument identifier to address, "*" (empty) targets every screen of the aircraft.</summary>
    public string? SelectedScreen
    {
        get => _selectedScreen;
        set => this.RaiseAndSetIfChanged(ref _selectedScreen, value);
    }

    /// <summary>Pointer position inside the screen, normalized [0..1].</summary>
    public string ScreenX
    {
        get => _screenX;
        set => this.RaiseAndSetIfChanged(ref _screenX, value);
    }

    /// <summary>Pointer position inside the screen, normalized [0..1].</summary>
    public string ScreenY
    {
        get => _screenY;
        set => this.RaiseAndSetIfChanged(ref _screenY, value);
    }

    public ReactiveCommand<Unit, Unit> ScreenInfoCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenProbeCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenMoveCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenClickCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenPeerMoveCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenPeerClickCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenPeerPressCommand { get; }
    public ReactiveCommand<Unit, Unit> ScreenPeerDragCommand { get; }

    public string Search
    {
        get => _search;
        set
        {
            this.RaiseAndSetIfChanged(ref _search, value);
            if (string.IsNullOrWhiteSpace(value) || value.Length <= 4)
            {
                FoundNode = null;
                return;
            }

            var node = FindNode(Nodes, value);
            if (node is null)
            {
                FoundNode = null;
                return;
            }

            node.ExpandParents();
            FoundNode = node;
        }
    }

    public Node? FoundNode
    {
        get => _foundNode;
        set => this.RaiseAndSetIfChanged(ref _foundNode, value);
    }

    public DevelopViewModel(SimClient sim, PanelServer panels)
    {
        var latestTree = new SerialDisposable().DisposeWith(_d);
        var sw = Stopwatch.StartNew();

        Span<byte> sessionBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(sessionBytes);
        var sessionId = BitConverter.ToUInt64(sessionBytes);

        sim.Aircraft
            .Merge(_reload.WithLatestFrom(sim.Aircraft, (_, a) => a))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(path => latestTree.Disposable = PopulateTreeAndAttach(sim, path))
            .DisposeWith(_d);

        ReloadCommand = ReactiveCommand.Create(() => _reload.OnNext(Unit.Default));

        sim.Register<Physics>();
        sim.Register<Surfaces>();
        Trace? trace = null;

        RecordCommand = ReactiveCommand.Create(() =>
        {
            IsRecording = !IsRecording;
            if (IsRecording)
            {
                trace = new();
                var start = Stopwatch.GetTimestamp(); // one clock for every channel

                _recording.Disposable = new CompositeDisposable(
                    sim.Stream<Physics>().Record(trace.Physics, start),
                    sim.Stream<Surfaces>().Record(trace.Controls, start),
                    VarStream(sim, _definitions).Record(trace.Vars, start));

                Status = "Recording…";
                Log.Information("[DEVELOP] Recording started across {Count} definitions", _definitions?.Count ?? 0);
            }
            else
            {
                _recording.Disposable?.Dispose();
                var (physics, surfaces, vars) = (trace?.Physics.Count ?? 0, trace?.Controls.Count ?? 0, trace?.Vars.Count ?? 0);

                Status = $"{physics} physics · {surfaces} surfaces · {vars} vars";
                Log.Information("[DEVELOP] Recording stopped: {Physics} physics, {Surfaces} surfaces, {Vars} vars",
                    physics, surfaces, vars);
            }
        });

        PlayCommand = ReactiveCommand.Create(() =>
        {
            IsPlaying = !IsPlaying;
            if (!IsPlaying)
            {
                Stop();
                Status = "Playback stopped";
                Log.Information("[DEVELOP] Playback stopped");
                return;
            }

            trace ??= new();
            var total = trace.Physics.Count + trace.Controls.Count + trace.Vars.Count;
            if (total == 0)
            {
                IsPlaying = false;
                Status = "Nothing recorded";
                Log.Warning("[DEVELOP] Playback skipped, the trace is empty");
                return;
            }

            // Only take the aircraft over when there is movement to reproduce; a variables-only trace leaves it alone.
            if (trace.Physics.Count > 0 || trace.Controls.Count > 0) sim.SetControl(BehaviorControl.Slave);

            Status = $"Replaying {total} events…";
            Log.Information("[DEVELOP] Playback started: {Physics} physics, {Surfaces} surfaces, {Vars} vars",
                trace.Physics.Count, trace.Controls.Count, trace.Vars.Count);

            _playing.Disposable = Observable.Merge(
                    // The lambda both stamps and sends, so the mutation lands on the copy that reaches the sim.
                    Replay(trace.Physics, data =>
                    {
                        data.SessionId = sessionId;
                        data.TimeMs = (uint)sw.ElapsedMilliseconds;
                        sim.Set(data);
                    }),
                    Replay(trace.Controls, data =>
                    {
                        data.SessionId = sessionId;
                        data.TimeMs = (uint)sw.ElapsedMilliseconds;
                        sim.Set(data);
                    }),
                    Replay(trace.Vars, v => v.Def.ApplyTo(sim, v.Value, v.Prev, fromPeer: false)))
                .IgnoreElements() // only completion matters here; the work happens on the playback threads
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(
                    _ => { },
                    error =>
                    {
                        Log.Error(error, "[DEVELOP] Playback failed");
                        Status = "Playback failed";
                        Stop();
                    },
                    () =>
                    {
                        Log.Information("[DEVELOP] Playback finished");
                        Status = "Playback finished";
                        Stop();
                    });
            return;

            void Stop()
            {
                IsPlaying = false;
                _playing.Disposable?.Dispose();
                sim.SetControl(BehaviorControl.Master);
            }
        });

        // ---- screen discovery / remote pointer test (DU2, DU4, DU6, DU7, DU8, ...) ----
        ScreenInfoCommand = ReactiveCommand.Create(() => sim.SendScreen("info", SelectedScreen ?? "*"));
        ScreenProbeCommand = ReactiveCommand.Create(() => sim.SendScreen("probe", SelectedScreen ?? "*", Point(ScreenX), Point(ScreenY)));
        ScreenMoveCommand = ReactiveCommand.Create(() => sim.SendScreen("move", SelectedScreen ?? "*", Point(ScreenX), Point(ScreenY)));
        ScreenClickCommand = ReactiveCommand.Create(() => sim.SendScreen("click", SelectedScreen ?? "*", Point(ScreenX), Point(ScreenY)));

        // Simulates the other pilot pointing/clicking, so the shared pointer can be checked with a
        // single machine (in dev mode there is no Coordinator and therefore no peer).
        ScreenPeerMoveCommand = ReactiveCommand.Create(() => sim.Set(new Interact(
            SelectedScreen ?? "*", "mousemove", string.Empty, null, Point(ScreenX), Point(ScreenY), "Co-pilot")));
        ScreenPeerClickCommand = ReactiveCommand.Create(() => sim.Set(new Interact(
            SelectedScreen ?? "*", "mouseup", string.Empty, null, Point(ScreenX), Point(ScreenY), "Co-pilot")));

        // Same as the Coordinator in normal mode: resolves screens.yaml against the displays reported
        // by the bridge and pushes the shared list back, so the bridge reports mouse moves.
        var screenSync = new ScreenSync(sim).DisposeWith(_d);

        // Gesture path (screens.yaml "gestures: true"), testable without a peer: the glass panels get
        // their keys like in a session, the link is reported live so nothing is locked, and the two
        // buttons below hand the panel a gesture as if it had come from the other pilot.
        IReadOnlyDictionary<string, string> gestureKeys = new Dictionary<string, string>();
        screenSync.Gestures
            .Subscribe(map =>
            {
                gestureKeys = map;
                panels.Configure(map.Values.ToArray(), map);
                panels.SetSync(SyncState.Live, true);
            })
            .DisposeWith(_d);

        string? GestureKey()
        {
            if (SelectedScreen is { } screen && gestureKeys.TryGetValue(screen, out var key)) return key;
            Log.Warning("[Develop] {Screen} is not on the gesture path (screens.yaml gestures: true, and Info first)",
                SelectedScreen ?? "(no screen)");
            return null;
        }

        ScreenPeerPressCommand = ReactiveCommand.Create(() =>
        {
            if (GestureKey() is not { } key) return;
            float x = (float)Point(ScreenX), y = (float)Point(ScreenY);
            panels.Send(new PointerEvent(key, 0, 0, 0, PointerKind.Press, 0, 80, 0, x, y, x, y, PointerEvent.NoPath));
        });

        // a short sideways drag from x/y: 15% of the display over ~600ms, the way a pan on the OANS would go
        ScreenPeerDragCommand = ReactiveCommand.Create(() =>
        {
            if (GestureKey() is not { } key) return;
            float x = (float)Point(ScreenX), y = (float)Point(ScreenY);
            var path = new List<PointerEvent.Point> { new(0, x, y) };
            for (var i = 1; i <= 12; i++) path.Add(new(50, x + 0.15f * i / 12, y));
            var last = path[^1];
            panels.Send(new PointerEvent(key, 0, 0, 0, PointerKind.Drag, 0, 0, 0, x, y, last.X, last.Y, path.ToArray()));
        });

        sim.Screens
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(ev =>
            {
                if (ev.Action == "info")
                {
                    // keep the discovery record and show the derived display order (#N in the list)
                    _discovered[ev.Instrument] = ev;
                    ev = Simulation.Screens.Ordered(_discovered.Values)
                             .FirstOrDefault(x => x.Instrument.Equals(ev.Instrument, StringComparison.OrdinalIgnoreCase))
                         ?? ev;

                    var known = Screens.FirstOrDefault(s => s.Action == "info" && s.Instrument == ev.Instrument);
                    if (known is not null) Screens.Remove(known);
                    if (!ScreenNames.Contains(ev.Instrument)) ScreenNames.Add(ev.Instrument);
                }

                Screens.Insert(0, ev);
                while (Screens.Count > 100) Screens.RemoveAt(Screens.Count - 1);
            })
            .DisposeWith(_d);

        return;

        static double Point(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                ? Math.Clamp(v, 0, 1)
                : 0.5;
    }

    public void Dispose()
    {
        _d.Dispose();
        _recording.Dispose();
        _playing.Dispose();
    }

    private static IObservable<Unit> Replay<T>(IReadOnlyList<Recorded<T>> records, Action<T> send) =>
        records.Playback().Do(send).Select(_ => Unit.Default);

    /// <summary>
    /// Every value change across the loaded profile as one stream, tagged with the definition that produced it.
    /// The variable tree already holds these streams open and <see cref="SimClient.Stream(string,string)"/> shares
    /// them, so recording adds a second subscriber rather than any extra SimConnect traffic.
    /// </summary>
    private static IObservable<Var> VarStream(SimClient sim, Definitions? definitions)
    {
        if (definitions is null || definitions.Count == 0) return Observable.Empty<Var>();

        return Observable.Merge(definitions.Select(def =>
        {
            var rx = sim.Stream(def.Get, def.Units);
            if (!def.Shared) rx = rx.Sample(TimeSpan.FromMilliseconds(30), DefaultScheduler.Instance); // 33 fps
            return rx.WithPreviousFirstPair().Select(pair => new Var(def, pair.Curr, pair.Prev));
        }));
    }

    private IDisposable PopulateTreeAndAttach(SimClient sim, string path)
    {
        Nodes.Clear();
        if (!Definitions.TryLoadTree($"{path}.yaml", out var tree))
        {
            _definitions = null;
            Loaded = $"Failed to load {path} configuration";
            return Disposable.Empty;
        }

        // Flattened view of the same tree, so recording can subscribe to every definition without walking the UI nodes.
        _definitions = Definitions.Load(path);

        var nodes = PopulateTree(sim, tree);
        foreach (var node in nodes) Nodes.Add(node);
        Loaded = $"Loaded {path} configuration";

        return new CompositeDisposable(nodes);

        static Node[] PopulateTree(SimClient sim, DefinitionNode node)
        {
            var include = new ObservableCollection<Node>();
            var master = new ObservableCollection<Node>();
            var shared = new ObservableCollection<Node>();

            foreach (var i in node.Include) include.Add(new(i.Path, new(PopulateTree(sim, i)), false));
            foreach (var def in node.Master) master.Add(new(sim, def));
            foreach (var def in node.Shared) shared.Add(new(sim, def));

            var nodes = new List<Node>();
            if (include.Count > 0) nodes.Add(new("Include", include, true));
            if (master.Count > 0) nodes.Add(new("Master", master, true));
            if (shared.Count > 0) nodes.Add(new("Shared", shared, true));
            return nodes.ToArray();
        }
    }

    private static TreeViewItem? FindTreeViewItem(Visual root, object item)
    {
        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is TreeViewItem tvi && ReferenceEquals(tvi.DataContext, item))
                return tvi;
        }

        return null;
    }

    private static Node? FindNode(IEnumerable<Node> nodes, string text)
    {
        foreach (var node in nodes)
        {
            if (node.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
                return node;

            if (node.SubNodes == null) continue;
            var found = FindNode(node.SubNodes, text);
            if (found is not null)
                return found;
        }

        return null;
    }
}

public class Node : ReactiveObject, IDisposable
{
    private readonly IDisposable? _sub;

    private bool _isPulse;
    private bool _isExpanded;

    public string Title { get; }
    public bool IsVariable { get; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set => this.RaiseAndSetIfChanged(ref _isExpanded, value);
    }
    public bool IsPulse
    {
        get => _isPulse;
        set => this.RaiseAndSetIfChanged(ref _isPulse, value);
    }
    public Node? Parent { get; private set; }

    public ObservableCollection<Node>? SubNodes { get; }
    public ReactiveCommand<Unit, Unit>? PushCommand { get; }

    private Node(string title, bool isExpanded)
    {
        Title = title;
        IsExpanded = isExpanded;
    }

    public Node(string title, ObservableCollection<Node> subNodes, bool isExpanded) : this(title, isExpanded)
    {
        SubNodes = subNodes;
        foreach (var node in subNodes) node.Parent = this;
    }

    public Node(SimClient sim, Definition def) : this(string.Empty, false)
    {
        SubNodes = [];

        var getVar = def.Get;
        var units = def.Units;
        var title = new StringBuilder();
        title.Append(getVar);
        if (!string.IsNullOrWhiteSpace(units)) title.Append($", {units}");
        Title = title.ToString();

        var rx = sim.Stream(getVar, units);
        if (!def.Shared)
            rx = rx.Sample(TimeSpan.FromMilliseconds(30), DefaultScheduler.Instance); // 33 fps

        _sub = rx
            .Do(value => Log.Information("[DEVELOP] RECV {Name} {Value}", getVar, value))
            .WithPreviousFirstPair()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(pair =>
            {
                if (SubNodes.Count >= 20) SubNodes.Clear();
                SubNodes.Add(new(sim, def, pair.Curr, pair.Prev) { Parent = this });
                PulseOnce(TimeSpan.FromMilliseconds(1200));
            });
        return;

        // Turns IsPulse on, then off after duration (UI-thread safe)
        void PulseOnce(TimeSpan duration)
        {
            IsPulse = true;
            var t = new DispatcherTimer { Interval = duration };
            t.Tick += (_, _) =>
            {
                t.Stop();
                IsPulse = false;
            };
            t.Start();
        }
    }

    private Node(SimClient sim, Definition def, object value, object prevValue) : this(string.Empty, false)
    {
        IsVariable = true;
        Title = def.Set(value, prevValue);

        PushCommand = ReactiveCommand.Create(() =>
        {
            if (!def.Shared || Title.Contains(">K:#"))
            {
                var set = def.ParseSet(value, prevValue, out var units, out var values);
                if (values.Length == 0) return;
                sim.Set(set, units, values);
            }
            else
            {
                sim.Execute(Title);
            }
        });
    }

    public void Dispose()
    {
        foreach (var subNode in SubNodes ?? []) subNode.Dispose();
        _sub?.Dispose();
    }

    public void ExpandParents()
    {
        var current = Parent;
        while (current is not null)
        {
            current.IsExpanded = true;
            current = current.Parent;
        }
    }
}

public class Trace
{
    public List<Recorded<Physics>> Physics { get; } = [];
    public List<Recorded<Surfaces>> Controls { get; } = [];
    public List<Recorded<Var>> Vars { get; } = [];
}

/// A single observed value change, carrying the definition needed to reproduce it and the value it replaced.
public record Var(Definition Def, object Value, object Prev);
