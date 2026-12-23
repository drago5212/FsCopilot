// Which aircraft is loaded: A350Keys shares keys and controls only while it is an A350. Other iniBuilds
// aircraft use some of the same variable names (preferred seat, sidestick drawing, priority lights).
using System.Runtime.InteropServices;

static unsafe class Aircraft
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_RequestSystemState(IntPtr h, uint req, string state);

    const long AskMs = 2000;
    static volatile bool _a350, _a380;
    /// <summary>False until the simulator has said that an A350 is loaded.</summary>
    public static bool IsA350 => _a350;
    /// <summary>The iniBuilds A380: dual input and tablet typing only.</summary>
    public static bool IsA380 => _a380;
    public static bool HasDual => _a350 || _a380;

    public static void Watch() => new Thread(Loop) { IsBackground = true, Name = "aircraft" }.Start();

    public static bool Matches(string path) => path.Contains("A350", StringComparison.OrdinalIgnoreCase);

    // The public version (dotnet publish -p:Public=true) leaves the A380 alone until its port is tested.
#if PUBLIC
    public static bool MatchesA380(string path) => false;
#else
    public static bool MatchesA380(string path) => path.Contains("inibuilds-a380", StringComparison.OrdinalIgnoreCase);
#endif

    static void Loop()
    {
        string last = "";
        while (true)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                if (SimConnect_Open(out h, "A350 Keys aircraft", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0)
                {
                    long asked = 0; bool open = true;
                    while (open)
                    {
                        long now = Environment.TickCount64;
                        if (now - asked >= AskMs) { asked = now; if (SimConnect_RequestSystemState(h, 1, "AircraftLoaded") != 0) break; }
                        if (SimConnect_GetNextDispatch(h, out var p, out _) != 0) { Thread.Sleep(50); continue; }
                        uint id = ((uint*)p)[2];
                        if (id == 3) open = false;                        // simulator quit
                        if (id != 15) continue;                           // system state: the aircraft's file
                        var path = Marshal.PtrToStringAnsi((IntPtr)((byte*)p + 24)) ?? "";
                        if (path.Length == 0 || path == last) continue;   // empty while loading: keep what is known
                        last = path; _a380 = MatchesA380(path); _a350 = !_a380 && Matches(path);
                        App.Log(_a350 ? $"aircraft: A350 ({path})" : _a380 ? $"aircraft: A380, dual input only ({path})"
                            : $"aircraft: not an A350 or A380, keys and dual input stay off ({path})");
                    }
                }
            }
            catch (Exception e) { App.Log("aircraft check: " + e.Message); }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            _a350 = _a380 = false; last = "";
            Thread.Sleep(3000);
        }
    }
}
