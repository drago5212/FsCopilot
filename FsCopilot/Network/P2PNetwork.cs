namespace FsCopilot.Network;

using System.Linq;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using Open.Nat;

public sealed class P2PNetwork : INetwork, IDisposable
{
    private const int StunPort = 3480;

    private static readonly TimeSpan IntroduceInterval = TimeSpan.FromSeconds(20);

    private static readonly byte[] LeftPayload = "left"u8.ToArray();
    
    private readonly CancellationTokenSource _cts = new();
    private readonly EventBasedNatPunchListener _natListener = new();
    private readonly EventBasedNetListener _netListener = new();
    private readonly ConcurrentDictionary<Type, object> _streams = new();
    private readonly Subject<Unit> _publish = new();
    private readonly Codecs _codecs = new Codecs()
            .Add<PeerTags, PeerTags.Codec>();
    
    private readonly ConcurrentDictionary<string, string> _peerNames = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectionResult>> _connectWaiters = new(StringComparer.Ordinal);
    
    // Sliding-window packet loss tracking (local EMA, no wire change)
    private readonly ConcurrentDictionary<string, PacketLossTracker> _lossTrackers = new(StringComparer.Ordinal);
    
    private readonly string _host;
    private readonly string _peerId;
    private readonly string _selfName;
    private readonly bool _autoConnect;
    private readonly NetManager _net;

    private IPEndPoint? _stunEndpoint;
    private int _connecting;
    private readonly BehaviorSubject<int> _connectingCount = new(0);
    private readonly Subject<string> _peerLeft = new();

    public IObservable<ICollection<Peer>> Peers { get; }

    public IObservable<bool> Connecting => _connectingCount.Select(n => n > 0).DistinctUntilChanged();

    public IObservable<string> PeerLeft => _peerLeft;

    public P2PNetwork(string host, string peerId, string name, bool autoConnect = true)
    {
        _host = host;
        _peerId = peerId;
        _selfName = name;
        _autoConnect = autoConnect;

        _net = new(_netListener)
        {
            NatPunchEnabled = true,
            UnconnectedMessagesEnabled = true,
            DisconnectTimeout = 15000,
            ChannelsCount = Transport.ChannelsCount
        };
        _net.NatPunchModule.Init(_natListener);

        _natListener.NatIntroductionSuccess += OnNatIntroduction;
        _netListener.ConnectionRequestEvent += OnConnectionRequest;
        _netListener.PeerConnectedEvent += OnConnectionSuccess;
        _netListener.PeerDisconnectedEvent += OnPeerDisconnected;
        _netListener.NetworkReceiveEvent += OnMessage;
        _netListener.NetworkReceiveUnconnectedEvent += OnUnconnected;

        var peers = new List<NetPeer>();
        Peers = Observable.Interval(TimeSpan.FromSeconds(1))
            .ObserveOn(TaskPoolScheduler.Default)
            .Select(_ =>
            {
                _net.GetPeersNonAlloc(peers,
                    ConnectionState.Connected | ConnectionState.Outgoing | ConnectionState.EndPointChange);
                return peers
                    .Where(p => p.Tag is string)
                    .Select(p =>
                    {
                        var peerId = (string)p.Tag;
                        var tracker = _lossTrackers.GetOrAdd(peerId, _ => new PacketLossTracker());
                        var loss = tracker.RecordPercent(p.Statistics.PacketLossPercent);
                        
                        return new Peer(
                            peerId,
                            _peerNames.TryGetValue(peerId, out var peerName) ? peerName : string.Empty,
                            p.Ping,
                            loss,
                            Peer.TransportKind.Direct,
                            Connected: p.ConnectionState != ConnectionState.Outgoing);
                    })
                    .ToArray();
            })
            .Publish()
            .RefCount();
        
        Stream<PeerTags>().Subscribe(OnPeerTags, _cts.Token);

        Task.Run(() => Start(_cts.Token), _cts.Token);
        Task.Run(() => Loop(_cts.Token), _cts.Token);
        Task.Run(() => IntroduceLoop(_cts.Token), _cts.Token);
    }

    public void ResetPacketLoss()
    {
        foreach (var t in _lossTrackers.Values)
            t.Reset();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _net.Stop();
        _publish.OnCompleted();

        foreach (var subj in _streams.Values)
        {
            var mi = subj.GetType().GetMethod("OnCompleted");
            mi?.Invoke(subj, null);
        }
    }

    private async Task Start(CancellationToken ct)
    {
        var portMapper = PortMapper.Upnp;
        var device = await GetNat(portMapper, ct);
        if (device == null)
        {
            portMapper = PortMapper.Pmp;
            await GetNat(portMapper, ct);
        }
        
        if (device != null)
        {
            try
            {
                _net.Start(device.LocalAddress, IPAddress.IPv6Any, 0);
                Log.Information("[Peer2Peer] BIND {Address}", device.LocalAddress);
            }
            catch (Exception)
            {
                _net.Start();
            }
        }
        else
        {
            _net.Start();
            return;
        }

        try
        {
            await device.CreatePortMapAsync(new(Protocol.Udp, _net.LocalPort, _net.LocalPort, "FS Copilot"));
            Log.Information("[Peer2Peer] {Mapper} {Host} -> {Address}", portMapper == PortMapper.Upnp ? "UPnP" : "NAT-PMP", 
                device.HostEndPoint.Address, new IPEndPoint(device.LocalAddress, _net.LocalPort));
        }
        catch { /* ignore */ }
    }

