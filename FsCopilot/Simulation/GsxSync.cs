namespace FsCopilot.Simulation;

using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Connection;
using Microsoft.Win32;
using Network;

/// <summary>
/// GSX sharing, through GSX's own remote control on this PC (ws://127.0.0.1, GSX's port; nothing
/// to open in a firewall: each FS Copilot talks to its own GSX, and the session carries the rest).
/// <list type="bullet">
/// <item>Services: when a service starts here (from the GSX menu, an aircraft tablet, anything),
/// the other PC asks its own GSX for it directly (service.trigger), but only if it is still
/// "available" there a few seconds later: if the tablet sync or the other pilot already asked for
/// it, it is left alone. No menu is opened.</item>
/// <item>Questions: a line picked in a GSX menu here is picked there too, by its text, only if
/// the same menu is on screen there (it appears when the service asks the same question).
/// A menu is never opened for it.</item>
/// </list>
/// What the other pilot causes is never sent back.
/// </summary>
public sealed class GsxSync : IDisposable
{
    private const string ChoiceVar = "L:FSDT_GSX_MENU_CHOICE";
    private const int DefaultPort = 8744;
    private static readonly TimeSpan FollowDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PickWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(30);

    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private readonly Lock _sendLock = new();
    private readonly string? _menuPath;
    private int _port = DefaultPort;

    // GSX remote state (snapshot + patches)
    private ClientWebSocket? _ws;
    private JsonObject _state = new();
    private readonly Dictionary<string, int> _serviceState = new();
    private readonly ConcurrentDictionary<string, long> _causedByOther = new();   // service id -> until (ms)
    private readonly List<(GsxPick pick, long until)> _pendingPicks = new();
    private long _ownPickUntil;
    private int _peers;
    // Services completed this turnaround (until the next pushback), for a pilot who joins late.
    private readonly HashSet<string> _done = new();
    private const string DoneSuffix = "|done";
    private const string CompleteTitle = "Service in progress";
    private const string CompleteLine = "Complete now";
    // Services whose completion is not shared: the pushback ends on its own, the jetways have their own sync.
    private static bool Completable(string id) => id is not ("Departure" or "OperateJetways");

    private Menu? _menu, _previous;           // from GSX's menu file (local picks)
    private DateTime _seenWrite;

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";
    public bool Found => _menuPath != null;
    public bool Enabled => _settings.GsxShare;

    private sealed record Menu(string Title, string[] Lines, DateTime Written);

