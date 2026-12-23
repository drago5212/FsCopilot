using System.Globalization;

namespace FsCopilot.Connection;

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.FlightSimulator.SimConnect;

public class SimClient : IDisposable
{
    public const string WasmVersion = "1.2.2";

    private static readonly object DefaultHValue = 1;

    private readonly SimConnectConsumer _consumer;
    private readonly SimConnectProducer _producer;
    private readonly SimConnectConsumer[] _consumers;
    private readonly ConcurrentDictionary<string, DEF> _defs = new();
    private readonly ConcurrentDictionary<string, object> _streams = new();
    private int _rrIndex;
    private uint _defId = 100;
    private uint _requestId = 100;
    /// <summary>
    /// "1.2" and "1.2.1" are the same protocol line; "1.3" would not be.
    /// </summary>
    private static bool IsBridgeCompatible(string reported)
    {
        var actual = (reported ?? string.Empty).Split('.');
        var expected = WasmVersion.Split('.');
        if (actual.Length < 2 || expected.Length < 2) return false;

        return actual[0] == expected[0] && actual[1] == expected[1];
    }

    private readonly IObservable<string> _hEvents;
    private readonly IObservable<JsonElement> _busMessages;
    private readonly IObservable<bool> _conflict;
    private readonly BehaviorSubject<BehaviorControl> _control = new(BehaviorControl.Master);
    private readonly DEF _commBusDefId;
    private readonly DEF _varWatchDefId;
    private readonly DEF _watchDefId;
    private readonly DEF _unwatchDefId;
    // private readonly DEF _setDefId;
    private readonly DEF _exeDefId;

    public readonly IObservable<bool> WasmReady;
    public readonly IObservable<bool> WasmVersionMismatch;
    /// <summary>Version string reported by the loaded bridge WASM module.</summary>
    public readonly IObservable<string> WasmVersionReported;
    public IObservable<bool> Connected => _consumer.Connected.ObserveOn(TaskPoolScheduler.Default);
    public IObservable<string> Aircraft => _consumer.Aircraft.ObserveOn(TaskPoolScheduler.Default);
    public IObservable<bool> Conflict => _conflict.ObserveOn(TaskPoolScheduler.Default);
    public IObservable<Interact> Interactions { get; }
    public IObservable<ScreenEvent> Screens { get; }
    // public IObservable<SimConfig> Config { get; }

    public SimClient(string appName)
    {
        _consumer = new($"{appName} (Consumer)");
        _producer = new($"{appName} (Producer)");
        _consumers =
        [
            new($"{appName} (Consumer 1)"),
            new($"{appName} (Consumer 2)")
        ];
        _consumer.Aircraft.Subscribe(name => Log.Information("[SimConnect] Loaded aircraft: {Aircraft}", name));

        var readyDefId = RegisterClientStruct<StrMsg>("FSC_READY", producer: false);
        var commBusDefId = RegisterClientStruct<StrMsg>("FSC_BUS_OUT", producer: false);
        var controlDefId = RegisterClientStruct<ControlMsg>("FSC_CONTROL", producer: true);
        _commBusDefId = RegisterClientStruct<StrMsg>("FSC_BUS_IN", producer: true);
        _watchDefId = RegisterClientStruct<VarMsg>("FSC_WATCH", producer: true);
        _unwatchDefId = RegisterClientStruct<VarMsg>("FSC_UNWATCH", producer: true);
        _varWatchDefId = RegisterClientStruct<VarMsg>("FSC_VARIABLE", producer: false);
        // _setDefId = RegisterClientStruct<VarMsg>("FSC_SET", producer: true);
        _exeDefId = RegisterClientStruct<StrMsg>("FSC_EXE", producer: true);

        var wasmVersion = new Subject<string>();
        _consumer.SimClientData
            .Where(e => (DEF)e.dwDefineID == readyDefId && e.dwData is { Length: > 0 })
            .Select(e => (StrMsg)e.dwData[0])
            .Subscribe(msg => wasmVersion.OnNext(msg.Msg));

        WasmReady = wasmVersion
            .Select(v => !string.IsNullOrWhiteSpace(v));

        WasmVersionReported = wasmVersion
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .DistinctUntilChanged()
            .Do(v => Log.Information("[SimConnect] Bridge reports version {Version} (app expects {Expected})", v, WasmVersion))
            .Replay(1).RefCount();

        // Compatible per major.minor (GrainLin-0507): the shipped bridge may report "1.2" or
        // "1.2.1", the same protocol line; a different major.minor means the wire format changed.
        WasmVersionMismatch = wasmVersion
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => !IsBridgeCompatible(v));

