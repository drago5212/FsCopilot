// A350Keys: carries A350 FMS typing through FS Copilot's click queue, in order with the clicks.
//  * Real keyboard: read through Windows raw input, which only listens and never takes a key away.
//    Keys are used only while an A350 field is taking input AND the simulator is the front window.
//  * Cockpit keyboard: the INI_MCDU key variables, seen going to 1.
//  * Other pilot's keys: pressed here through the same variables when a display page asks for it.
//  * Dual input (Dual.cs): both pilots fly together; the seat follows the iniBuilds tablet's preferred seat.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

static class App
{
    public const int Port = 9040;
    // The order is the wire format: both pilots need the same version. Only add at the end.
    public static readonly string[] Keys = ("0 1 2 3 4 5 6 7 8 9 A B C D E F G H I J K L M N O P Q R S T U V W X Y Z " +
        "SPACE BACKSPACE CLR ENTER ESC UP DOWN LEFT RIGHT PLUS MINUS SLASH DECIMAL " +
        "ATC CL_MENU DEST DIR_TO FPLAN INIT KBD MAILBOX MFD ND NOTEPAD OIS PERF RADNAV SEC SURV").Split(' ');
    static readonly StreamWriter file = new(Path.Combine(AppContext.BaseDirectory, "A350Keys.log"), false) { AutoFlush = true };
    public static void Log(string s) { var l = DateTime.Now.ToString("HH:mm:ss.fff ") + s; lock (file) { Console.WriteLine(l); file.WriteLine(l); } }

    static int FromVk(int vk) => vk switch
    {
        >= 0x30 and <= 0x39 => vk - 0x30,
        >= 0x41 and <= 0x5A => vk - 0x41 + 10,
        >= 0x60 and <= 0x69 => vk - 0x60,
        0x20 => Ix("SPACE"), 0x08 => Ix("BACKSPACE"), 0x2E => Ix("CLR"), 0x0D => Ix("ENTER"), 0x1B => Ix("ESC"),
        0x26 => Ix("UP"), 0x28 => Ix("DOWN"), 0x6B or 0xBB => Ix("PLUS"), 0x6D or 0xBD => Ix("MINUS"),
        0x6F or 0xBF => Ix("SLASH"), 0x6E or 0xBE => Ix("DECIMAL"), _ => -1
    };
    static int Ix(string n) => Array.IndexOf(Keys, n);
    /* The A380 may also press the cockpit key for a key typed on the real keyboard: that one was sent already. */
    static readonly List<(int side, int key, long at)> _typed = new();
    static bool JustTyped(int side, int key)
    {
        lock (_typed)
        {
            _typed.RemoveAll(t => Environment.TickCount64 - t.at > 400);
            int i = _typed.FindIndex(t => t.side == side && t.key == key);
            if (i < 0) return false;
            _typed.RemoveAt(i); return true;
        }
    }

    /* A key the real keyboard can send. On the A380 these travel through the mailbox; the page keys are in the profile. */
    public static bool Typable(int key) => key is >= 0 and < 36 || Keys[key] is "SPACE" or "BACKSPACE" or "CLR" or "ENTER" or "ESC" or "UP" or "DOWN" or "PLUS" or "MINUS" or "SLASH" or "DECIMAL";
    public static string AircraftKey(int key, bool a380) => a380 && Keys[key] == "DECIMAL" ? "DOT" : Keys[key];

