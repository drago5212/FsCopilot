// Dual input: both pilots fly the A350 together, like the real aircraft.
//
//  * Each PC reads its own pilot's stick, rudder pedals, tiller and toe brakes from the sim's axis events
//    (AXIS_ELEVATOR_SET, AXIS_AILERONS_SET, AXIS_RUDDER_SET, AXIS_STEERING_SET, AXIS_LEFT/RIGHT_BRAKE_SET).
//  * It shares them as L:A350K_CPT_... or L:A350K_FO_... values, which FS Copilot carries to the other PC.
//  * Each PC adds the two pilots' inputs, limited to full travel, and sends the sum to its own aircraft.
//    Brakes take the harder of the two, as in the real aircraft.
//    The aircraft cannot be stopped from taking the raw input, so the sum is sent again right after it.
//  * Priority: holding this pilot's sidestick takeover button (the red one, clicked in the cockpit) for
//    TakeoverHold seconds (A350Keys.ini, default 1) gives this side priority and the other stick is ignored;
//    holding it again cancels it, and the other pilot can take it the same way. The sim reports a click
//    only once, so the hold is timed from the mouse button.
//    A short press is only the autopilot disconnect. Shared as L:A350K_PRIO (0 none, 1 captain, 2 FO).
//    The priority lights show it, with "priority left/right". Both sticks moved without priority:
//    "dual input" every 3 s, and the green lights flash. Sound files in Sounds\ are used when present.
//  * If the other pilot's values stop arriving for 1.5 s, their controls count as centred.
//  * Seat: the "preferred seat" of the iniBuilds tablet (L:INI_PREFERRED_SEAT, not shared by FS Copilot),
//    followed live, unless forced with --seat or Seat= in A350Keys.ini.
//  * The aircraft draws only the stick in front of its "preferred seat", from the combined input, and holds
//    the other at centre. A350Keys redraws both every frame instead: each stick shows its own pilot's input.
//    The other pilot's stick is drawn smoothed (it arrives over the network in steps); the input that flies
//    the aircraft is never smoothed: it always uses the other pilot's latest value as it is.
using System.Runtime.InteropServices;