    public GsxSync(SimClient sim, INetwork net, Settings settings)
    {
        _net = net;
        _settings = settings;
        _menuPath = FindMenuFile();

        net.RegisterPacket<GsxPick, GsxPick.Codec>();
        net.RegisterPacket<GsxService, GsxService.Codec>();

        if (_menuPath == null) { Say("GSX not found on this PC"); return; }
        Say(Enabled ? "Waiting for GSX" : "Off");

        _d.Add(net.Peers.Subscribe(p =>
        {
            var before = _peers;
            _peers = p.Count;
            // A pilot joined (or came back): what is running here goes across once, so a service
            // that started before they were connected runs on their side too.
            if (_peers > before) Task.Delay(TimeSpan.FromSeconds(5), _cts.Token).ContinueWith(t => { if (!t.IsCanceled) SendRunning(); }, TaskScheduler.Default);
        }));
        _d.Add(sim.Stream("L:FSDT_GSX_REMOTE_PORT", "number").Subscribe(v =>
        {
            var p = (int)Math.Round(Convert.ToDouble(v));
            if (p > 0 && p < 65536) _port = p;
        }));
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(50)).Subscribe(_ => ReadMenu()));
        _d.Add(sim.Stream(ChoiceVar, "number")
            .Select(v => (int)Math.Round(Convert.ToDouble(v)))
            .DistinctUntilChanged()
            .Subscribe(OnLocalChoice, e => Log.Error(e, "[GSX] Choice stream error")));
        _d.Add(net.Stream<GsxPick>().Subscribe(OnRemotePick));
        _d.Add(net.Stream<GsxService>().Subscribe(OnRemoteService));
        _d.Add(Observable.Interval(TimeSpan.FromMilliseconds(250)).Subscribe(_ => TryPendingPicks()));

        new Thread(RemoteLoop) { IsBackground = true, Name = "GSX remote" }.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _d.Dispose();
        try { _ws?.Abort(); } catch { }
    }

    private static long Now => Environment.TickCount64;

    // =====================================================================================
    // GSX remote control (WebSocket on this PC)
    // =====================================================================================

    private void RemoteLoop()
    {
        var said = false;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_port}/"), _cts.Token).GetAwaiter().GetResult();
                _ws = ws;
                Log.Information("[GSX] Connected to GSX's remote control on port {Port}", _port);
                Say(Enabled ? "Connected to GSX" : "Off");
                said = false;
                Send(new JsonObject { ["type"] = "subscribe", ["channels"] = new JsonArray("state", "prompts", "toasts") });
                Receive(ws);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                if (!said)
                {
                    said = true;
                    Log.Information("[GSX] GSX's remote control not reachable on port {Port}: {Message}", _port, e.Message);
                    Say("Waiting for GSX");
                }
            }
            _ws = null;
            lock (_lock) _serviceState.Clear();
            try { Task.Delay(2000, _cts.Token).Wait(); } catch { return; }
        }
    }

    private void Receive(ClientWebSocket ws)
    {
        var buf = new byte[64 * 1024];
        var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            var r = ws.ReceiveAsync(buf, _cts.Token).GetAwaiter().GetResult();
            if (r.MessageType == WebSocketMessageType.Close) return;
            ms.Write(buf, 0, r.Count);
            if (!r.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            ms.SetLength(0);
            try { OnRemoteMessage(JsonNode.Parse(text) as JsonObject); }
            catch (Exception e) { Log.Debug(e, "[GSX] Bad message from GSX"); }
        }
    }

    private void Send(JsonObject msg)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open }) return;
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        try
        {
            lock (_sendLock)   // one send at a time
                ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) { Log.Warning("[GSX] Could not send to GSX: {Message}", e.Message); }
    }

    private void Command(string verb, JsonObject? args = null)
    {
        var m = new JsonObject { ["type"] = "command", ["verb"] = verb };
        if (args != null) m["args"] = args;
        Send(m);
    }

    private void OnRemoteMessage(JsonObject? m)
    {
        if (m == null) return;
        switch ((string?)m["type"])
        {
            case "snapshot":
                m.Remove("commandIcons"); m.Remove("commandIconsSvg");
                bool first;
                lock (_lock) { _state = m; first = _serviceState.Count == 0; }
                ServicesChanged(first);
                break;
            case "patch":
                var key = ((string?)m["path"] ?? "").TrimStart('/');
                if (key.Length == 0) break;
                var v = m["value"];
                m.Remove("value");          // a node can have one parent
                lock (_lock) { if (v == null) _state.Remove(key); else _state[key] = v; }
                if (key == "services") ServicesChanged(first: false);
                break;
            case "result":
                if (m["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var good) && !good)
                    Log.Information("[GSX] GSX refused a command: {Error}", m["error"]?.ToJsonString());
                break;
        }
    }

    // ---- services ------------------------------------------------------------------------

    private static bool Started(int raw) => raw is 4 or 5;   // requested, active

    private static int Raw(JsonObject s) => s["stateRaw"] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    private void ServicesChanged(bool first)
    {
        List<(string id, string name, int before, int raw, string? text)> changes = new();
        lock (_lock)
        {
            if (_state["services"] is not JsonArray services) return;
            foreach (var s in services.OfType<JsonObject>())
            {
                var id = (string?)s["id"];
                if (id == null) continue;
                var raw = Raw(s);
                _serviceState.TryGetValue(id, out var before);
                _serviceState[id] = raw;
                if (!first && raw != before) changes.Add((id, (string?)s["displayName"] ?? id, before, raw, (string?)s["stateText"]));
            }
        }
        foreach (var c in changes)
        {
            Log.Information("[GSX] {Service}: {Before} -> {After} ({Text})", c.id, c.before, c.raw, c.text);
            if (c.raw == 6 && Started(c.before) && Completable(c.id))
            {
                lock (_lock) _done.Add(c.id);
                if (!(_causedByOther.TryGetValue(c.id + DoneSuffix, out var u) && Now < u)) OnLocalDone(c.id, c.name);
                continue;
            }
            if (c.id == "Departure" && Started(c.raw)) lock (_lock) _done.Clear();   // next turnaround
            if (!Started(c.raw) || Started(c.before)) continue;
            // Started here because the other pilot asked: not sent back.
            if (_causedByOther.TryGetValue(c.id, out var until) && Now < until) continue;
            OnLocalService(c.id, c.name);
        }
    }

    private void OnLocalService(string id, string name)
    {
        if (!Enabled) return;
        if (id == "Departure" && !_settings.GsxPushback) { Say($"{name} started (pushback is not shared)"); return; }
        if (_peers == 0) { Say($"{name} started (no other pilot connected)"); return; }
        try { _net.SendAll(new GsxService(id)); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the service"); return; }
        Log.Information("[GSX] Sent service {Service}", id);
        Say($"Sent: {name}");
    }

    private void OnLocalDone(string id, string name)
    {
        if (!Enabled || _peers == 0) return;
        try { _net.SendAll(new GsxService(id + DoneSuffix)); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the completion"); return; }
        Log.Information("[GSX] Sent completion of {Service}", id);
        Say($"Sent: {name} completed");
    }

    /// <summary>Services running here, for a pilot who just connected. Pushback and services the
    /// other pilot started are left out; their side starts each only if it is still available there.</summary>
    private void SendRunning()
    {
        if (!Enabled || _peers == 0) return;
        List<(string id, string name)> running = new();
        lock (_lock)
        {
            if (_state["services"] is not JsonArray services) return;
            foreach (var s in services.OfType<JsonObject>())
            {
                var id = (string?)s["id"];
                if (id == null || !Started(Raw(s))) continue;
                if (id == "Departure") continue;     // a pushback is never started late
                running.Add((id, (string?)s["displayName"] ?? id));
            }
        }
        foreach (var (id, name) in running)
        {
            try { _net.SendAll(new GsxService(id)); }
            catch (Exception e) { Log.Error(e, "[GSX] Could not send the service"); return; }
            Log.Information("[GSX] Sent running service {Service} to the pilot who joined", id);
        }
        string[] done;
        lock (_lock) done = _done.ToArray();
        foreach (var id in done)
        {
            try { _net.SendAll(new GsxService(id + DoneSuffix)); }
            catch (Exception e) { Log.Error(e, "[GSX] Could not send the completion"); return; }
            Log.Information("[GSX] Sent completed service {Service} to the pilot who joined", id);
        }
        if (running.Count + done.Length > 0)
            Say($"Sent {running.Count} running and {done.Length} completed service(s) to the pilot who joined");
    }

    private void OnRemoteService(GsxService msg)
    {
        if (msg.Id.EndsWith(DoneSuffix, StringComparison.Ordinal)) { OnRemoteDone(msg.Id[..^DoneSuffix.Length]); return; }
        Log.Information("[GSX] Other pilot started {Service}", msg.Id);
        if (!Enabled) { Say($"Other pilot started {msg.Id} (sharing is off here)"); return; }
        if (msg.Id == "Departure" && !_settings.GsxPushback) { Say("Other pilot started the pushback (not shared)"); return; }
        _causedByOther[msg.Id] = Now + (long)EchoWindow.TotalMilliseconds;

        // Give this PC's own request a moment (the tablet sync may be asking for it right now).
        Task.Delay(FollowDelay, _cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            JsonObject? s;
            lock (_lock)
                s = (_state["services"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == msg.Id)?.DeepClone() as JsonObject;
            var name = (string?)s?["displayName"] ?? msg.Id;
            if (s == null) { Say($"Could not follow {name}: GSX does not offer it here"); return; }
            var raw = Raw(s);
            var canTrigger = s["canTrigger"] is JsonValue c && c.TryGetValue<bool>(out var b) && b;
            if (raw != 1 || !canTrigger)
            {
                Say($"{name}: already {(string?)s["state"] ?? raw.ToString()} here");
                Log.Information("[GSX] Not triggering {Service}: {State} ({Text})", msg.Id, raw, (string?)s["stateText"]);
                return;
            }
            Command("service.trigger", new JsonObject { ["service"] = msg.Id });
            Log.Information("[GSX] Triggered {Service} for the other pilot", msg.Id);
            Say($"Followed: {name}");
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// The other pilot's GSX finished a service: this one finishes it too, the way a pilot would: the
    /// service's line in the GSX menu (service.trigger on a running service opens it), then
    /// "Complete now". A service not started here yet (a pilot who joined late) is started first.
    /// </summary>
    private void OnRemoteDone(string id)
    {
        Log.Information("[GSX] Other pilot's {Service} completed", id);
        if (!Enabled || !Completable(id)) return;
        _causedByOther[id + DoneSuffix] = Now + (long)EchoWindow.TotalMilliseconds;
        _causedByOther[id] = Now + (long)EchoWindow.TotalMilliseconds;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(FollowDelay, _cts.Token);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var (raw, canTrigger, name) = ServiceNow(id);
                    if (raw == 6 || raw == 3) { Log.Information("[GSX] {Service} already done here", id); return; }
                    if (raw == 1 && canTrigger)
                    {
                        // Not started here: start it, and complete it once it runs.
                        Command("service.trigger", new JsonObject { ["service"] = id });
                        Log.Information("[GSX] Started {Service} to complete it", id);
                        await Task.Delay(TimeSpan.FromSeconds(8), _cts.Token);
                        continue;
                    }
                    if (!Started(raw)) { Log.Information("[GSX] Can't complete {Service} here: state {State}", id, raw); return; }
                    lock (_lock) _pendingPicks.Add((new GsxPick(CompleteTitle, CompleteLine), Now + 10_000));
                    Command("service.trigger", new JsonObject { ["service"] = id });
                    Log.Information("[GSX] Completing {Service} for the other pilot", id);
                    await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token);
                    if (ServiceNow(id).raw is 6 or 1) { Say($"Completed with the other pilot: {name}"); return; }
                }
                Say($"Could not complete {id} here: finish it in the GSX menu");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Warning(e, "[GSX] Completing {Service} failed", id); }
        });
    }

    private (int raw, bool canTrigger, string name) ServiceNow(string id)
    {
        lock (_lock)
        {
            var s = (_state["services"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
            if (s == null) return (-1, false, id);
            return (Raw(s), s["canTrigger"] is JsonValue c && c.TryGetValue<bool>(out var b) && b, (string?)s["displayName"] ?? id);
        }
    }

    // =====================================================================================
    // Menu questions
    // =====================================================================================

    private static string? FindMenuFile()
    {
        string? root = null;
        try
        {
            root = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\FSDreamTeam")?.GetValue("root") as string
                   ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\FSDreamTeam")?.GetValue("root") as string;
        }
        catch (Exception e) { Log.Warning(e, "[GSX] Could not read the GSX folder from the registry"); }
        foreach (var r in new[] { root, @"C:\Program Files (x86)\Addon Manager" })
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            var p = Path.Combine(r, "MSFS", "fsdreamteam-gsx-pro", "html_ui", "InGamePanels", "FSDT_GSX_Panel", "menu");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private void ReadMenu()
    {
        try
        {
            var t = File.GetLastWriteTimeUtc(_menuPath!);
            if (t == _seenWrite) return;
            string text;
            using (var fs = new FileStream(_menuPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                text = sr.ReadToEnd();
            _seenWrite = t;
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            if (lines.Count == 0) return;
            lock (_lock) { _previous = _menu; _menu = new Menu(lines[0], lines.Skip(1).ToArray(), DateTime.UtcNow); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>A line picked in this PC's GSX menu (by hand, in the toolbar menu).</summary>
    private void OnLocalChoice(int index)
    {
        if (index < 0) return;
        if (Now < _ownPickUntil) return;           // our own pick for the other pilot
        if (!Enabled) return;
        Menu? m;
        lock (_lock) m = _menu != null && (DateTime.UtcNow - _menu.Written).TotalMilliseconds < 30 ? _previous : _menu;
        if (m == null || index >= m.Lines.Length) return;
        var pick = new GsxPick(m.Title, m.Lines[index]);
        if (IsPushback(pick) && !_settings.GsxPushback) return;
        Log.Information("[GSX] Picked '{Line}' in '{Title}'", pick.Line, pick.Title);
        if (_peers == 0) { Say($"Picked: {Clean(pick.Line)} (no other pilot connected)"); return; }
        try { _net.SendAll(pick); }
        catch (Exception e) { Log.Error(e, "[GSX] Could not send the pick"); }
    }

    private void OnRemotePick(GsxPick pick)
    {
        Log.Information("[GSX] Other pilot picked '{Line}' in '{Title}'", pick.Line, pick.Title);
        if (!Enabled) return;
        if (IsPushback(pick) && !_settings.GsxPushback) return;
        lock (_lock) _pendingPicks.Add((pick, Now + (long)PickWait.TotalMilliseconds));
        TryPendingPicks();
    }

    /// <summary>Picks waiting for the same menu to be on screen here (never opened for them).</summary>
    private void TryPendingPicks()
    {
        GsxPick? doPick = null;
        int index = -1;
        lock (_lock)
        {
            if (_pendingPicks.Count == 0) return;
            _pendingPicks.RemoveAll(p =>
            {
                if (Now < p.until) return false;
                Log.Information("[GSX] Dropped '{Line}': menu '{Title}' did not show here", p.pick.Line, p.pick.Title);
                return true;
            });
            if (_pendingPicks.Count == 0) return;
            if (_state["menuShown"] is not JsonValue shown || !shown.TryGetValue<bool>(out var isShown) || !isShown) return;
            var title = (string?)_state["menu"]?["title"] ?? "";
            var entries = (_state["menu"]?["entries"] as JsonArray)?.Select(e => (string?)e ?? "").ToArray() ?? [];
            for (int i = 0; i < _pendingPicks.Count; i++)
            {
                var p = _pendingPicks[i].pick;
                if (!Same(title, p.Title)) continue;
                index = Array.FindIndex(entries, l => Same(l, p.Line));
                _pendingPicks.RemoveAt(i);
                if (index < 0) Log.Information("[GSX] '{Line}' not in '{Title}' here", p.Line, title);
                else doPick = p;
                break;
            }
        }
        if (doPick is not { } pk) return;
        _ownPickUntil = Now + 1500;
        Command("menu.pick", new JsonObject { ["index"] = index });
        Log.Information("[GSX] Answered '{Line}' in '{Title}' for the other pilot", pk.Line, pk.Title);
        Say($"Answered: {Clean(pk.Line)}");
    }

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static string Norm(string s) => Spaces.Replace(s, " ").Trim();
    private static bool Same(string a, string b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
    private static string Clean(string s) => Norm(s).TrimEnd('▶', ' ');
    private static bool IsPushback(GsxPick p) =>
        p.Title.Contains("push", StringComparison.OrdinalIgnoreCase) || p.Line.Contains("push", StringComparison.OrdinalIgnoreCase);

    private void Say(string s)
    {
        LastStatus = s;
        Status?.Invoke(s);
    }
}

/// <summary>A line picked in a GSX menu: the menu's title and the line's text.</summary>
public readonly record struct GsxPick(string Title, string Line)
{
    public sealed class Codec : IPacketCodec<GsxPick>
    {
        public void Encode(GsxPick p, BinaryWriter bw) { bw.Write(p.Title); bw.Write(p.Line); }
        public GsxPick Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
    }
}

/// <summary>A GSX service that started on the other PC (GSX's service id, e.g. "Boarding").</summary>
public readonly record struct GsxService(string Id)
{
    public sealed class Codec : IPacketCodec<GsxService>
    {
        public void Encode(GsxService p, BinaryWriter bw) => bw.Write(p.Id);
        public GsxService Decode(BinaryReader br) => new(br.ReadString());
    }
}