    static string IniPath => Path.Combine(AppContext.BaseDirectory, "A350Keys.ini");
    static string? IniValue(string key) => !File.Exists(IniPath) ? null : File.ReadAllLines(IniPath)
        .Where(l => l.Trim().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)).Select(l => l.Split('=', 2)[1].Trim()).LastOrDefault();
    static void IniSave(string key, string value)
    {
        var lines = File.Exists(IniPath) ? File.ReadAllLines(IniPath).Where(l => !l.Trim().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)).ToList() : new List<string>();
        lines.Add($"{key}={value}");
        File.WriteAllLines(IniPath, lines);
    }

    /* How long the takeover button must be held for priority: TakeoverHold=seconds in A350Keys.ini (default 1). */
    static double TakeoverHold() =>
        double.TryParse(IniValue("TakeoverHold"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 1.0;

    /* A forced seat for dual input: --seat cpt|fo|off, else A350Keys.ini (Seat=CPT, Seat=FO or Seat=OFF).
       None: the seat follows the iniBuilds tablet's preferred seat. */
    static string? Seat(string[] args)
    {
        static string? Norm(string? s) => s?.Trim().ToUpperInvariant() switch { "CPT" or "C" or "CAPTAIN" => "CPT", "FO" or "F" => "FO", "OFF" or "N" => "OFF", _ => null };
        int i = Array.IndexOf(args, "--seat");
        if (i >= 0 && i + 1 < args.Length) return Norm(args[i + 1]);
        var ini = Path.Combine(AppContext.BaseDirectory, "A350Keys.ini");
        if (File.Exists(ini))
            foreach (var l in File.ReadAllLines(ini))
                if (l.Trim().StartsWith("Seat=", StringComparison.OrdinalIgnoreCase)) return Norm(l.Split('=', 2)[1]);
        return null;
    }

    static void LogSettings() => Log($"settings: typing {(Settings.Typing ? "on" : "off")}, dual input {(Settings.Dual ? "on" : "off")}, seat {Settings.Seat ?? "from the tablet"}, " +
        $"hold {Settings.TakeoverHold:0.#} s, sticks drawn {(Settings.DrawSticks ? "yes" : "no")}, callouts {(Settings.Callouts ? "on" : "off")}");

    static void Main(string[] args)
    {
        using var one = new Mutex(true, "A350Keys.single", out bool first);
        if (!first) { Console.WriteLine("A350Keys is already running."); return; }
        bool test = args.Contains("--test");
        Console.Title = "A350 Keys";
        Log("A350 Keys started" + (test ? " (TEST, no simulator)" : ""));
        ISim sim = test ? new FakeSim() : new RealSim();
        var srv = new Server(sim, test);
        sim.CockpitKey = (side, key) =>
        {
            if (Aircraft.IsA380)
            {
                if (!Typable(key) || JustTyped(side, key)) return;
                if (!srv.HasDisplay) { sim.Mail(side, key); return; }
            }
            srv.Local(side, key, "cockpit");
        };
        srv.Start();
        if (test) { Thread.Sleep(Timeout.Infinite); return; }
        Settings.Load();
        // --seat cpt|fo|off still works, for this run only.
        int si = Array.IndexOf(args, "--seat");
        if (si >= 0 && si + 1 < args.Length)
            switch (args[si + 1].ToUpperInvariant()) { case "CPT": Settings.Seat = "CPT"; break; case "FO": Settings.Seat = "FO"; break; case "OFF": Settings.Dual = false; break; }
        LogSettings();
        new Thread(() =>
        {
            // FS Copilot's A350 window edits A350Keys.ini: read it again whenever it changes.
            var ini = Path.Combine(AppContext.BaseDirectory, "A350Keys.ini");
            DateTime seen = File.Exists(ini) ? File.GetLastWriteTimeUtc(ini) : default;
            while (true)
            {
                Thread.Sleep(500);
                var t = File.Exists(ini) ? File.GetLastWriteTimeUtc(ini) : default;
                if (t == seen) continue;
                seen = t;
                try { Settings.Load(); LogSettings(); } catch (IOException) { seen = default; }   // being written: try again
            }
        }) { IsBackground = true, Name = "settings" }.Start();
        Aircraft.Watch();
        new Dual();
        RawKeys.Run(vk =>
        {
            if (!Settings.Typing || !RawKeys.SimInFront()) return;
            int key = FromVk(vk);
            if (key < 0) return;
            // Typing into a tablet field goes to that tablet, never to the cockpit keyboard.
            if (srv.TabletTyping) { srv.Tablet(key); return; }
            int side = sim.FieldSide;
            if (side == 0) return;
            if (Aircraft.IsA380)
            {
                lock (_typed) _typed.Add((side, key, Environment.TickCount64));
                // No display in the click queue: the key goes through the mailbox.
                if (!srv.HasDisplay) { sim.Mail(side, key); return; }
            }
            if (srv.TabletFocused) { Log($"key {Keys[key]} not shared: a tablet or OIS was clicked last but none of its fields is open"); return; }
            srv.Local(side, key, "keyboard");
        });
    }
}

interface ISim { void Mail(int side, int key) { } int FieldSide { get; } Action<int, int>? CockpitKey { set; } Task<bool> Press(int side, int key); }

sealed class FakeSim : ISim
{
    public int FieldSide => 1;
    public Action<int, int>? CockpitKey { get; set; }
    public readonly List<string> Pressed = new();
    public async Task<bool> Press(int side, int key) { await Task.Delay(100); App.Log($"pressed {side} {App.Keys[key]}"); return true; }
}

/* All SimConnect calls happen on one thread. */
sealed class RealSim : ISim
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_AddToDataDefinition(IntPtr h, uint def, string name, string unit, uint type, float eps, uint id);
    [DllImport(D)] static extern int SimConnect_RequestDataOnSimObject(IntPtr h, uint req, uint def, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetDataOnSimObject(IntPtr h, uint def, uint obj, uint flags, uint count, uint size, ref double v);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);

    sealed class Job { public int Var; public TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously); public int Stage, Frame; public long At; }
    readonly ConcurrentQueue<Job> _jobs = new();
    volatile int _field; volatile bool _live;
    public int FieldSide => _field;
    public Action<int, int>? CockpitKey { get; set; }
    static int N => App.Keys.Length;

    public RealSim() { new Thread(Loop) { IsBackground = true, Name = "sim" }.Start(); }

    public Task<bool> Press(int side, int key)
    {
        if (!_live) return Task.FromResult(false);
        var j = new Job { Var = (side - 1) * N + key }; _jobs.Enqueue(j); return j.Done.Task;
    }

    /* The A380's mailbox: four values per pilot, L:A350K_KEYS_CPT_0..3 and L:A350K_KEYS_FO_0..3, shared by the
       profile. A key is number * 10000 + side * 100 + key, in the next slot, and the slot goes back to 0 after
       MailMs, so a value sent again when a pilot joins is never an old key. The other PC presses it. */
    const int Slots = 4; const long MailMs = 1500;
    readonly ConcurrentQueue<int> _mail = new();
    public void Mail(int side, int key) { _mail.Enqueue(side * 100 + key); App.Log($"key {App.Keys[key]} side {side} typed here, sent to the other pilot"); }

    void Loop()
    {
        while (true)
        {
            if (!Aircraft.HasDual) { Thread.Sleep(500); continue; }
            IntPtr h = IntPtr.Zero;
            try { if (SimConnect_Open(out h, "A350 Keys", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0) Session(h); }
            catch (Exception e) { App.Log("simulator link error: " + e.Message); }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            if (_live) App.Log("simulator disconnected");
            _live = false; _field = 0;
            while (_jobs.TryDequeue(out var j)) j.Done.TrySetResult(false);
            if (_stalled) { _stalled = false; continue; }
            Thread.Sleep(3000);
        }
    }

    /* No sim data this long: the simulator crashed or reloaded the flight without closing this link. A dead link
       never says so, and every key would fail until A350Keys was restarted, so connect again (as Dual.cs does). */
    const long StallMs = 3000;
    bool _stalled, _stallSaid;

    unsafe void Session(IntPtr h)
    {
        int n = 2 * N; bool a380 = Aircraft.IsA380;
        for (int i = 0; i < n; i++)
        {
            string v = $"L:INI_MCDU{i / N + 1}_{App.AircraftKey(i % N, a380)}";
            SimConnect_AddToDataDefinition(h, 1, v, "Number", 4, 0, uint.MaxValue);
            SimConnect_AddToDataDefinition(h, (uint)(100 + i), v, "Number", 4, 0, uint.MaxValue);
        }
        for (int s = 1; s <= 2; s++) SimConnect_AddToDataDefinition(h, 1, $"L:INI_FMC{s}_KEY_INPUT", "Number", 4, 0, uint.MaxValue);
        if (a380)
            for (int i = 0; i < 2 * Slots; i++)
            {
                string v = $"L:A350K_KEYS_{(i < Slots ? "CPT" : "FO")}_{i % Slots}";
                SimConnect_AddToDataDefinition(h, 1, v, "Number", 4, 0, uint.MaxValue);
                SimConnect_AddToDataDefinition(h, (uint)(400 + i), v, "Number", 4, 0, uint.MaxValue);
            }
        void Post(int i, double v) => SimConnect_SetDataOnSimObject(h, (uint)(400 + i), 0, 0, 0, 8, ref v);
        var box = new double[2 * Slots]; var clearAt = new long[2 * Slots]; int slot = 0, number = Environment.TickCount & 0xFFF;
        while (_mail.TryDequeue(out _)) { }
        SimConnect_RequestDataOnSimObject(h, 1, 1, 0, 3, 0, 0, 0, 0);
        var old = new double[n]; bool have = false; var own = new bool[n]; int frame = 0; Job? cur = null; long alive = Environment.TickCount64;
        void Set(int i, double v) => SimConnect_SetDataOnSimObject(h, (uint)(100 + i), 0, 0, 0, 8, ref v);
        while (true)
        {
            if (!Aircraft.HasDual || Aircraft.IsA380 != a380) { cur?.Done.TrySetResult(false); return; }
            if (Environment.TickCount64 - alive > StallMs)
            {
                if (!_stallSaid) { _stallSaid = true; App.Log("keys: no data from the simulator for 3 s, connecting again"); }
                cur?.Done.TrySetResult(false); _stalled = true; return;
            }
            if (SimConnect_GetNextDispatch(h, out var p, out _) == 0)
            {
                uint id = ((uint*)p)[2];
                if (id == 3) { cur?.Done.TrySetResult(false); return; }   // simulator quit
                if (id == 1) App.Log($"simulator rejected a request (code {((uint*)p)[3]})");
                if (id != 8) continue;
                var d = (double*)((byte*)p + 40); frame++; alive = Environment.TickCount64;
                if (!_live) { _live = true; _stallSaid = false; App.Log("connected to the simulator"); }
                for (int i = 0; i < n; i++)
                {
                    // A key this program pressed is the other pilot's: sending it back would double it.
                    if (have && d[i] == 1 && old[i] != 1 && !own[i]) CockpitKey?.Invoke(i / N + 1, i % N);
                    if (d[i] == 0 && own[i] && (cur == null || cur.Var != i)) own[i] = false;
                    old[i] = d[i];
                }
                if (a380)
                {
                    int from = Dual.IsFo ? 0 : Slots;   // the other pilot's slots
                    var got = new List<int>();
                    for (int i = 0; i < 2 * Slots; i++)
                    {
                        double m = d[n + 2 + i];
                        if (have && m != box[i] && m > 0 && i >= from && i < from + Slots) got.Add((int)m);
                        box[i] = m;
                    }
                    foreach (int m in got.OrderBy(x => x))
                    {
                        int side = m / 100 % 100, key = m % 100;
                        if (side is not (1 or 2) || key >= N) continue;
                        App.Log($"other pilot's key {App.Keys[key]} side {side}: pressing");
                        _jobs.Enqueue(new Job { Var = (side - 1) * N + key });
                    }
                }
                have = true;
                int f = d[n] == 1 ? 1 : d[n + 1] == 1 ? 2 : 0;
                if (f != _field) { _field = f; App.Log(f == 0 ? "field closed" : $"field active, side {f}"); }
            }
            else Thread.Sleep(2);
            if (a380)
            {
                long now = Environment.TickCount64; int mine = Dual.IsFo ? Slots : 0;
                if (_mail.TryDequeue(out int k))
                {
                    number = number % 9000 + 1; int i = mine + slot; slot = (slot + 1) % Slots;
                    Post(i, number * 10000.0 + k); clearAt[i] = now + MailMs;
                }
                for (int i = 0; i < 2 * Slots; i++) if (clearAt[i] != 0 && now >= clearAt[i]) { clearAt[i] = 0; Post(i, 0); }
            }
            if (cur == null && _jobs.TryDequeue(out cur)) { own[cur.Var] = true; Set(cur.Var, 1); cur.Stage = 1; cur.Frame = frame; cur.At = Environment.TickCount64; }
            // Pressed and released for at least 3 frames each, so the aircraft's own loop cannot miss either.
            if (cur != null && frame - cur.Frame >= 3 && Environment.TickCount64 - cur.At >= 60)
            {
                if (cur.Stage == 1) { Set(cur.Var, 0); cur.Stage = 2; cur.Frame = frame; cur.At = Environment.TickCount64; }
                else { own[cur.Var] = false; cur.Done.TrySetResult(true); cur = null; }
            }
            if (cur != null && Environment.TickCount64 - cur.At > 2000) { Set(cur.Var, 0); App.Log("a key could not be pressed: simulator paused?"); cur.Done.TrySetResult(false); cur = null; }
        }
    }
}

