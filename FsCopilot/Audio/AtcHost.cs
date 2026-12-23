namespace FsCopilot.Audio;

using Network;
using Simulation;

/// <summary>
/// The hosting side of ATC audio: which app to capture, and capturing it while this peer
/// hosts. The target is the user's preferred app if it is running, else the first known app
/// found; the process is watched, not the audio - loopback goes silent when its process
/// exits, so exit is detected by the process and capture re-attached when it returns.
/// Attaching to a silent app works, so nothing waits for ATC to speak first.
/// </summary>
public sealed class AtcHost : IDisposable
{
    public enum Phase { Waiting, Capturing, Closed, Unsupported }

    public sealed record Status(Phase Phase, string? App, bool MixerMuted);

    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    private readonly INetwork _net;
    private readonly ShareSwitch _share;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<Status> _status = new(new Status(Phase.Waiting, null, false));
    private readonly BehaviorSubject<IReadOnlyList<AtcApps.App>> _detected = new([]);
    private readonly Lock _lock = new();
    private AtcCapture? _capture;
    private string? _captureExe;
    private string? _closedApp;
    private uint _seq;
    private volatile bool _active;
    private volatile bool _unsupported;

    /// <summary>Exe name the user picked, or null for whichever known app is running. A preference, not a lock.</summary>
    public string? PreferredApp { get; set; }

    public IObservable<Status> CurrentStatus => _status.DistinctUntilChanged();
    public IObservable<IReadOnlyList<AtcApps.App>> Detected => _detected;

    /// <summary>
    /// Every process that is making sound, for the "Other…" list. Enumerating them is expensive
    /// enough not to want it on a timer, so it is asked for once, when the user opens the list.
    /// Call it off the UI thread.
    /// </summary>
    public IReadOnlyList<AtcApps.App> ListAudioSessions() => AtcApps.AudioSessionProcesses();

    // A350: the ATC app plays at the aircraft's COM volume (the louder side); its mixer level is
    // set to this pilot's side's share. The capture divides the mixer level out, up to x10, so
    // the other pilot gets the same audio whatever is set here: hence the 10 % floor.
    private readonly RadioVolume _radio;
    private readonly Settings _settings;
    private float? _userMixer;
    private float _lastShare;

    public AtcHost(INetwork net, ShareSwitch share, Settings settings, RadioVolume radio)
    {
        _radio = radio;
        _settings = settings;
        radio.Changed += () => { lock (_lock) ApplyRadio(); };
        _net = net;
        _share = share;
        PreferredApp = settings.AtcApp;

        _d.Add(share.Host(ShareSwitch.Feature.Atc)
            .Subscribe(host =>
            {
                var active = host == share.SelfId;
                if (active == _active) return;
                _active = active;
                Log.Information("[Atc] Hosting {State}", active ? "started" : "stopped");
                if (!active) Detach();
                else Tick();
            }));

        _d.Add(Observable.Interval(Poll).StartWith(0L).Subscribe(_ => Tick()));
    }

    public void Dispose()
    {
        _d.Dispose();
        Detach();
        _status.OnCompleted();
        _detected.OnCompleted();
    }

    /// <summary>The app that would be, or is being, captured right now.</summary>
    public AtcApps.App? Target(IReadOnlyList<AtcApps.App> detected)
    {
        if (PreferredApp is { } preferred)
        {
            if (AtcApps.Oldest(preferred) is { } pid) return new AtcApps.App(preferred, pid, preferred);
        }
        return detected.Count > 0 ? detected[0] : null;
    }

    private void Tick()
    {
        try
        {
            var detected = AtcApps.DetectedKnown();
            _detected.OnNext(detected);

            lock (_lock)
            {
                if (!_active) return;

                if (_capture is { } capture)
                {
                    var exited = !AtcApps.IsAlive(capture.Pid);
                    var target = Target(detected);
                    if (!exited && target?.Pid == capture.Pid)
                    {
                        _status.OnNext(new Status(Phase.Capturing, _captureExe, capture.MixerMuted));
                        return;
                    }
                    Log.Information("[Atc] {App} {Why}", _captureExe, exited ? "closed" : "is no longer the target");
                    _closedApp = exited ? _captureExe : null;
                    Detach();
                }

                var next = Target(detected);
                if (next is null)
                {
                    _status.OnNext(_closedApp is { } closed ? new Status(Phase.Closed, closed, false) : new Status(Phase.Waiting, null, false));
                    return;
                }
                Attach(next);
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "[Atc] Host tick failed");
        }
    }