        Observable.Interval(TimeSpan.FromMilliseconds(200))
            .WithLatestFrom(_control, (_, control) => control)
            .Subscribe(control => _producer.Post(sim => sim.SetClientData(controlDefId, controlDefId,
                SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new ControlMsg { Value = (int)control })));

        _consumer.Configure(sim => sim.RequestClientData(
            readyDefId, readyDefId, readyDefId,
            SIMCONNECT_CLIENT_DATA_PERIOD.SECOND, SIMCONNECT_CLIENT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0), _ => {});

        _consumer.Configure(sim => sim.RequestClientData(
            commBusDefId, commBusDefId, commBusDefId,
            SIMCONNECT_CLIENT_DATA_PERIOD.ON_SET, SIMCONNECT_CLIENT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0), _ => {});

        _consumer.Configure(sim => sim.RequestClientData(
            _varWatchDefId, _varWatchDefId, _varWatchDefId,
            SIMCONNECT_CLIENT_DATA_PERIOD.ON_SET, SIMCONNECT_CLIENT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0), _ => {});

        var socketMessages = _consumer.SimClientData
            .ObserveOn(TaskPoolScheduler.Default)
            .Where(e => (DEF)e.dwDefineID == commBusDefId)
            .Select(e => (StrMsg)e.dwData[0])
            .Select(msg => msg.Msg)
            .Do(json => Log.Verbose("[SimConnect] RECV: {json}", json))
            .Select(json => JsonDocument.Parse(json).RootElement)
            .Replay(0).RefCount();
        _busMessages = socketMessages;

       _hEvents = socketMessages
           .Where(json => json.String("type").Equals("hevent"))
           .Select(json => json.String("name"))
           .Replay(0).RefCount();

       Interactions = socketMessages
           .Where(json => json.String("type").Equals("interact"))
            .Select(json => new Interact(
                json.String("instrument"),
                json.String("event"),
                json.String("id"),
                json.StringOrNull("value"),
                json.DoubleOrNull("x"),
                json.DoubleOrNull("y"),
                json.StringOrNull("from")))
            .Replay(0).RefCount();

       Screens = socketMessages
           .Where(json => json.String("type").Equals("screen"))
           .Select(json => new ScreenEvent(
               json.String("action"),
               json.String("instrument"),
               json.Double("x"),
               json.Double("y"),
               json.Double("w"),
               json.Double("h"),
               json.Bool("interactive"),
               (json.String("detail") + Extra(json)).Trim(),
               json.String("title"),
               json.String("gauge"),
               json.String("guid"),
               (long)json.Double("t")))
           .Do(ev => Log.Debug("[SimConnect] SCREEN {Action} {Gauge} {Instrument} {W}x{H} {Detail}", ev.Action, ev.Gauge, ev.Instrument, ev.W, ev.H, ev.Detail))
           .Replay(0).RefCount();

       _conflict = Stream("L:YourControlsPanelId", "number")
           .Select(value => Convert.ToInt32(value) > 0)
           .DistinctUntilChanged()
           .Replay(0).RefCount();

       return;

       static string Extra(JsonElement json)
       {
           var wasm = json.String("wasm");
           var keys = json.String("keys");
           return (wasm.Length > 0 ? " wasm=" + wasm : string.Empty) +
                  (keys.Length > 0 ? " keys=" + keys : string.Empty);
       }