    private static async Task<NatDevice?> GetNat(PortMapper mapper, CancellationToken ct)
    {
        try
        {
            var discoverer = new NatDiscoverer();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            return await discoverer.DiscoverDeviceAsync(mapper, timeoutCts);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();

                await Task.Delay(15, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e) { Log.Error(e, "[Peer2Peer] Loop error"); }
        }
    }

    private async Task IntroduceLoop(CancellationToken ct)
    {
        await Task.Delay(1000, ct);
        // A failure waits before trying again, longer each time (2 s up to a minute), and is
        // logged once with its details, then only as a count: an unknown server address used
        // to retry with no pause and write a stack trace thousands of times a second.
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnsureIntroduced(ct);
                if (failures > 0) Log.Information("[Peer2Peer] Introduction works again after {Count} failures", failures);
                failures = 0;
                await Task.Delay(IntroduceInterval, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e)
            {
                failures++;
                if (failures == 1) Log.Error(e, "[Peer2Peer] Failed to introduce");
                else if (failures % 20 == 0) Log.Warning("[Peer2Peer] Still failing to introduce ({Count} tries): {Message}", failures, e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 * failures)), ct); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private void OnNatIntroduction(IPEndPoint endpoint, NatAddressType type, string token)
    {
        var parts = token.Split('|');
        if (parts.Length < 3) return;
        
        var targetPeer = parts.Skip(1).First(p => p != _peerId);
        Log.Debug("[Peer2Peer] NAT {Peer} -> {Address}",targetPeer, endpoint);

        var peer = _net.Connect(endpoint, $"{_peerId}|{targetPeer}|{_codecs.Schema}");
        if (peer == null) return; // already awaiting
        peer.Tag = targetPeer;
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        var token = request.Data.GetString();
        var parts = token.Split("|");
        if (parts.Length < 3) { request.Reject(); return; }
        var targetPeer = parts.First(p => p != _peerId);
        var schema = parts[2];
        if (!_codecs.Schema.Equals(schema))
        {
            request.Reject(NetDataWriter.FromString(_peerId)); 
            return;
        }

        var peer = request.Accept();
        peer.Tag = targetPeer;
    }

    private void OnConnectionSuccess(NetPeer peer)
    {
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] CON {Peer} -> {Address} (mtu {Mtu})", peerId, new IPEndPoint(peer.Address, peer.Port), peer.Mtu);

        if (!string.IsNullOrEmpty(peerId) && _connectWaiters.TryGetValue(peerId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Success);
        
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);

        var peerList = new PeerTags(peers
            .Where(p => p.Tag is string)
            .Select(p => new PeerTags.Tag(
                (string)p.Tag,
                _peerNames.TryGetValue((string)p.Tag, out var peerName) ? peerName : string.Empty))
            .Prepend(new(_peerId, _selfName))
            .ToArray());

