namespace FsCopilot.Simulation;

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Web;
using Network;

/// <summary>
/// CPDLC with BeyondATC for both pilots. Aircraft such as the iniBuilds A350 talk to BeyondATC
/// with the Hoppie ACARS protocol at https://localhost:57699. Only the PC with BeyondATC (or
/// BeyondATC Bridge forwarding to it) has that server; each message is handed out once, so two
/// aircraft polling it would steal each other's messages.
/// <list type="bullet">
/// <item>The PC with BeyondATC: its aircraft talks to BeyondATC as usual. For the other pilot,
/// FS Copilot only <i>peeks</i> (reads without taking).</item>
/// <item>The other PC: FS Copilot stands in for BeyondATC on localhost:57699. A poll gets a copy
/// of the messages BeyondATC has for the flight. What the aircraft sends (logon, WILCO,
/// requests) is answered "ok" and not passed on: the clicks that made it are shared already,
/// so the other aircraft sends the same thing to BeyondATC.</item>
/// </list>
/// </summary>
public sealed class CpdlcSync : IDisposable
{
    public const int Port = 57699;
    private static readonly string PfxPath = Path.Combine(AppContext.BaseDirectory, "cpdlc-localhost.pfx");
    private const string CertName = "FS Copilot local CPDLC (localhost only)";

    private readonly INetwork _net;
    private readonly ShareSwitch _share;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<string>> _pending = new();
    private readonly ConcurrentDictionary<string, Watch> _watch = new();            // per callsign the other pilot uses

    /// <summary>
    /// BeyondATC keeps a message only until this PC's aircraft collects it (its next poll, seconds
    /// later). So while the other pilot's aircraft is polling, this PC peeks every 2 s and keeps
    /// each new message for it until it asks.
    /// </summary>
    private sealed class Watch
    {
        public string Path = "/acars/system/connect.html", Logon = "";
        public DateTime AskedAt;
        public bool Primed;
        public HashSet<string> Visible = new();
        public List<string> LastVisible = new();
        public readonly List<string> Queue = new();
        public readonly SemaphoreSlim Busy = new(1, 1);
    }
    private readonly ConcurrentDictionary<string, string> _haveBeyond = new();      // peer id -> yes
    private uint _nextId;
    private volatile bool _localBeyond;
    private bool _announcedMine = true;
    private TcpListener? _listener;
    private X509Certificate2? _cert;

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";