    private void Attach(AtcApps.App app)
    {
        try
        {
            _capture = new AtcCapture(app.Pid, Send);
            _captureExe = app.Exe;
            _closedApp = null;
            _unsupported = false;
            Log.Information("[Atc] Capturing {App} (pid {Pid})", app.Exe, app.Pid);
            _userMixer = null;
            ApplyRadio();
            _status.OnNext(new Status(Phase.Capturing, app.Exe, false));
        }
        catch (Exception e)
        {
            // Process loopback needs Windows 10 2004 or later; anything else is logged once.
            if (!_unsupported) Log.Warning(e, "[Atc] Could not capture {App}", app.Exe);
            _unsupported = true;
            _capture = null;
            _status.OnNext(new Status(Phase.Unsupported, app.Exe, false));
        }
    }

    private void ApplyRadio()
    {
        if (_capture is not { } capture) return;
        try
        {
            if (_userMixer is null)
            {
                var now = AtcApps.SessionVolume(capture.Pid).Volume;
                // Still at the level FS Copilot left (closed or crashed before putting it back):
                // the pilot's own level is the one saved then.
                var left = _settings.AtcAppMixerSet >= 0 && Math.Abs(now - _settings.AtcAppMixerSet) < 0.01f;
                _userMixer = left && _settings.AtcAppMixer > 0 ? _settings.AtcAppMixer : now;
                if (left) Log.Information("[Atc] The ATC app was still at FS Copilot's level: using your own, {Level:0}%", _userMixer * 100);
            }
            else if (_settings.AtcAppMixerSet >= 0 && _lastShare > 0)
            {
                // Moved by hand in the Windows mixer since: that is the pilot's new own level.
                var now = AtcApps.SessionVolume(capture.Pid).Volume;
                if (Math.Abs(now - _settings.AtcAppMixerSet) >= 0.01f)
                {
                    _userMixer = Math.Clamp(now / _lastShare, 0f, 1f);
                    Log.Information("[Atc] ATC app volume changed by hand: your own level is now {Level:0}%", _userMixer * 100);
                }
            }
            _lastShare = Math.Max(0.1f, _radio.Factor);
            var level = Math.Clamp(_userMixer.Value * _lastShare, 0f, 1f);
            if (Math.Abs(level - _settings.AtcAppMixerSet) < 0.001f && Math.Abs(_userMixer.Value - _settings.AtcAppMixer) < 0.001f) return;
            AtcApps.SetSessionVolume(capture.Pid, level);
            capture.MixerSetTo(level);
            _settings.AtcAppMixer = _userMixer.Value;
            _settings.AtcAppMixerSet = level;
            _settings.Save();
        }
        catch (Exception e) { Log.Debug("[Atc] Could not set the ATC app's volume: {Message}", e.Message); }
    }

    private void Detach()
    {
        lock (_lock)
        {
            if (_capture is { } c && _userMixer is { } user)
            {
                try { AtcApps.SetSessionVolume(c.Pid, user); } catch { }
                _settings.AtcAppMixerSet = -1;
                _settings.Save();
            }
            _userMixer = null;
            _capture?.Dispose();
            _capture = null;
            _captureExe = null;
        }
    }

    private void Send(byte[] opus, int length)
    {
        var frame = new byte[length];
        Array.Copy(opus, frame, length);
        try { _net.SendAll(new AtcFrame(_share.SelfId, _seq++, frame), Delivery.Unreliable); }
        catch (Exception e) { Log.Error(e, "[Atc] Could not send a frame"); }
    }
}