        var data = _codecs.Encode(peerList);
        if (data.Length == 0) return;
        peer.Send(data, DeliveryMethod.ReliableUnordered);
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (info.Reason == DisconnectReason.PeerToPeerConnection) return;
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] DIS {PeerId} -> {Address} ({Reason})",
            peerId, new IPEndPoint(peer.Address, peer.Port), info.Reason);

        if (string.IsNullOrEmpty(peerId))
            return;

        // Clean up loss tracker on disconnect
        _lossTrackers.TryRemove(peerId, out _);
        if (info.Reason == DisconnectReason.RemoteConnectionClose && IsLeft(info.AdditionalData))
        {
            Log.Debug("[Peer2Peer] LEFT {PeerId}", peerId);
            _peerLeft.OnNext(peerId);
        }

        if (info.Reason == DisconnectReason.ConnectionRejected)
        {
            if (_connectWaiters.TryGetValue(peerId, out var tcs))
                tcs.TrySetResult(ConnectionResult.Rejected);

            Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", peerId, "VERSION_MISMATCH");
            return;
        }

        // If we were waiting for this connection and it died -> fail
        if (_connectWaiters.TryGetValue(peerId, out var waiter))
            waiter.TrySetResult(ConnectionResult.Failed);
    }

    private void OnMessage(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        var packet = _codecs.Decode(reader);
        if (packet == null)
        {
            Log.Error("[Peer2Peer] An error occurred while decoding message {Data}", reader.RawData);
            return;
        }

        if (!_streams.TryGetValue(packet.GetType(), out var subjObj)) return;
        var onNextMethod = subjObj.GetType().GetMethod("OnNext");
        onNextMethod!.Invoke(subjObj, [packet]);
    }
    
    private void OnUnconnected(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
    {
        if (type != UnconnectedMessageType.BasicMessage)
        {
            reader.Recycle();
            return;
        }

        var msg = reader.GetString();
        reader.Recycle();

        // REJECT|selfId|targetId|NOT_FOUND
        if (!msg.StartsWith("REJECT|", StringComparison.Ordinal)) return;

        var parts = msg.Split('|');
        if (parts.Length < 4) return;

        var selfId = parts[1];
        var targetId = parts[2];
        var reason = parts[3];

        Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", targetId, reason);
        // If Connect(targetId) is waiting — resolve immediately
        if (_connectWaiters.TryGetValue(targetId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Failed);
    }

    private void OnPeerTags(PeerTags tags)
    {
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);
        
        foreach (var tag in tags.Peers)
        {
            if (tag.PeerId == _peerId) continue;
            _peerNames.AddOrUpdate(tag.PeerId, tag.Name, (_, _) => tag.Name);
            
            // A peer's tag is set just after the poll thread creates it, so it can still be null here;
            // a throw on this pool thread would end the process.
            if (_autoConnect && !peers.Any(p => p.Tag as string == tag.PeerId)) AskIntroduce(tag.PeerId);
        }
    }

    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        if (target.Trim().Equals(_peerId, StringComparison.OrdinalIgnoreCase)) return ConnectionResult.Failed;
        // Already connected?
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Connected);
        if (peers.Any(p => (p.Tag as string) == target))
            return ConnectionResult.Success;

        var tcs = new TaskCompletionSource<ConnectionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_connectWaiters.TryAdd(target, tcs))
            return ConnectionResult.Failed;

        _connectingCount.OnNext(Interlocked.Increment(ref _connecting));
        try
        {
            await EnsureIntroduced(ct).ConfigureAwait(false);

            AskIntroduce(target);

            using var reg = ct.Register(
                static s => ((TaskCompletionSource<ConnectionResult>)s!).TrySetResult(ConnectionResult.Failed),
                tcs);

            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ConnectionResult.Failed;
        }
        catch (InvalidOperationException)
        {
            return ConnectionResult.Failed;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Peer2Peer] Connect failed");
            return ConnectionResult.Failed;
        }
        finally
        {
            _connectWaiters.TryRemove(target, out _);
            _connectingCount.OnNext(Interlocked.Decrement(ref _connecting));
        }
    }

    private static bool IsLeft(NetPacketReader? data)
    {
        if (data == null || data.AvailableBytes != LeftPayload.Length) return false;
        var bytes = new byte[LeftPayload.Length];
        data.GetBytes(bytes, bytes.Length);
        return bytes.AsSpan().SequenceEqual(LeftPayload);
    }

    public void Disconnect()
    {
        _net.DisconnectAll(LeftPayload, 0, LeftPayload.Length);
        _net.TriggerUpdate();
    }

    public void DrainDisconnect(TimeSpan grace)
    {
        var waited = Stopwatch.StartNew();
        while (_net.GetPeersCount(ConnectionState.Any) > 0 && waited.Elapsed < grace)
            Thread.Sleep(5);
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull =>
        SendAll(packet, unreliable ? Delivery.Sequenced : Delivery.Reliable);

    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull
    {
        var data = _codecs.Encode(packet);
        if (data.Length == 0) return;
        var (channel, method) = Transport.Map(delivery);
        _net.SendToAll(data, channel, method);
    }

    public IObservable<TPacket> Stream<TPacket>() =>
        ((IObservable<TPacket>)_streams.GetOrAdd(typeof(TPacket), _ => new Subject<TPacket>()))
        .ObserveOn(TaskPoolScheduler.Default);

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new() =>
        _codecs.Add<TPacket, TCodec>();
    
    private async Task<IPEndPoint?> ResolveStunEndpoint(CancellationToken ct)
    {
        try
        {
            var ips = await Dns.GetHostAddressesAsync(_host, ct);
            var ip = ips.FirstOrDefault(x =>
                x.AddressFamily is AddressFamily.InterNetworkV6 or AddressFamily.InterNetwork);
            return ip is null ? null : new IPEndPoint(ip, StunPort);
        }
        catch
        {
            return null;
        }
    }

    private async Task EnsureIntroduced(CancellationToken ct)
    {
        if (_stunEndpoint is null)
            _stunEndpoint = await ResolveStunEndpoint(ct);

        if (_stunEndpoint is null)
            throw new InvalidOperationException("STUN endpoint resolution failed");
        _net.NatPunchModule.SendNatIntroduceRequest(_stunEndpoint, _peerId);
    }

    private void AskIntroduce(string targetPeerId)
    {
        if (_stunEndpoint == null) return;
        _net.SendUnconnectedMessage(NetDataWriter.FromString($"CALL|{_peerId}|{targetPeerId}"), _stunEndpoint);
        Log.Debug("[Peer2Peer] DIR {SelfId} -> {TargetId}", _peerId, targetPeerId);
    }
}