/* Local link to the display pages. Only the simulator's own pages may connect: a website must not read keys. */
sealed class Server
{
    sealed class Page
    {
        public required WebSocket Ws; public string Key = ""; public bool Field;
        public readonly Channel<string> Out = Channel.CreateUnbounded<string>();
        // Tablets (iniEfbA350V2_*) and OIS screens (iniEfbA350|cpt, |fo): pages with their own text fields.
        public bool Tablet => Key.StartsWith("iniEfbA350", StringComparison.Ordinal) || Key.StartsWith("iniEfbA380", StringComparison.Ordinal);
    }
    readonly ISim _sim; readonly bool _test; readonly List<Page> _pages = new(); Page? _focus, _cockpit; int _n;
    public Server(ISim sim, bool test) { _sim = sim; _test = test; }

    public void Start()
    {
        var l = new TcpListener(IPAddress.Loopback, App.Port); l.Start(); App.Log("waiting for the displays on port " + App.Port);
        _ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(c)); } });
    }

    // "iniEfbA350V2_1|Index=1&livery" -> "iniEfbA350V2_1"; "iniEfbA350|cpt&livery" -> "iniEfbA350|cpt"
    static string Short(string k) => k.Split('&')[0].Replace("|Index=1", "").Replace("|Index=2", "");
    /* A cockpit display is in the click queue (tablets do not count). */
    public bool HasDisplay { get { lock (_pages) return _pages.Any(x => x.Key != "" && !x.Tablet); } }
    public bool TabletFocused { get { lock (_pages) return _focus?.Tablet == true; } }
    public bool TabletTyping { get { lock (_pages) return _focus is { Tablet: true, Field: true }; } }

    /* A key typed into a tablet field joins that tablet's queue, behind the click that opened the field. */
    public void Tablet(int key)
    {
        lock (_pages)
        {
            var p = _focus;
            if (p is not { Tablet: true }) return;
            App.Log($"#{++_n} text key {App.Keys[key]} -> {Short(p.Key)}");
            p.Out.Writer.TryWrite(JsonSerializer.Serialize(new { t = "key", side = 0, key }));
        }
    }

    /* A cockpit key goes to the display clicked last, so it joins that display's queue behind the click.
     * Never to a tablet: the other side must press it on the cockpit keyboard. */
    public void Local(int side, int key, string from)
    {
        lock (_pages)
        {
            var p = _focus is { Tablet: false } ? _focus : _cockpit
                ?? _pages.Where(x => x.Key != "" && !x.Tablet).OrderBy(x => x.Key, StringComparer.Ordinal).FirstOrDefault();
            App.Log($"#{++_n} {from} key {App.Keys[key]} side {side} -> {p?.Key ?? "NO DISPLAY CONNECTED, not sent"}");
            p?.Out.Writer.TryWrite(JsonSerializer.Serialize(new { t = "key", side, key }));
        }
    }

    async Task Serve(TcpClient c)
    {
        Page? page = null;
        try
        {
            using var _ = c; c.NoDelay = true; var s = c.GetStream();
            var head = new StringBuilder(); var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n")) { if (head.Length > 8192 || await s.ReadAsync(one) == 0) return; head.Append((char)one[0]); }
            var h = head.ToString().Split("\r\n").Skip(1).Select(x => x.Split(':', 2)).Where(x => x.Length == 2).GroupBy(x => x[0].Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());
            h.TryGetValue("origin", out var origin);
            bool ok = origin == null || origin.StartsWith("coui://", StringComparison.OrdinalIgnoreCase) || (_test && origin.StartsWith("http://127.0.0.1:"));
            if (!ok || !h.TryGetValue("sec-websocket-key", out var wk))
            { App.Log("refused a connection from " + origin); await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")); return; }
            var acc = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wk + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acc}\r\n\r\n"));
            var ws = WebSocket.CreateFromStream(s, true, null, TimeSpan.FromSeconds(15));
            page = new Page { Ws = ws }; lock (_pages) _pages.Add(page);
            var pump = Task.Run(async () => { await foreach (var m in page.Out.Reader.ReadAllAsync()) await ws.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, default); });
            var buf = new byte[4096];
            while (true)
            {
                var r = await ws.ReceiveAsync(buf.AsMemory(), default); if (r.MessageType == WebSocketMessageType.Close || !r.EndOfMessage) return;
                using var j = JsonDocument.Parse(buf.AsMemory(0, r.Count)); var m = j.RootElement; var t = m.GetProperty("t").GetString();
                if (t == "page") { page.Key = m.GetProperty("key").GetString() ?? ""; App.Log("display connected: " + page.Key); }
                else if (t == "focus") lock (_pages) { _focus = page; if (!page.Tablet) _cockpit = page; }
                else if (t == "field")
                {
                    bool on = m.GetProperty("on").GetBoolean();
                    if (on != page.Field) { page.Field = on; App.Log($"text field {(on ? "open" : "closed")} on {Short(page.Key)}"); }
                }
                else if (t == "press")
                {
                    int side = m.GetProperty("side").GetInt32(), key = m.GetProperty("key").GetInt32(), id = m.GetProperty("id").GetInt32();
                    bool done = side is 1 or 2 && key >= 0 && key < App.Keys.Length && await _sim.Press(side, key);
                    App.Log($"other pilot's key {(key >= 0 && key < App.Keys.Length ? App.Keys[key] : "?")} side {side} on {page.Key}: {(done ? "pressed" : "FAILED")}");
                    page.Out.Writer.TryWrite(JsonSerializer.Serialize(new { t = "done", id, ok = done }));
                }
            }
        }
        catch (Exception e) when (e is IOException or WebSocketException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        finally { if (page != null) { page.Out.Writer.TryComplete(); lock (_pages) { _pages.Remove(page); if (_focus == page) _focus = null; if (_cockpit == page) _cockpit = null; } App.Log("display gone: " + page.Key); } }
    }
}