    public CpdlcSync(INetwork net, ShareSwitch share, Settings settings)
    {
        _net = net;
        _share = share;
        _settings = settings;
        _http = new HttpClient(new HttpClientHandler
        {
            // BeyondATC's own self-signed certificate on this PC (trusted by Windows anyway).
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        }) { Timeout = TimeSpan.FromSeconds(8) };

        net.RegisterPacket<CpdlcHello, CpdlcHello.Codec>();
        net.RegisterPacket<CpdlcRequest, CpdlcRequest.Codec>();
        net.RegisterPacket<CpdlcReply, CpdlcReply.Codec>();

        _d.Add(net.Stream<CpdlcHello>().Subscribe(h =>
        {
            if (h.Peer == _share.SelfId) return;
            if (h.HasBeyondAtc) _haveBeyond[h.Peer] = "yes"; else _haveBeyond.TryRemove(h.Peer, out _);
        }));
        _d.Add(net.Stream<CpdlcRequest>().Subscribe(OnRequest));
        _d.Add(net.Stream<CpdlcReply>().Subscribe(r =>
        {
            if (r.To == _share.SelfId && _pending.TryRemove(r.Id, out var tcs)) tcs.TrySetResult(r.Body);
        }));
        _d.Add(net.Peers.Subscribe(p =>
        {
            var ids = p.Select(x => x.PeerId).ToHashSet();
            foreach (var gone in _haveBeyond.Keys.Where(k => !ids.Contains(k)).ToList()) _haveBeyond.TryRemove(gone, out _);
            Announce();
        }));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(10)).StartWith(0L).Subscribe(_ => Check()));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(2)).Subscribe(_ => LookAll()));
    }

    public void Dispose()
    {
        _cts.Cancel();
        _d.Dispose();
        try { _listener?.Stop(); } catch { }
        _http.Dispose();
    }

    /// <summary>This PC's BeyondATC is the one used: nobody shares ATC, or this PC does.</summary>
    private bool Mine() => _share.CurrentHost(ShareSwitch.Feature.Atc) is not { } h || h == _share.SelfId;

    private void Say(string s) { if (s == LastStatus) return; LastStatus = s; Status?.Invoke(s); Log.Information("[CPDLC] {Status}", s); }

    private void Announce()
    {
        try { _net.SendAll(new CpdlcHello(_share.SelfId, _localBeyond && Mine())); } catch { }
    }

    // ---------------------------------------------------------------------------------------

    /// <summary>Every 10 s: is BeyondATC here? If not, stand in for it while a peer has it.</summary>
    private async void Check()
    {
        try
        {
            if (!_settings.CpdlcShare) { StopServer(); Say("Off"); return; }
            var beyond = _listener == null && await AskBeyondAtc("/acars/system/connect.html?logon=&from=FSCOPILOT&to=SERVER&type=ping&packet=") == "ok";
            if (beyond != _localBeyond || beyond && Mine() != _announcedMine) { _localBeyond = beyond; _announcedMine = Mine(); Announce(); }
            if (beyond && !Mine()) { Say("BeyondATC is open here too, but the other pilot's is used: close it here, or your aircraft talks to it"); return; }
            if (beyond) { Say("BeyondATC is on this PC: the other pilot's aircraft gets copies of its messages"); return; }

            if (_haveBeyond.IsEmpty)
            {
                StopServer();
                Say(Audio.AtcApps.Oldest("SayIntentions") is not null
                    ? "SayIntentions.AI's CPDLC can't be shared: it works through each pilot's own SayIntentions account"
                    : "Waiting for a pilot with BeyondATC");
                return;
            }
            if (_listener == null) StartServer();
        }
        catch (Exception e) { Log.Warning(e, "[CPDLC] Check failed"); }
    }

    private async Task<string?> AskBeyondAtc(string pathAndQuery)
    {
        try
        {
            using var r = await _http.GetAsync($"https://127.0.0.1:{Port}{pathAndQuery}", _cts.Token);
            return await r.Content.ReadAsStringAsync(_cts.Token);
        }
        catch { return null; }
    }

    // ---- the PC with BeyondATC: answer the other pilot --------------------------------------

    private async void OnRequest(CpdlcRequest req)
    {
        if (req.From == _share.SelfId || !_localBeyond || !Mine() || !_settings.CpdlcShare) return;
        string body;
        try { body = await Answer(req.PathAndQuery); }
        catch (Exception e) { body = "error {FS Copilot: " + e.Message + "}"; }
        try { _net.SendAll(new CpdlcReply(req.From, req.Id, body)); } catch { }
    }

    private async Task<string> Answer(string pathAndQuery)
    {
        var i = pathAndQuery.IndexOf('?');
        var q = i >= 0 ? HttpUtility.ParseQueryString(pathAndQuery[(i + 1)..]) : new System.Collections.Specialized.NameValueCollection();
        var path = i >= 0 ? pathAndQuery[..i] : pathAndQuery;
        if (!path.EndsWith("/connect.html", StringComparison.OrdinalIgnoreCase))
            return await AskBeyondAtc(pathAndQuery) ?? "error {BeyondATC not reachable}";   // METAR, ATIS...

        var type = (q["type"] ?? "").ToLowerInvariant();
        var from = q["from"] ?? "";
        switch (type)
        {
            case "poll":
            case "peek":
            {
                var w = _watch.GetOrAdd(from, _ => new Watch { Path = path, Logon = q["logon"] ?? "" });
                w.AskedAt = DateTime.UtcNow;
                await Look(from, w);
                if (type == "peek") return "ok " + string.Join(" ", w.LastVisible);
                string[] give;
                lock (w) { give = w.Queue.ToArray(); w.Queue.Clear(); }
                if (give.Length > 0) Log.Information("[CPDLC] {Callsign}: {Count} message(s) given to the other pilot", from, give.Length);
                return "ok " + string.Join(" ", give);
            }
            case "ping":
                return await AskBeyondAtc(pathAndQuery) ?? "error {BeyondATC not reachable}";
            default:
                // Something the aircraft sends (logon, WILCO, requests, position): the aircraft on
                // this PC sends the same, so this copy is not passed on.
                Log.Information("[CPDLC] Not passed on ({Type} from {Callsign}): the aircraft here sends it", type, from);
                return "ok";
        }
    }

    private async Task Look(string callsign, Watch w)
    {
        if (!await w.Busy.WaitAsync(0)) return;
        try
        {
            var all = await AskBeyondAtc($"{w.Path}?logon={Uri.EscapeDataString(w.Logon)}&from={Uri.EscapeDataString(callsign)}&to=SERVER&type=peek&packet=");
            if (all == null || !all.StartsWith("ok", StringComparison.OrdinalIgnoreCase)) return;
            var now = Messages(all);
            var keys = now.Select(m => m.Key).ToHashSet();
            lock (w)
            {
                if (w.Primed)
                    foreach (var m in now.Where(m => !w.Visible.Contains(m.Key)))
                    {
                        w.Queue.Add(m.Text);
                        Log.Information("[CPDLC] {Callsign}: new message kept for the other pilot", callsign);
                    }
                else if (now.Count > 0)
                    Log.Information("[CPDLC] {Callsign}: {Count} older message(s) not repeated", callsign, now.Count);
                w.Primed = true;
                w.Visible = keys;
                w.LastVisible = now.Select(m => m.Text).ToList();
                if (w.Queue.Count > 50) w.Queue.RemoveRange(0, w.Queue.Count - 50);
            }
        }
        finally { w.Busy.Release(); }
    }

    private void LookAll()
    {
        if (!_localBeyond || !_settings.CpdlcShare) return;
        foreach (var (callsign, w) in _watch)
        {
            if (DateTime.UtcNow - w.AskedAt > TimeSpan.FromMinutes(10)) { _watch.TryRemove(callsign, out _); continue; }
            _ = Look(callsign, w);
        }
    }

    private sealed record Msg(string Key, string Text);

    /// <summary>
    /// Splits "ok {id FROM type {packet}} {...}" into its messages. A peek may carry ids ("{123 EGLL
    /// cpdlc {...}}"); the aircraft's poll expects none, so the id is dropped from the text but
    /// kept in the key.
    /// </summary>
    private static List<Msg> Messages(string reply)
    {
        var list = new List<Msg>();
        int depth = 0, start = -1;
        for (int k = 0; k < reply.Length; k++)
        {
            if (reply[k] == '{') { if (depth++ == 0) start = k; }
            else if (reply[k] == '}' && depth > 0 && --depth == 0)
            {
                var inner = reply.Substring(start + 1, k - start - 1).Trim();
                var text = inner;
                var sp = inner.IndexOf(' ');
                if (sp > 0 && inner[..sp].All(char.IsDigit)) text = inner[(sp + 1)..].TrimStart();
                list.Add(new Msg(inner, "{" + text + "}"));
            }
        }
        return list;
    }

    // ---- the other PC: stand in for BeyondATC --------------------------------------------------

    private void StartServer()
    {
        try
        {
            _cert ??= LoadOrMakeCertificate();
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            Say("Standing in for BeyondATC: CPDLC messages come from the other pilot's BeyondATC");
            _ = Task.Run(AcceptLoop);
        }
        catch (SocketException)
        {
            _listener = null;
            Say($"Port {Port} is used by another program here (BeyondATC?): not standing in");
        }
        catch (Exception e)
        {
            _listener = null;
            Log.Warning(e, "[CPDLC] Could not start");
            Say("Could not start: " + e.Message);
        }
    }

    private void StopServer()
    {
        if (_listener == null) return;
        try { _listener.Stop(); } catch { }
        _listener = null;
    }

    private async Task AcceptLoop()
    {
        var l = _listener;
        while (l != null && !_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            using var ssl = new SslStream(client.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(_cert!, false, System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, false);
            var (method, target, body) = await ReadRequest(ssl);
            if (target == null) return;
            // A form body (POST) carries the same fields as the query.
            if (method == "POST" && body.Length > 0) target += (target.Contains('?') ? "&" : "?") + body;
            var reply = await Forward(target);
            var bytes = Encoding.UTF8.GetBytes(reply);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(head);
            await ssl.WriteAsync(bytes);
            await ssl.FlushAsync();
        }
        catch (Exception e) { Log.Debug(e, "[CPDLC] Request failed"); }
    }

    private static async Task<(string method, string? target, string body)> ReadRequest(Stream s)
    {
        var buf = new byte[16384];
        int n = 0;
        while (n < buf.Length)
        {
            var r = await s.ReadAsync(buf.AsMemory(n));
            if (r == 0) break;
            n += r;
            var text = Encoding.ASCII.GetString(buf, 0, n);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var lines = text[..end].Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return ("", null, "");
            var len = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(p => int.TryParse(p[1].Trim(), out var v) ? v : 0).FirstOrDefault();
            while (n - (end + 4) < len && n < buf.Length)
            {
                var more = await s.ReadAsync(buf.AsMemory(n));
                if (more == 0) break;
                n += more;
            }
            var body = Encoding.UTF8.GetString(buf, end + 4, Math.Max(0, Math.Min(len, n - end - 4)));
            return (parts[0].ToUpperInvariant(), parts[1], body);
        }
        return ("", null, "");
    }

    private async Task<string> Forward(string pathAndQuery)
    {
        var host = _haveBeyond.Keys.FirstOrDefault();
        if (host == null) return "error {no pilot with BeyondATC}";
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            _net.SendAll(new CpdlcRequest(_share.SelfId, id, pathAndQuery));
            var done = await Task.WhenAny(tcs.Task, Task.Delay(10000, _cts.Token));
            return done == tcs.Task ? tcs.Task.Result : "error {the other pilot's BeyondATC did not answer}";
        }
        finally { _pending.TryRemove(id, out _); }
    }

    // ---- certificate: localhost only, trusted by this Windows user ------------------------------

    private static X509Certificate2 LoadOrMakeCertificate()
    {
        X509Certificate2? cert = null;
        if (File.Exists(PfxPath))
        {
            try
            {
                cert = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(PfxPath), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
                if (cert.NotAfter < DateTime.Now.AddDays(30)) cert = null;
            }
            catch { cert = null; }
        }
        if (cert == null)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN={CertName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));   // cannot sign other certificates
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));   // server only
            using var made = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(5));
            var pfx = made.Export(X509ContentType.Pfx);
            File.WriteAllBytes(PfxPath, pfx);
            cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            Log.Information("[CPDLC] Made a localhost certificate {Thumbprint}", cert.Thumbprint);
        }

        // The aircraft only trusts certificates Windows trusts; Windows asks the user once.
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        if (store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count == 0)
        {
            using var pub = X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert));
            store.Add(pub);
            Log.Information("[CPDLC] Certificate added to this user's trusted certificates");
        }
        return cert;
    }
}