sealed class Dual
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_AddToDataDefinition(IntPtr h, uint def, string name, string unit, uint type, float eps, uint id);
    [DllImport(D)] static extern int SimConnect_RequestDataOnSimObject(IntPtr h, uint req, uint def, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetDataOnSimObject(IntPtr h, uint def, uint obj, uint flags, uint count, uint size, ref double v);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_MapClientEventToSimEvent(IntPtr h, uint ev, string name);
    [DllImport(D)] static extern int SimConnect_AddClientEventToNotificationGroup(IntPtr h, uint group, uint ev, int maskable);
    [DllImport(D)] static extern int SimConnect_SetNotificationGroupPriority(IntPtr h, uint group, uint priority);
    [DllImport(D)] static extern int SimConnect_TransmitClientEvent(IntPtr h, uint obj, uint ev, int data, uint group, uint flags);

    const int Full = 16384;
    const double Deflected = 0.1 * Full;        // a stick counts as moved past 10 % of its travel
    const long StaleMs = 1500, BeatMs = 250, EchoMs = 3000;
    const int EchoTolerance = 3;                 // axis units (of 16384) a sum may change on its way back
    static readonly string[] AxisEvents = { "AXIS_ELEVATOR_SET", "AXIS_AILERONS_SET", "AXIS_RUDDER_SET", "AXIS_STEERING_SET", "AXIS_LEFT_BRAKE_SET", "AXIS_RIGHT_BRAKE_SET" };
    static readonly string[] AxisNames = { "PITCH", "ROLL", "RUDDER", "TILLER", "LBRAKE", "RBRAKE" };
    const int A = 6;                             // axes; 4 and 5 are brakes, released at -16384
    static bool Brake(int a) => a >= 4;
    enum Prio { None, Cpt, Fo }

    static volatile bool _fo;                    // this PC's pilot sits on the right
    public static bool IsFo => _fo;
    static bool? Forced => Settings.Seat switch { "CPT" => false, "FO" => true, _ => null };   // null: follow the tablet
    static double Hold => Settings.TakeoverHold;   // seconds the takeover button must be held
    volatile int _toggle;                        // 1 captain's, 2 first officer's takeover button held long enough
    volatile int _pressed;                       // 1 captain's, 2 first officer's takeover button just clicked here
    string Me => _fo ? "FO" : "CPT";
    string Other => _fo ? "CPT" : "FO";
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    static bool MouseDown => (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;

    public Dual()
    {
        _fo = Forced ?? false;
        new Thread(Loop) { IsBackground = true, Name = "dual input" }.Start();
        new Thread(WatchHold) { IsBackground = true, Name = "takeover button" }.Start();
    }

    /* The sim reports a click on the cockpit's takeover button once, not how long it is held,
       so the hold is timed from the mouse button that clicked it. */
    void WatchHold()
    {
        App.Log($"dual input: priority by holding a sidestick takeover button (the red one; left for the captain, right for the first officer) for {Hold:0.#} s");
        while (true)
        {
            Thread.Sleep(20);
            int side = _pressed; if (side == 0) continue;
            _pressed = 0;
            long down = Environment.TickCount64; bool held = true;
            while (Environment.TickCount64 - down < Hold * 1000)
            {
                if (!MouseDown) { held = false; break; }
                Thread.Sleep(15);
            }
            if (held) _toggle = side; else App.Log($"takeover button released before {Hold:0.#} s");
            while (MouseDown) Thread.Sleep(20);
        }
    }

    void Loop()
    {
        App.Log(Forced == null ? "dual input: the seat follows the tablet's preferred seat (iniBuilds options)"
                               : $"dual input: this PC flies the {(_fo ? "first officer" : "captain")}'s side (set in the A350 settings)");
        bool said = false;
        while (true)
        {
            if (!Aircraft.HasDual) { Thread.Sleep(500); continue; }
            IntPtr h = IntPtr.Zero;
            try { if (SimConnect_Open(out h, "A350 Keys dual input", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0) Session(h); }
            catch (Exception e) { if (!said) App.Log("dual input: simulator link error: " + e.Message); said = true; }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            if (_seatChanged) { _seatChanged = false; continue; }
            Thread.Sleep(3000);
        }
    }

    bool _seatChanged, _seatKnown, _stallSaid;
    const long StallMs = 3000;                   // no sim data this long (a flight reload): connect again

    unsafe void Session(IntPtr h)
    {
        for (uint i = 0; i < AxisEvents.Length; i++)
        {
            SimConnect_MapClientEventToSimEvent(h, 10 + i, AxisEvents[i]);
            SimConnect_AddClientEventToNotificationGroup(h, 1, 10 + i, 0);
        }
        SimConnect_SetNotificationGroupPriority(h, 1, 1);     // highest: the axis events are seen before anyone takes them

        bool a380 = Aircraft.IsA380;
        // Read every sim frame: the other pilot's values, the takeover buttons and the preferred seat.
        string[] read = AxisNames.Select(a => $"L:A350K_{Other}_{a}").Append($"L:A350K_{Other}_BEAT")
            .Append("L:A350K_PRIO").Append("L:INI_PREFERRED_SEAT")
            // The A380 has one signal for both red buttons. The second name is never set: it keeps the places the same.
            .Append(a380 ? "L:AUTOPILOT_OFF_REQ" : "L:A35V2_PRESS_SIDE_STICK_DISCO_CPT").Append(a380 ? "L:A350K_UNUSED" : "L:A35V2_PRESS_SIDE_STICK_DISCO_FO").ToArray();
        foreach (var v in read) SimConnect_AddToDataDefinition(h, 1, v, "Number", 4, 0, uint.MaxValue);
        SimConnect_RequestDataOnSimObject(h, 1, 1, 0, 3, 0, 0, 0, 0);
        // One definition per written value.
        string[] write = AxisNames.Select(a => $"L:A350K_{Me}_{a}").Append($"L:A350K_{Me}_BEAT")
            .Append("L:INI_CPT_PRIORITY_UPPER_LIGHT").Append("L:INI_CPT_PRIORITY_LOWER_LIGHT")
            .Append("L:INI_FO_PRIORITY_UPPER_LIGHT").Append("L:INI_FO_PRIORITY_LOWER_LIGHT").Append("L:INI_PREFERRED_SEAT").Append("L:A350K_PRIO")
            .Append("L:INI_SIDESTICK1_POSITION_X_ANIMATION").Append("L:INI_SIDESTICK1_POSITION_Y_ANIMATION")
            .Append("L:INI_SIDESTICK2_POSITION_X_ANIMATION").Append("L:INI_SIDESTICK2_POSITION_Y_ANIMATION").ToArray();
        for (int i = 0; i < write.Length; i++) SimConnect_AddToDataDefinition(h, (uint)(10 + i), write[i], "Number", 4, 0, uint.MaxValue);
        void Set(int i, double v) => SimConnect_SetDataOnSimObject(h, (uint)(10 + i), 0, 0, 0, 8, ref v);
        const int WBeat = A, WLights = A + 1, WSeat = A + 5, WPrio = A + 6, WSticks = A + 7;

        var own = new int[A];                    // this pilot's raw axis values
        var other = new double[A];               // the other pilot's, as fractions of full travel
        var applied = new int[A];                // what the aircraft has now
        var sent = Enumerable.Range(0, A).Select(_ => new List<(int v, long t, int own)>()).ToArray();   // what we sent lately, per axis
        for (int a = 4; a < A; a++) { own[a] = -Full; applied[a] = -Full; other[a] = -1; }
        var lights = new double[4] { -1, -1, -1, -1 };
        double otherBeat = double.NaN; var heard = new bool[A]; long ownLogAt = 0; string lastOwn = ""; var press = new[] { double.NaN, double.NaN };
        long otherSeen = 0, beatAt = 0, seatAt = 0, spokeAt = 0, drawnAt = 0; int beat = 0;
        var drawn = new double[2];               // the other pilot's stick as drawn: pitch, roll (drawing only)
        bool live = false, otherLive = false, dual = false, first = true, prioInit = false, dualWasOn = true; Prio prio = Prio.None, said = Prio.None;
        Voice voice = new();

        void Apply(long now)
        {
            bool ok = otherLive;
            double cptP = Part(true, 0), cptR = Part(true, 1), foP = Part(false, 0), foR = Part(false, 1);
            double Part(bool cpt, int a) => cpt == !_fo ? own[a] : (ok ? Math.Round(other[a] * Full) : Brake(a) ? -Full : 0);
            bool cptMoved = Math.Abs(cptP) > Deflected || Math.Abs(cptR) > Deflected;
            bool foMoved = Math.Abs(foP) > Deflected || Math.Abs(foR) > Deflected;
            for (int a = 0; a < A; a++)
            {
                double c = Part(true, a), f = Part(false, a);
                if (a < 2 && prio == Prio.Cpt) f = 0;
                if (a < 2 && prio == Prio.Fo) c = 0;
                int total = (int)Math.Clamp(Math.Round(Brake(a) ? Math.Max(c, f) : c + f), -Full, Full);
                if (total == applied[a]) continue;
                SimConnect_TransmitClientEvent(h, 0, (uint)(10 + a), total, 1, 16);   // 16: the group number is a priority
                applied[a] = total; sent[a].RemoveAll(e => now - e.t > EchoMs); sent[a].Add((total, now, own[a]));
            }
            // Priority lights: green in front of the pilot with priority while the other stick is moved,
            // red arrow in front of the pilot who lost it. Dual input: both green lights flash.
            bool newDual = prio == Prio.None && cptMoved && foMoved;
            if (newDual && !dual) App.Log("dual input");
            dual = newDual;
            bool blink = dual && now / 500 % 2 == 0;
            double cptGreen = (prio == Prio.Cpt && foMoved) || blink ? 1 : 0, foGreen = (prio == Prio.Fo && cptMoved) || blink ? 1 : 0;
            double cptRed = prio == Prio.Fo ? 1 : 0, foRed = prio == Prio.Cpt ? 1 : 0;
            // Upper light: the red arrow. Lower light: the green one.
            double[] want = { cptRed, cptGreen, foRed, foGreen };
            for (int i = 0; i < 4; i++) if (want[i] != lights[i]) { lights[i] = want[i]; Set(WLights + i, want[i]); }
            if (dual && now - spokeAt > 3000) { spokeAt = now; voice.Say("dual input"); }
            if (prio != said) { said = prio; if (prio != Prio.None) voice.Say(prio == Prio.Cpt ? "priority left" : "priority right"); }
        }

        long lastData = Environment.TickCount64;
        // Start from released brakes and centred controls: an L: value the sim reset to 0 would
        // otherwise read as half-pressed toe brakes on the other PC until this pilot moved them.
        for (int k = 0; k < A; k++) Set(k, Brake(k) ? -1 : 0);
        while (true)
        {
            if (!Aircraft.HasDual || Aircraft.IsA380 != a380) return;   // another aircraft was loaded: leave its controls alone
            long now = Environment.TickCount64;
            if (SimConnect_GetNextDispatch(h, out var p, out _) != 0)
            {
                // After a flight reload the sim can stop sending this connection anything without closing it.
                if (now - lastData > StallMs)
                {
                    if (!_stallSaid) { _stallSaid = true; App.Log("dual input: no data from the simulator for 3 s, connecting again"); }
                    _seatChanged = true; return;
                }
                Thread.Sleep(1); continue;
            }
            uint id = ((uint*)p)[2];
            if (id == 3) { App.Log("dual input: simulator closed"); return; }
            if (id == 4)
            {
                int a = (int)((uint*)p)[4] - 10, v = ((int*)p)[5];
                if (a < 0 || a >= A) continue;
                if (!Settings.Dual) continue;
                // Our own sum coming back must never be taken for this pilot's stick, or the other pilot's
                // input is added again and again (a feedback loop that drifts to full deflection).
                // It may come back more than once, a little changed, or late: any copy close to a sum
                // sent in the last EchoMs is ignored, and so is anything that looks like a new sum.
                if (sent[a].Any(e => Math.Abs(e.v - v) <= EchoTolerance && now - e.t <= EchoMs && Math.Abs(e.v - e.own) > EchoTolerance)) continue;   // a sum equal to this pilot's own value is harmless to take back, and may be the pedal let go
                double otherPart = otherLive ? Math.Round(other[a] * Full) : 0;
                if (!Brake(a) && Math.Abs(otherPart) > EchoTolerance && Math.Abs(v - (own[a] + otherPart)) <= EchoTolerance) continue;
                if (!heard[a]) { heard[a] = true; App.Log($"dual input: your {AxisNames[a].ToLowerInvariant()} input is heard ({AxisEvents[a]})"); }
                own[a] = v; applied[a] = v;                                // the aircraft has just taken the raw value
                Set(a, (double)v / Full);                  // exact: v/16384 is exact in a double, and the other PC gets v back
                Apply(now);
                continue;
            }
            if (id != 8) continue;
            var d = (double*)((byte*)p + 40);
            lastData = now;
            if (_stallSaid) { _stallSaid = false; App.Log("dual input: simulator data is back"); }
            if (!live) { live = true; App.Log("dual input: connected to the simulator"); }
            if (!Settings.Dual)
            {
                if (dualWasOn)
                {
                    dualWasOn = false; App.Log("dual input switched off");
                    for (int k = 0; k < A; k++) { Set(k, Brake(k) ? -1 : 0); own[k] = Brake(k) ? -Full : 0; }
                    for (int i = 0; i < 4; i++) { lights[i] = 0; Set(WLights + i, 0); }
                }
                continue;
            }
            if (!dualWasOn) { dualWasOn = true; App.Log("dual input switched on"); }
            for (int a = 0; a < A; a++) other[a] = d[a];
            if (d[A] != otherBeat) { if (!first) otherSeen = now; otherBeat = d[A]; }
            first = false;
            bool ol = otherSeen > 0 && now - otherSeen < StaleMs;
            if (ol != otherLive) { otherLive = ol; App.Log(ol ? $"dual input: the {(_fo ? "captain" : "first officer")}'s controls are arriving" : $"dual input: the {(_fo ? "captain" : "first officer")}'s controls stopped arriving; they count as centred"); }
            // Takeover buttons: each press moves priority to that side, or cancels it if it already had it.
            for (int k = 0; k < 2; k++)
            {
                if (a380)
                {
                    // One signal for both sides: with the mouse held here it is this PC's pilot; without, the other pilot's
                    // press arriving, or a joystick button.
                    if (k == 0 && press[0] == 0 && d[A + 3] == 1)
                    {
                        bool here = MouseDown; if (here) _pressed = _fo ? 2 : 1;
                        App.Log($"takeover button {(here ? "clicked here, mouse held" : "signal, mouse not held here")}");
                    }
                }
                else if (!double.IsNaN(press[k]) && d[A + 3 + k] != press[k])
                {
                    bool m = MouseDown; if (m) _pressed = k + 1;   // clicked here, by mouse
                    App.Log($"{(k == 0 ? "captain's" : "first officer's")} takeover button {(m ? "clicked, mouse held" : "pressed, mouse not held")}");
                }
                press[k] = d[A + 3 + k];
            }
            var shared = (Prio)Math.Clamp((int)Math.Round(d[A + 1]), 0, 2);
            if (!prioInit) { prioInit = true; if (shared != Prio.None) { shared = Prio.None; Set(WPrio, 0); } }   // left over from an earlier session
            if (_toggle != 0)
            {
                var mine = _toggle == 1 ? Prio.Cpt : Prio.Fo; _toggle = 0;
                shared = shared == mine ? Prio.None : mine;
                Set(WPrio, (int)shared);
            }
            if (shared != prio)
            {
                prio = shared;
                App.Log(prio switch { Prio.Cpt => "priority: captain", Prio.Fo => "priority: first officer", _ => "priority cancelled" });
            }
            if (now - beatAt >= BeatMs) { beatAt = now; beat = (beat + 1) % 1000; Set(WBeat, beat); }
            {
                // The seat: forced in the settings (and the tablet set to match), or the tablet's preferred seat.
                bool fo = Forced ?? Math.Round(d[A + 2]) == 1;
                if (Forced is { } f && now - seatAt >= 2000) { seatAt = now; if (d[A + 2] != (f ? 1 : 0)) Set(WSeat, f ? 1 : 0); }
                if (!_seatKnown || fo != _fo)
                {
                    bool change = _seatKnown || fo != _fo; _seatKnown = true;
                    App.Log($"dual input: this PC flies the {(fo ? "first officer" : "captain")}'s side ({(Forced == null ? "tablet's preferred seat" : "A350 settings")})");
                    if (change && fo != _fo)
                    {
                        for (int k = 0; k < A; k++) Set(k, Brake(k) ? -1 : 0);   // let go of the old seat's controls
                        _fo = fo; _seatChanged = true; return;                    // reconnect with the new seat's values
                    }
                }
            }
            Apply(now);
            if (now - ownLogAt >= 5000)
            {
                ownLogAt = now;
                string o = string.Join(" ", Enumerable.Range(0, 4).Select(k => $"{AxisNames[k].ToLowerInvariant()} {(double)own[k] / Full:0.00}"));
                string t = string.Join(" ", Enumerable.Range(0, 4).Select(k => $"{(otherLive ? other[k] : 0):0.00}"));
                string line = $"dual input: yours {o} | other pilot's {t}";
                if (line != lastOwn) { lastOwn = line; App.Log(line); }
            }
            // Each stick drawn from its own pilot (an axis event of +16384 is a stick at -1 in the drawing).
            double Own(int a) => -own[a] / (double)Full;
            // The other pilot's stick follows its latest value with a 60 ms time constant: steps from the
            // network become a glide, and a stick that stops arriving eases to centre. Drawing only.
            double dt = drawnAt == 0 ? 0 : Math.Clamp((now - drawnAt) / 1000.0, 0, 0.25); drawnAt = now;
            double ease = 1 - Math.Exp(-dt / 0.06);
            for (int a = 0; a < 2; a++) drawn[a] += ((otherLive ? -other[a] : 0) - drawn[a]) * ease;
            double Oth(int a) => drawn[a];
            double cx = _fo ? Oth(1) : Own(1), cy = _fo ? Oth(0) : Own(0), fx = _fo ? Own(1) : Oth(1), fy = _fo ? Own(0) : Oth(0);
            if (Settings.DrawSticks) { Set(WSticks, cx); Set(WSticks + 1, cy); Set(WSticks + 2, fx); Set(WSticks + 3, fy); }
        }
    }

    /* The aural callouts: "Sounds\dual input.wav", "Sounds\priority left.wav" and "Sounds\priority right.wav"
       next to A350Keys.exe if they exist, otherwise Windows' own speech voice (through COM: no extra files). */
    sealed class Voice
    {
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern bool PlaySound(string file, IntPtr mod, uint flags);
        object? _v;
        public void Say(string s)
        {
            if (!Settings.Callouts) return;
            var wav = Path.Combine(AppContext.BaseDirectory, "Sounds", s + ".wav");
            if (File.Exists(wav))
            {
                bool ok = PlaySound(wav, IntPtr.Zero, 0x20000 | 0x0001 | 0x0002);   // file, async, no default beep
                App.Log(ok ? $"sound played: {s}" : $"sound could not play: {wav}");
                if (ok) return;
            }
            else App.Log($"sound: no file {wav}, using the Windows voice");
            try
            {
                _v ??= Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice")!);
                _v!.GetType().InvokeMember("Speak", System.Reflection.BindingFlags.InvokeMethod, null, _v, new object[] { s, 1 });   // 1: do not wait
            }
            catch (Exception e) { App.Log("dual input: could not speak: " + e.Message); }
        }
    }
}
