namespace FsCopilot.Views;

using Accessibility;
using Splat;
using ViewModels;

public partial class MainWindow : Window
{
    private const double RowSpacing = 10;

    private readonly double _baseHeight;
    private readonly Border _notesCard;

    public MainWindow()
    {
        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
                vm.CopyRequested += code => Clipboard?.SetTextAsync(code) ?? Task.CompletedTask;
        };

        // Land in the join box and say the app and your code. Problems are not summed up here:
        // the simulator checks report a quarter second later and speak for themselves.
        Opened += (_, _) =>
        {
            CodeBox.Focus();
            // After a moment, for when this is the first window (a restart from Settings): said
            // at once, no screen reader has looked at the window yet to hear it.
            if (DataContext is MainViewModel vm)
                Avalonia.Threading.DispatcherTimer.RunOnce(
                    () => Announcer.Say(vm.OpeningLine()), TimeSpan.FromMilliseconds(700));
        };

        _baseHeight = Height;

        // The cards are drawn up into the title bar, so there is no bar left to grab: a press on
        // any empty part of the window (not a control, list or scroll bar) moves it instead.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            for (var v = e.Source as Avalonia.Visual; v is not null && v != this; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
                if (v is Button or Avalonia.Controls.Primitives.ToggleButton or ToggleSwitch or TextBox or Slider
                    or ComboBox or ListBox or ListBoxItem or NumericUpDown or SelectableTextBlock
                    or Avalonia.Controls.Primitives.ScrollBar)
                    return;
            BeginMoveDrag(e);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);

        // A350 extras: options folded in the card, the header sums them up. The card shows only
        // with the A350 loaded (or before any aircraft is).
        A350Expander.Content = A350.A350Options.Build();
        void ShowA350() => Avalonia.Threading.Dispatcher.UIThread.Post(() => A350Summary.Text = A350.A350Helper.Summary());
        ShowA350();
        A350.A350Helper.Changed += ShowA350;
        if (Locator.Current.GetService<Connection.SimClient>() is { } sim)
            sim.Aircraft.Subscribe(a => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                A350Card.IsVisible = string.IsNullOrEmpty(a) || A350.A350Helper.Supports(a)));

        // What this pilot hears through their own radio panel (A350).
        if (Locator.Current.GetService<Audio.RadioVolume>() is { } radio)
        {
            void ShowRadio() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                RadioStatus.Text = radio.Status;
                RadioStatus.IsVisible = radio.Status.Length > 0;
            });
            ShowRadio();
            radio.StatusChanged += ShowRadio;
        }

        WatchServer();

        // Where the aircraft's position comes from.
        if (Locator.Current.GetService<Simulation.PositionAuthority>() is { } position &&
            Locator.Current.GetService<Settings>() is { } s6)
        {
            PositionAutoSwitch.IsChecked = s6.PositionAuto;
            PositionAutoSwitch.IsCheckedChanged += (_, _) =>
            {
                s6.PositionAuto = PositionAutoSwitch.IsChecked == true;
                s6.Save();
                position.AutoChanged();
            };
            void ShowPosition() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                PositionStatus.Text = position.Status;
                PositionStatus.IsVisible = position.Status.Length > 0;
            });
            ShowPosition();
            position.Changed += ShowPosition;
        }

        // Both pilots on one seat, or different builds: said in the Connection card.
        if (Locator.Current.GetService<Simulation.CrewCheck>() is { } crew)
        {
            void ShowCrew() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var said = CrewProblem.Text ?? "";
                CrewProblem.Text = crew.Problem;
                CrewProblem.IsVisible = crew.Problem.Length > 0;
                if (crew.Problem.Length > 0 && crew.Problem != said) Announcer.Say(crew.Problem);
            });
            ShowCrew();
            crew.Changed += ShowCrew;
        }

        // ATC voice: both pilots talk to the ATC app.
        if (Locator.Current.GetService<Audio.AtcVoice>() is { } voice &&
            Locator.Current.GetService<Settings>() is { } s2)
        {
            void ShowKey()
            {
                AtcMyPttText.Text = $"My push-to-talk: {Audio.AtcVoice.Ptt.Parse(s2.AtcMyPtt, s2.AtcPttKey).Name}";
                AtcPttText.Text = $"ATC app's key: {Audio.AtcVoice.KeyName(s2.AtcPttKey)}";
                ToolTip.SetTip(AtcPttText, "The key the ATC app listens to. FS Copilot presses it for the other pilot when the ATC app runs on this PC.");
            }
            AtcTalkBox.IsChecked = s2.AtcTalk;
            AtcTalkBox.IsCheckedChanged += (_, _) => { s2.AtcTalk = AtcTalkBox.IsChecked == true; s2.Save(); };
            ShowKey();
            AtcMyPttButton.Click += async (_, _) =>
            {
                AtcMyPttText.Text = "Press your push-to-talk: a key, mouse button or joystick button…";
                AtcMyPttButton.IsEnabled = false;
                var p = await Task.Run(() => Audio.AtcVoice.WaitForPtt(keysOnly: false));
                if (p is { } got) { s2.AtcMyPtt = got.ToString(); s2.Save(); }
                AtcMyPttButton.IsEnabled = true;
                ShowKey();
            };
            AtcPttButton.Click += async (_, _) =>
            {
                AtcPttText.Text = "Press the ATC app's push-to-talk key…";
                AtcPttButton.IsEnabled = false;
                var p = await Task.Run(() => Audio.AtcVoice.WaitForPtt(keysOnly: true));
                if (p is { Joy: < 0, Vk: > 6 } got) { s2.AtcPttKey = got.Vk; s2.Save(); }
                AtcPttButton.IsEnabled = true;
                ShowKey();
            };
            void ShowVoice(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => AtcVoiceStatus.Text = t);
            ShowVoice(voice.LastStatus);
            voice.Status += ShowVoice;
        }

        // CPDLC.
        if (Locator.Current.GetService<Simulation.CpdlcSync>() is { } cpdlc &&
            Locator.Current.GetService<Settings>() is { } s3)
        {
            CpdlcBox.IsChecked = s3.CpdlcShare;
            CpdlcBox.IsCheckedChanged += (_, _) => { s3.CpdlcShare = CpdlcBox.IsChecked == true; s3.Save(); };
            void ShowCpdlc(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => CpdlcStatus.Text = t);
            ShowCpdlc(cpdlc.LastStatus);
            cpdlc.Status += ShowCpdlc;
        }

        // iniBuilds jetways (in the GSX card).
        if (Locator.Current.GetService<Simulation.JetwaySync>() is { } jw &&
            Locator.Current.GetService<Settings>() is { } s4)
        {
            JetwayBox.IsChecked = s4.JetwayShare;
            JetwayBox.IsCheckedChanged += (_, _) => { s4.JetwayShare = JetwayBox.IsChecked == true; s4.Save(); };
            void ShowJw(string t) => Avalonia.Threading.Dispatcher.UIThread.Post(() => JetwayStatus.Text = t);
            ShowJw(jw.LastStatus);
            jw.Status += ShowJw;
        }

        // A350 EFB seat option, set by the bridge on this PC's tablets.
        if (Locator.Current.GetService<Connection.PanelServer>() is { } panelServer &&
            Locator.Current.GetService<Settings>() is { } s5)
        {
            // Always one of the two: the switch overrides the seat the EFB has saved.
            if (s5.Seat is not ("cpt" or "fo")) { s5.Seat = "cpt"; s5.Save(); }
            SeatSwitch.IsChecked = s5.Seat == "fo";
            panelServer.SetSeat(s5.Seat);
            // One seat for everything: the sticks (A350Keys) follow this switch too.
            void SticksFollow()
            {
                var want = s5.Seat == "fo" ? "FO" : "CPT";
                if (A350.A350Helper.Available && A350.A350Helper.Seat != want) A350.A350Helper.Seat = want;
            }
            SticksFollow();
            SeatSwitch.IsCheckedChanged += (_, _) =>
            {
                s5.Seat = SeatSwitch.IsChecked == true ? "fo" : "cpt";
                s5.Save();
                panelServer.SetSeat(s5.Seat);
                SticksFollow();
                Locator.Current.GetService<Simulation.CrewCheck>()?.SeatChanged();
                // ATC is heard through this seat's radio panel.
                Locator.Current.GetService<Audio.RadioVolume>()?.Update();
            };
        }

        // GSX card.
        if (Locator.Current.GetService<Simulation.GsxSync>() is { } gsx &&
            Locator.Current.GetService<Settings>() is { } settings)
        {
            GsxShareBox.IsChecked = settings.GsxShare;
            GsxPushBox.IsChecked = settings.GsxPushback;
            GsxShareBox.IsEnabled = GsxPushBox.IsEnabled = gsx.Found;
            GsxShareBox.IsCheckedChanged += (_, _) => { settings.GsxShare = GsxShareBox.IsChecked == true; settings.Save(); };
            GsxPushBox.IsCheckedChanged += (_, _) => { settings.GsxPushback = GsxPushBox.IsChecked == true; settings.Save(); };
            void ShowGsx(string s) => Avalonia.Threading.Dispatcher.UIThread.Post(() => GsxStatus.Text = s);
            ShowGsx(gsx.LastStatus);
            gsx.Status += ShowGsx;
        }

        // Hoppie card (Hurfi): the host's logon goes upstream for both aircraft. On and off restart
        // FS Copilot, which asks for administrator rights at start while Hoppie is on.
        if (Locator.Current.GetService<Hoppie.HoppieSettingsStore>() is { } hoppieSettings &&
            Locator.Current.GetService<Hoppie.HoppieProxyService>() is { } hoppie &&
            Locator.Current.GetService<Hoppie.HoppieTransparentCaptureManager>() is { } hoppieCapture &&
            Locator.Current.GetService<Hoppie.SessionRole>() is { } sessionRole)
        {
            HoppieLogonBox.Text = hoppieSettings.Current.UpstreamLogon;
            void ShowHoppie() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var s = hoppieSettings.Current;
                HoppieToggle.Content = s.Enabled ? "Turn Hoppie off" : "Turn Hoppie on";
                HoppieLogonBox.IsEnabled = !sessionRole.IsJoiner;
                HoppieStatus.Text = HoppieText(s, hoppie.CurrentStatus.Message, hoppieCapture.Current.HostsOverrideInstalled,
                    sessionRole.IsJoiner);
            });
            ShowHoppie();
            hoppie.StatusChanged.Subscribe(_ => ShowHoppie());
            hoppieCapture.Changes.Subscribe(_ => ShowHoppie());
            sessionRole.Changes.Subscribe(_ => ShowHoppie());

            void SaveHoppie(bool enabled) => hoppieSettings.Save(hoppieSettings.Current with
            {
                Enabled = enabled,
                TransparentCaptureEnabled = enabled,
                RecorderModeEnabled = false,
                AdminCaptureOptInVersion = 1,
                UpstreamLogon = HoppieLogonBox.Text ?? string.Empty
            });
            HoppieLogonBox.LostFocus += (_, _) =>
            {
                if ((HoppieLogonBox.Text ?? string.Empty).Trim() == hoppieSettings.Current.UpstreamLogon) return;
                SaveHoppie(hoppieSettings.Current.Enabled);
                Announcer.Say("Hoppie logon saved.");
            };
            HoppieToggle.Click += (_, _) =>
            {
                var on = !hoppieSettings.Current.Enabled;
                SaveHoppie(on);
                App.RestartRequested = true;
                Announcer.Say(on ? "Hoppie on. Restarting." : "Hoppie off. Restarting.");
                if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown();
            };
        }

        // Increase window height when profile notes are visible (SamiSaleh98)
        _notesCard = this.FindControl<Border>("NotesCard")!;
        _notesCard.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty || e.Property == IsVisibleProperty) UpdateHeight();
        };
    }

    /// <summary>
    /// The connection server's name must resolve, or nobody can join and nothing says why: checked
    /// now and every 30 s, shown in the Connection card while it fails. Not in IP direct mode.
    /// </summary>
    private void WatchServer()
    {
        var cfg = ConnectionConfig.Load();
        if (cfg.ConnectionMode == ConnectionModes.IpDirect || string.IsNullOrWhiteSpace(cfg.ServerAddress)) return;
        var host = cfg.ServerAddress.Trim();
        async Task Check()
        {
            string? problem = null;
            try
            {
                var ips = await System.Net.Dns.GetHostAddressesAsync(host);
                if (ips.Length == 0) problem = "no address";
            }
            catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode is System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData)
            {
                problem = "not found";
            }
            catch (Exception) { problem = "offline"; }
            var text = problem switch
            {
                null => "",
                "offline" => $"Can't reach the server {host}: check your internet connection.",
                _ => $"The server {host} doesn't exist: check the server address in Settings (normally p2p.fscopilot.com).",
            };
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                ServerProblem.Text = text;
                ServerProblem.IsVisible = text.Length > 0;
            });
        }
        _ = Check();
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => _ = Check();
        timer.Start();
    }

    // The window scrolls now: it no longer grows for the profile notes.
    private void UpdateHeight() { }

    private static string HoppieText(Hoppie.HoppieSettings s, string proxy, bool redirect, bool joiner)
    {
        if (!s.Enabled) return "Off. FS Copilot doesn't ask for administrator rights for Hoppie.";
        if (!Hoppie.HoppieTransparentCaptureManager.IsAdministrator)
            return "On, but not running as administrator: restart FS Copilot and accept the prompt.";
        var role = joiner ? "Using the host's logon." :
            string.IsNullOrWhiteSpace(s.UpstreamLogon) ? "No logon yet: the host needs one." : "Host: this logon goes to Hoppie.";
        var capture = redirect ? "Redirect active for this session." : "The redirect goes in when a session starts.";
        return $"{role} {capture} {proxy}";
    }

    /// <summary>
    /// Connection settings again. Server, ID and connection type are fixed when the network
    /// starts, so saving restarts FS Copilot (which leaves any session); Escape cancels.
    /// </summary>
    private async void OnSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var vm = new LoginViewModel { SaveLabel = "Save and restart" };
        var dialog = new LoginWindow { DataContext = vm, CloseOnEscape = true };
        vm.Completed += () =>
        {
            App.RestartRequested = true;
            Announcer.Say("Saved. Restarting.");
            dialog.Close();
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        };
        await dialog.ShowDialog(this);
    }
}