/// <summary>Whether this PC has BeyondATC's CPDLC server.</summary>
public record CpdlcHello(string Peer, bool HasBeyondAtc)
{
    public class Codec : IPacketCodec<CpdlcHello>
    {
        public void Encode(CpdlcHello p, BinaryWriter bw) { bw.Write(p.Peer); bw.Write(p.HasBeyondAtc); }
        public CpdlcHello Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean());
    }
}

/// <summary>An aircraft's ACARS request, for the PC with BeyondATC.</summary>
public record CpdlcRequest(string From, uint Id, string PathAndQuery)
{
    public class Codec : IPacketCodec<CpdlcRequest>
    {
        public void Encode(CpdlcRequest p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.Id); bw.Write(p.PathAndQuery); }
        public CpdlcRequest Decode(BinaryReader br) => new(br.ReadString(), br.ReadUInt32(), br.ReadString());
    }
}

/// <summary>The answer, for the PC that asked.</summary>
public record CpdlcReply(string To, uint Id, string Body)
{
    public class Codec : IPacketCodec<CpdlcReply>
    {
        public void Encode(CpdlcReply p, BinaryWriter bw) { bw.Write(p.To); bw.Write(p.Id); bw.Write(p.Body); }
        public CpdlcReply Decode(BinaryReader br) => new(br.ReadString(), br.ReadUInt32(), br.ReadString());
    }
}