       DEF RegisterClientStruct<T>(string name, bool producer)
       {
           var defId = (DEF)Interlocked.Increment(ref _defId);
           Action<SimConnect> configure = sim =>
           {
               sim.MapClientDataNameToID(name, defId);
               var size = (uint)Marshal.SizeOf<T>();
               sim.CreateClientData(defId, size, SIMCONNECT_CREATE_CLIENT_DATA_FLAG.DEFAULT);
               sim.AddToClientDataDefinition(defId, 0, size, 0, 0);
               sim.RegisterStruct<SIMCONNECT_RECV_CLIENT_DATA, T>(defId);
           };

           if (producer) _producer.Configure(configure, _ => {});
           else _consumer.Configure(configure, _ => {});

           return defId;
       }
    }

    public void Dispose()
    {
        _consumer.Dispose();
        _producer.Dispose();
        foreach (var consumer in _consumers) consumer.Dispose();
    }

    public IDisposable Register<T>() where T : unmanaged
    {
        var key = typeof(T).FullName!;
        var defId = (DEF)Interlocked.Increment(ref _defId);
        if (!_defs.TryAdd(typeof(T).FullName!, defId)) return Disposable.Empty;

        return new CompositeDisposable(
            _consumer.Configure(InitializeConsumer, DeinitializeConsumer),
            _producer.Configure(InitializeProducer, DeinitializeProducer),
            Disposable.Create(() => _defs.TryRemove(key, out _)));

        void InitializeConsumer(SimConnect sim)
        {
            sim.AddToDataDefinitionFromStruct<T>(defId);
            sim.RegisterDataDefineStruct<T>(defId);
        }

        void DeinitializeConsumer(SimConnect sim)
        {
            sim.ClearDataDefinition(defId);
        }

        void InitializeProducer(SimConnect sim)
        {
            sim.MapClientDataNameToID($"FSC_{typeof(T).Name.ToUpper()}", defId);

            var size = (uint)Unsafe.SizeOf<T>();
            try { sim.CreateClientData(defId, size, SIMCONNECT_CREATE_CLIENT_DATA_FLAG.DEFAULT); }
            catch (Exception) { /* ignore */ }

            sim.AddToClientDataDefinition(defId, 0, size, 0.0f, 0xFFFFFFFF);
        }

        void DeinitializeProducer(SimConnect sim)
        {
            sim.ClearClientDataDefinition(defId);
        }
    }

    public void Set<T>(T def) where T : unmanaged
    {
        if (!_defs.TryGetValue(typeof(T).FullName!, out var defId)) return;

        _producer.Post(sim => sim.SetClientData(defId, defId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, def));
    }

    // public void Set(SimConfig config)
    // {
    //     var msg = Envelope("config", writer =>
    //     {
    //         writer.WriteBoolean("control", config.Control);
    //     });
    //
    //     _producer.Post(sim => sim.SetClientData(_commBusDefId, _commBusDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new CommBusMsg { Msg = msg }));
    // }

    public void SetControl(BehaviorControl value) => _control.OnNext(value);

    public void Set(Interact interact)
    {
        Send(Envelope("interact", writer => WriteInteract(writer, interact)));
    }

    /// <summary>
    /// Sends a screen level message to the bridge: discovery (info/probe) or a remote pointer test
    /// (move/click). Pass an instrument identifier, or "*" to address every screen of the aircraft.
    /// </summary>
    public void SendScreen(string action, string instrument, double x = 0, double y = 0)
    {
        var msg = Envelope("screen", writer =>
        {
            writer.WriteString("action", action);
            writer.WriteString("instrument", instrument);
            writer.WriteNumber("x", Math.Round(x, 5));
            writer.WriteNumber("y", Math.Round(y, 5));
        });
        Send(msg);
    }

    private static void WriteInteract(Utf8JsonWriter writer, Interact interact)
    {
        writer.WriteString("instrument", interact.Instrument);
        writer.WriteString("event", interact.Event);
        writer.WriteString("id", interact.Id);
        writer.WriteString("value", interact.Value);
        if (interact.X.HasValue) writer.WriteNumber("x", Math.Round(interact.X.Value, 5));
        if (interact.Y.HasValue) writer.WriteNumber("y", Math.Round(interact.Y.Value, 5));
        if (!string.IsNullOrEmpty(interact.From)) writer.WriteString("from", interact.From);
    }

    /// <summary>
    /// Tells the bridge which screens carry a shared pointer (panel names, gauge names or full
    /// addresses as reported by the discovery mode) and whether their clicks are shared.
    /// </summary>
    public void SendScreens(IEnumerable<string> screens, bool shareClicks = false)
    {
        var msg = Envelope("screens", writer =>
        {
            writer.WriteStartArray("list");
            foreach (var screen in screens) writer.WriteStringValue(screen);
            writer.WriteEndArray();
            writer.WriteBoolean("clicks", shareClicks);
        });

        Send(msg);
    }

    private void Send(string msg) =>
        _producer.Post(sim => sim.SetClientData(_commBusDefId, _commBusDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new StrMsg { Msg = msg }));

    /// <summary>Messages of the given "type" sent by the bridge JS over the comm bus.</summary>
    public IObservable<JsonElement> BusMessages(string type) =>
        _busMessages.Where(json => json.String("type").Equals(type));

    /// <summary>Broadcasts a JSON message of the given "type" to the bridge JS. Must fit in 511 bytes.</summary>
    public bool SendBus(string type, Action<Utf8JsonWriter> write)
    {
        var msg = Envelope(type, write);
        if (Encoding.UTF8.GetByteCount(msg) > 511)
        {
            Log.Error("[SimConnect] Bus message too large ({Length} bytes): {Type}", msg.Length, type);
            return false;
        }
        _producer.Post(sim => sim.SetClientData(_commBusDefId, _commBusDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new StrMsg { Msg = msg }));
        return true;
    }

    public void Execute(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return;
        foreach (var piece in Pieces(expression))
            _producer.Post(sim => sim.SetClientData(_exeDefId, _exeDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0,
                new StrMsg { Msg = piece }));
    }

    /// <summary>The bridge's client data area holds 200 bytes, so a longer command arrives cut off.</summary>
    internal const int MaxCommand = 199;

    /// <summary>
    /// Splits a command that is too long for the bridge after its if{ } blocks. The pieces run one
    /// after the other, so each block must be able to stand on its own.
    /// </summary>
    internal static IReadOnlyList<string> Pieces(string expression)
    {
        if (expression.Length <= MaxCommand) return [expression];
        var pieces = new List<string>();
        var current = string.Empty;
        foreach (var block in expression.Split("} ", StringSplitOptions.RemoveEmptyEntries)
                     .Select(b => b.TrimEnd().EndsWith('}') || !b.Contains('{') ? b.Trim() : b.Trim() + " }"))
        {
            if (current.Length > 0 && current.Length + 1 + block.Length > MaxCommand)
            {
                pieces.Add(current);
                current = string.Empty;
            }
            current = current.Length == 0 ? block : current + " " + block;
        }
        if (current.Length > 0) pieces.Add(current);
        if (pieces.Any(x => x.Length > MaxCommand))
            Log.Warning("[SimConnect] Command too long for the bridge, it will be cut off: {Command}", expression);
        return pieces;
    }

    public void Set(string name, string? sUnits, object[] values)
    {
        if (values.Length == 0) return;
        if (name.StartsWith("L:")) SetLVar(name, sUnits, Convert.ToSingle(values[^1]));
        if (name.StartsWith("A:")) SetSimVar(name[2..], sUnits, values[^1]);
        if (name.StartsWith("K:")) TransmitKEvent(name[2..], values);
        // B / H / Z / Others
        if (name.Length > 2 && name[1] == ':')
            Execute($"{string.Join(' ', values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))} (>{name})");
    }

    /// <summary>
    /// Transmits a single key event exactly once (unlike <see cref="Set(string, string?, object[])"/>,
    /// which also executes it as an RPN expression). Use for non-idempotent events such as SIM_RATE_DECR.
    /// </summary>
    public void Trigger(string eventName, params object[] values) =>
        TransmitKEvent(eventName, values.Length > 0 ? values : [0]);

    /// <summary>
    /// Subscribes to a SimConnect system event (e.g. "Pause_EX1") and emits its dwData.
    /// </summary>
    public IObservable<uint> SystemEvent(string eventName) =>
        (IObservable<uint>)_streams.GetOrAdd($"SystemEvent_{eventName}", _ => Observable.Create<uint>(observer =>
        {
            var eventId = (EVT)Interlocked.Increment(ref _defId);

            var sub = _consumer.SimEventData.ObserveOn(TaskPoolScheduler.Default).Subscribe(e =>
                {
                    if ((EVT)e.uEventID != eventId) return;
                    observer.OnNext(e.dwData);
                },
                observer.OnError,
                observer.OnCompleted);

            var consumerConfig = _consumer.Configure(
                sim => sim.SubscribeToSystemEvent(eventId, eventName),
                sim => sim.UnsubscribeFromSystemEvent(eventId));

            return () =>
            {
                sub.Dispose();
                consumerConfig.Dispose();
            };
        }).Publish().RefCount());

    /// <summary>
    /// Sets an A: simvar through a SimConnect data definition with explicit units only (no RPN fallback that
    /// would apply default units). Other variable kinds go through <see cref="Set(string, string?, object[])"/>.
    /// </summary>
    public void SetVar(string name, string units, object value)
    {
        if (name.StartsWith("A:")) SetSimVar(name[2..], units, value);
        else Set(name, units, [value]);
    }

    private void SetLVar(string datumName, string? sUnits, object value)
    {
        var defId = _defs.GetOrAdd($"PRODUCER_{datumName}_{sUnits}", _ =>
        {
            var nextId = (DEF)Interlocked.Increment(ref _defId);
            _producer.Configure(sim =>
            {
                const SIMCONNECT_DATATYPE datumType = SIMCONNECT_DATATYPE.FLOAT32;
                var clrType = SimConnectExtensions.ToClrType(datumType);

                sUnits = !string.IsNullOrWhiteSpace(sUnits) ? sUnits : "number";
                sim.AddToDataDefinition(nextId, datumName, sUnits, datumType, 0.0f, SimConnect.SIMCONNECT_UNUSED);

                typeof(SimConnect).GetMethod(nameof(SimConnect.RegisterDataDefineStruct),
                        BindingFlags.Public | BindingFlags.Instance)!
                    .MakeGenericMethod(clrType)
                    .Invoke(sim, [nextId]);
            }, _ => { });
            return nextId;
        });

        _producer.Post(sim => sim.SetDataOnSimObject(defId,
            SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_DATA_SET_FLAG.DEFAULT, value));
    }

    private void SetSimVar(string datumName, string? sUnits, object value)
    {
        var defId = _defs.GetOrAdd($"PRODUCER_{datumName}_{sUnits}", _ =>
        {
            var nextId = (DEF)Interlocked.Increment(ref _defId);
            _producer.Configure(sim =>
            {
                sUnits = !string.IsNullOrWhiteSpace(sUnits) ? sUnits : "number";
                var datumType = SimConnectExtensions.InferDataType(sUnits);
                var clrType = SimConnectExtensions.ToClrType(datumType);

                sim.AddToDataDefinition(nextId, datumName, sUnits, datumType, 0.0f, SimConnect.SIMCONNECT_UNUSED);

                typeof(SimConnect).GetMethod(nameof(SimConnect.RegisterDataDefineStruct),
                        BindingFlags.Public | BindingFlags.Instance)!
                    .MakeGenericMethod(clrType)
                    .Invoke(sim, [nextId]);
            }, _ => { });
            return nextId;
        });

        _producer.Post(sim => sim.SetDataOnSimObject(defId,
            SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_DATA_SET_FLAG.DEFAULT, value));
    }

    private void TransmitKEvent(string eventName, object[] values)
    {
        var eventId = _defs.GetOrAdd($"PRODUCER_K:{eventName}", _ =>
        {
            var nextId = (DEF)Interlocked.Increment(ref _defId);
            _producer.Configure(sim => sim.MapClientEventToSimEvent((EVT)nextId, eventName), _ => { });
            return nextId;
        });

        var dwData0 = NormalizeValue(values[0]);
        var dwData1 = values.Length > 1 ? NormalizeValue(values[1]) : 0;
        var dwData2 = values.Length > 2 ? NormalizeValue(values[2]) : 0;
        var dwData3 = values.Length > 3 ? NormalizeValue(values[3]) : 0;
        var dwData4 = values.Length > 4 ? NormalizeValue(values[4]) : 0;

        _producer.Post(sim => sim.TransmitClientEvent_EX1(
            SimConnect.SIMCONNECT_OBJECT_ID_USER, (EVT)eventId, GRP.DUMMY,
            SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY,
            dwData0, dwData1, dwData2, dwData3, dwData4));
        return;

        uint NormalizeValue(object val)
        {
            uint vb = val switch
            {
                uint ui => ui,
                bool b => b ? 1u : 0u,
                byte by => by,
                sbyte sb => (byte)sb,
                short s => (ushort)s,
                ushort us => us,
                int i => unchecked((uint)i),
                long l => unchecked((uint)l),
                ulong ul => unchecked((uint)ul),
                float d => unchecked((uint)(int)Math.Round(d, MidpointRounding.AwayFromZero)),
                double d => unchecked((uint)(int)Math.Round(d, MidpointRounding.AwayFromZero)),
                Enum e => Convert.ToUInt32(e),
                _ => 0
            };
            return vb;
        }
    }

    // private void SetClientVar(string name, object value)
    // {
    //     _producer.Post(sim => sim.SetClientData(_setDefId, _setDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0,
    //         new VarMsg { Name = name, Value = Convert.ToDouble(value) }));
    // }

    public IObservable<T> Stream<T>() where T : struct
    {
        var key = typeof(T).FullName!;
        if (!_defs.TryGetValue(key, out var defId)) return Observable.Empty<T>();

        return (IObservable<T>)_streams.GetOrAdd($"Stream_{key}", _ => Observable.Create<T>(observer =>
        {
            var scheduler = new EventLoopScheduler();
            var started = false;
            ulong seq = 0;

            var sub = _consumer.SimObjectData
                .ObserveOn(TaskPoolScheduler.Default)
                .Subscribe(e =>
                {
                    if ((DEF)e.dwDefineID != defId) return;
                    if (e.dwData is not { Length: > 0 }) return;
                    if (!started)
                    {
                        started = true;
                        Log.Debug("[SimConnect] Stream {Stream} started", typeof(T).Name);
                    }

                    seq++;
                    observer.OnNext((T)e.dwData[0]);
                },
                observer.OnError,
                observer.OnCompleted);

            var consumerConfig = _consumer.Configure(InitializeConsumer, DeinitializeConsumer);

            return () =>
            {
                sub.Dispose();
                consumerConfig.Dispose();
                scheduler.Dispose();
            };

            void InitializeConsumer(SimConnect sim) =>
                sim.RequestDataOnSimObject(
                    (REQ)Interlocked.Increment(ref _requestId), defId, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.SIM_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.CHANGED, 0, 0, 0);

            void DeinitializeConsumer(SimConnect sim) =>
                sim.RequestDataOnSimObject(
                    (REQ)Interlocked.Increment(ref _requestId), defId, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.NEVER, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
        }).Replay(1).RefCount());
    }

    public IObservable<object> Stream(string name, string sUnits)
    {
        if (name.StartsWith("L:")) return SimVar(name, string.IsNullOrWhiteSpace(sUnits) ? "number" : sUnits, SIMCONNECT_DATATYPE.FLOAT32);
        if (name.StartsWith("A:")) return SimVar(name[2..], string.IsNullOrWhiteSpace(sUnits) ? "number" : sUnits);
        if (name.StartsWith("H:")) return HVar(name);
        if (name.StartsWith("K:")) return KEvent(name[2..]);
        // B / Z / Others
        if (name.Length > 2 && name[1] == ':') return ClientVar(name, string.IsNullOrWhiteSpace(sUnits) ? "number" : sUnits);
        return Observable.Empty<object>();
    }

    private IObservable<object> SimVar(string datumName, string sUnits, SIMCONNECT_DATATYPE? datatype = null) =>
        (IObservable<object>)_streams.GetOrAdd($"SimVar_{datumName}", key => Observable.Create<object>(observer =>
        {
            var defId = (DEF)Interlocked.Increment(ref _defId);
            var reqId = (REQ)Interlocked.Increment(ref _requestId);

            var consumer = _consumers[(Interlocked.Increment(ref _rrIndex) & int.MaxValue) % _consumers.Length];
            var sub = consumer.SimObjectData.ObserveOn(TaskPoolScheduler.Default).Subscribe(e =>
                {
                    if ((DEF)e.dwDefineID != defId) return;
                    if (e.dwData is { Length: > 0 }) observer.OnNext(e.dwData[0]);
                },
                observer.OnError,
                observer.OnCompleted);

            var consumerConfig = consumer.Configure(InitializeConsumer, DeinitializeConsumer);

            return () =>
            {
                sub.Dispose();
                consumerConfig.Dispose();
            };

            void InitializeConsumer(SimConnect sim)
            {
                var datumType = datatype ?? SimConnectExtensions.InferDataType(sUnits);
                var clrType = SimConnectExtensions.ToClrType(datumType);

                sim.AddToDataDefinition(defId, datumName, sUnits, datumType, 0.0f, SimConnect.SIMCONNECT_UNUSED);
                // sim.RegisterDataDefineStruct<T>((DEF)nextId);

                typeof(SimConnect).GetMethod(nameof(SimConnect.RegisterDataDefineStruct),
                        BindingFlags.Public | BindingFlags.Instance)!
                    .MakeGenericMethod(clrType)
                    .Invoke(sim, [defId]);

                sim.RequestDataOnSimObject(
                    reqId, defId, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.SIM_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.CHANGED, 0, 0, 0);
            }

            void DeinitializeConsumer(SimConnect sim)
            {
                sim.RequestDataOnSimObject(
                    reqId, defId, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_PERIOD.NEVER, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
                sim.ClearDataDefinition(defId);
            }
        }).Replay(1).RefCount());

    private IObservable<object> ClientVar(string datumName, string sUnits) =>
        (IObservable<object>)_streams.GetOrAdd($"ClientVar_{datumName}", key => Observable.Create<object>(observer =>
        {
            var sub = _consumer.SimClientData
                .ObserveOn(TaskPoolScheduler.Default)
                .Where(e => (DEF)e.dwDefineID == _varWatchDefId && e.dwData is { Length: > 0 })
                .Select(e => (VarMsg)e.dwData[0])
                .Where(e => e.Name.Equals(datumName, StringComparison.InvariantCultureIgnoreCase))
                .Subscribe(e => observer.OnNext(e.Value),
                    observer.OnError,
                    observer.OnCompleted);

            var watch = Observable.Interval(TimeSpan.FromMilliseconds(1000))
                .StartWith(0)
                // _wasmReady
                // .Where(ready => ready)
                .Subscribe(_ => _producer.Post(sim => sim.SetClientData(_watchDefId, _watchDefId,
                    SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new VarMsg { Name = datumName, Units = sUnits })));

            return () =>
            {
                watch.Dispose();
                sub.Dispose();
                _producer.Post(sim => sim.SetClientData(_unwatchDefId, _unwatchDefId,
                    SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new VarMsg { Name = datumName }));
            };
        }).Replay(1).RefCount());

    // private IObservable<object> ZVar(string name) =>
    //     (IObservable<object>)_streams.GetOrAdd($"ZVar_{name}", key => Observable.Create<object>(observer =>
    //     {
    //         var sub = _varMessages
    //             .Where(var => var.Name.Equals(name))
    //             .Subscribe(var => observer.OnNext(var.Value % 1 == 0 ? (int)var.Value : var.Value));
    //
    //         var watch = Envelope("watch", writer =>
    //         {
    //             writer.WriteString("name", name);
    //             writer.WriteString("units", "number");
    //         });
    //         _producer.Post(sim => sim.SetClientData(_commBusDefId, _commBusDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new CommBusMsg { Msg = watch }));
    //
    //         return () =>
    //         {
    //             sub.Dispose();
    //             var unwatch = Envelope("unwatch", writer => writer.WriteString("name", name));
    //             _producer.Post(sim => sim.SetClientData(_commBusDefId, _commBusDefId, SIMCONNECT_CLIENT_DATA_SET_FLAG.DEFAULT, 0, new CommBusMsg { Msg = unwatch }));
    //         };
    //     }).Replay(1).RefCount());

    private IObservable<object> KEvent(string datumName) =>
        (IObservable<object>)_streams.GetOrAdd($"KEvent_{datumName}", key => Observable.Create<object>(observer =>
        {
            var defId = (DEF)Interlocked.Increment(ref _defId);
            var groupId = (DEF)0;

            var consumer = _consumers[(Interlocked.Increment(ref _rrIndex) & int.MaxValue) % _consumers.Length];
            var sub = consumer.SimEventData.ObserveOn(TaskPoolScheduler.Default).Subscribe(e =>
                {
                    if ((DEF)e.uGroupID != groupId) return;
                    if ((DEF)e.uEventID != defId) return;
                    observer.OnNext(e.dwData);
                },
                observer.OnError,
                observer.OnCompleted);

            var consumerConfig = consumer.Configure(sim =>
            {
                sim.MapClientEventToSimEvent(defId, datumName);
                sim.AddClientEventToNotificationGroup(groupId, defId, false);
                sim.SetNotificationGroupPriority(groupId, SimConnect.SIMCONNECT_GROUP_PRIORITY_HIGHEST);
            }, sim =>
            {
                sim.RemoveClientEvent(groupId, defId);
            });

            return () =>
            {
                sub.Dispose();
                consumerConfig.Dispose();
            };
        }).Replay(1).RefCount());

    private IObservable<object> HVar(string name) =>
        (IObservable<object>)_streams.GetOrAdd(name, key => Observable.Create<object>(observer =>
        {
            var sub = _hEvents
                .Where(ev => ev.Equals(name[2..]))
                .Subscribe(row => observer.OnNext(DefaultHValue));

            return () => sub.Dispose();
        }).Replay(1).RefCount());

    private static string Envelope(string type, Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", type);
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private enum DEF : uint;
    private enum REQ : uint;
    private enum EVT : uint;
    private enum GRP { DUMMY, INPUTS }

    // private record WatchedVar(string Name, double Value);

    // [StructLayout(LayoutKind.Sequential, Pack = 1)]
    // private struct InterpolateHeader
    // {
    //     public uint Seq;
    //     public uint TimeMs;
    // }
    //
    // [StructLayout(LayoutKind.Sequential, Pack = 1)]
    // private struct Interpolate<T> where T : unmanaged
    // {
    //     public InterpolateHeader Header;
    //     public T Data;
    // }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct ControlMsg
    {
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct StrMsg
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string Msg;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct VarMsg
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Units;
        public double Value;
    }
}