static unsafe class RawKeys
{
    delegate IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WNDCLASS { public uint style; public IntPtr proc; public int a, b; public IntPtr inst, icon, cur, bg; public string? menu; public string name; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public uint t; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct RID { public ushort page, usage; public uint flags; public IntPtr target; }
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASS c);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowExW(uint ex, string c, string n, uint s, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32", SetLastError = true)] static extern bool RegisterRawInputDevices(RID* d, uint n, uint size);
    [DllImport("user32")] static extern uint GetRawInputData(IntPtr h, uint cmd, void* data, ref uint size, uint head);
    [DllImport("user32")] static extern int GetMessageW(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32")] static extern IntPtr DispatchMessageW(ref MSG m);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? n);

    static Proc? _proc; static uint _pid; static bool _isSim;
    public static bool SimInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        if (pid != _pid) { _pid = pid; try { using var p = Process.GetProcessById((int)pid); _isSim = p.ProcessName.StartsWith("FlightSimulator", StringComparison.OrdinalIgnoreCase); } catch { _isSim = false; } }
        return _isSim;
    }

    public static void Run(Action<int> down)
    {
        _proc = (h, m, w, l) =>
        {
            if (m == 0xFF)   // WM_INPUT
            {
                byte* b = stackalloc byte[64]; uint size = 64;
                if (GetRawInputData(l, 0x10000003, b, ref size, 24) is not (0 or uint.MaxValue) && *(uint*)b == 1)
                { ushort flags = *(ushort*)(b + 26), vk = *(ushort*)(b + 30); if ((flags & 1) == 0 && vk < 255) down(vk); }
            }
            return DefWindowProcW(h, m, w, l);
        };
        var c = new WNDCLASS { proc = Marshal.GetFunctionPointerForDelegate(_proc), inst = GetModuleHandleW(null), name = "A350Keys" };
        RegisterClassW(ref c);
        var wnd = CreateWindowExW(0, c.name, c.name, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, c.inst, IntPtr.Zero);
        var rid = new RID { page = 1, usage = 6, flags = 0x100, target = wnd };   // RIDEV_INPUTSINK: listen only
        if (wnd == IntPtr.Zero || !RegisterRawInputDevices(&rid, 1, (uint)sizeof(RID))) { App.Log("keyboard listener failed, error " + Marshal.GetLastWin32Error()); }
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref msg);
    }
}
