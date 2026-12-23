namespace FsCopilot;

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Audio;
using Connection;
using Hoppie;
using Microsoft.Extensions.DependencyInjection;
using Network;
using ReactiveUI.Avalonia;
using ReactiveUI.Avalonia.Splat;
using Serilog;
using Serilog.Events;
using Simulation;
using ViewModels;

sealed class Program
{
    // The relay and STUN host is the server saved in the login window (xray447), default
    // p2p.fscopilot.com, overridable with --server <host> or --relay <host>. This build speaks
    // xiprox's relay protocol v2 and falls back to v1 for a relay that only speaks that, as
    // p2p.fscopilot.com does (RelayNetwork). IP direct mode uses no server at all.

    [STAThread]
    public static void Main(string[] args)
    {
        // Elevated one-shot helpers for IP direct mode (GrainLin-0507): add or remove the
        // firewall rule and exit. Started by the app itself with Verb=runas; no UI, no log file.
        if (args.Any(a => string.Equals(a, "--install-firewall", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Firewall.Apply() ? 0 : 1;
            return;
        }
        if (args.Any(a => string.Equals(a, "--uninstall-firewall", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Firewall.Remove() ? 0 : 1;
            return;
        }
        // Hurfi's Hoppie sync: the elevated one-shot helper that adds or removes the hosts redirect.
        if (HoppieTransparentCaptureManager.TryRunAdminCommand(args, out var hoppieExitCode))
        {
            Environment.ExitCode = hoppieExitCode;
            return;
        }

        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        var isDebug = args.Any(a => string.Equals(a, "--debug", StringComparison.OrdinalIgnoreCase));
        var version = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            .Split('+')[0] ?? "unknown";

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .WriteTo.File(
                path: "log",
                rollingInterval: RollingInterval.Infinite,
                // At most about 90 MB in all: three files of 30 MB, the oldest deleted (log, log_001, ...).
                rollOnFileSizeLimit: true,
                shared: true,
                retainedFileCountLimit: 3,
                fileSizeLimitBytes: 30L * 1024 * 1024,
                outputTemplate: "[{Timestamp:HH:mm:ss.fff}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: isDev || isDebug ? LogEventLevel.Verbose : LogEventLevel.Debug
            )
            .CreateLogger();

        // Hoppie sync on: run elevated, asked once at start, so joining and leaving can switch the
        // redirect without a prompt every time.
        using (var hoppie = new HoppieSettingsStore())
        {
            if (!isDev && TryRestartElevatedForHoppie(args, hoppie.Current))
            {
                Log.CloseAndFlush();
                return;
            }
        }

        HoppieDump.MarkRunStart(version, "1.6");
        try
        {
            Log.Information("[Application] Loaded {Version} version", version);
            BuildAvaloniaApp(args).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Application] Something went wrong");
            HoppieDump.WriteException("APP", "Unhandled application exception", ex);
        }
        finally
        {
            HoppieDump.MarkRunEnd();
            Log.CloseAndFlush();
        }
    }

    private static bool TryRestartElevatedForHoppie(string[] args, HoppieSettings settings)
    {
        if (!settings.Enabled
            || !settings.TransparentCaptureEnabled
            || settings.RecorderModeEnabled
            || HoppieTransparentCaptureManager.IsAdministrator)
        {
            return false;
        }

        var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            Log.Warning("[Hoppie] Enabled but FS Copilot could not locate its own executable for startup elevation");
            return false;
        }

        try
        {
            var forwardedArgs = args
                .Where(arg => !string.Equals(arg, "--hoppie-elevated", StringComparison.OrdinalIgnoreCase))
                .Append("--hoppie-elevated")
                .Select(QuoteArgument);

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.Join(' ', forwardedArgs),
                UseShellExecute = true,
                Verb = "runas"
            });

            if (process == null)
                return false;

            Log.Information("[Hoppie] Enabled; restarting FS Copilot elevated so join/leave does not prompt repeatedly");
            return true;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Log.Warning("[Hoppie] Startup elevation was cancelled; Hoppie capture will wait until FS Copilot is restarted as administrator");
            return false;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Hoppie] Startup elevation failed; Hoppie capture will wait until FS Copilot is restarted as administrator");
            return false;
        }
    }

    private static string QuoteArgument(string argument)
    {
        if (string.IsNullOrEmpty(argument))
            return "\"\"";

        return argument.Any(char.IsWhiteSpace) || argument.Contains('"')
            ? "\"" + argument.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : argument;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp([]);

    /// <summary>The value after <paramref name="flag"/>, or null when it is absent or last.</summary>
    private static string? Option(string[] args, string flag)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static AppBuilder BuildAvaloniaApp(string[] args)
    {
        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        // var isExperimental = args.Any(a => string.Equals(a, "--experimental", StringComparison.OrdinalIgnoreCase));
        // Server, transport and identity overrides. --server <host> (Johnsmz13) and --relay <host>
        // (xiprox) both override the server saved in the login window (xray447). A bare --relay with
        // no host after it keeps Johnsmz13's meaning, relay links only; --p2p is direct links only.
        // --peer-id lets a harness name both instances of a one-machine test before they start.
        var relayIndex = Array.FindIndex(args, a => string.Equals(a, "--relay", StringComparison.OrdinalIgnoreCase));
        var relayHost = relayIndex >= 0 && relayIndex + 1 < args.Length && !args[relayIndex + 1].StartsWith("--")
            ? args[relayIndex + 1]
            : null;
        var relayNetwork = relayIndex >= 0 && relayHost is null;
        var p2pNetwork = args.Any(a => string.Equals(a, "--p2p", StringComparison.OrdinalIgnoreCase));
        var serverOverride = relayHost ?? Option(args, "--server");
        var peerIdOverride = Option(args, "--peer-id");
        // GrainLin-0507's switches: --direct for IP direct mode, --direct-port <port> for its port.
        var ipDirect = args.Any(a => string.Equals(a, "--direct", StringComparison.OrdinalIgnoreCase));
        var directPortOverride = int.TryParse(Option(args, "--direct-port"), out var dp) && dp is > 0 and <= 65535 ? dp : (int?)null;
        var trafficOptions = TrafficOptions.Parse(args);
        // xiprox's development switch: --no-direct forces every link through the relay.
        var direct = !args.Any(a => string.Equals(a, "--no-direct", StringComparison.OrdinalIgnoreCase));
        if (serverOverride is not null) Log.Warning("[Application] Server overridden: {Host}", serverOverride);

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseReactiveUIWithMicrosoftDependencyResolver(
                services =>
                {
                    services.AddSingleton(Settings.Load());
                    // Read when traffic is first used, which is after Connection settings has saved.
                    services.AddSingleton(_ => ConnectionConfig.Load().ShareGroundVehicles && !trafficOptions.Ground
                        ? trafficOptions with { Ground = true }
                        : trafficOptions);
                    services.AddSingleton(new SimClient(!isDev ? "FS Copilot" : "FS Copilot DEV"));
                    var panelServer = new PanelServer();
                    services.AddSingleton(panelServer);
                    services.AddSingleton(new SimTraffic(!isDev ? "FS Copilot (Traffic)" : "FS Copilot DEV (Traffic)"));
                    services.AddSingleton<SetupViewModel>();
                    services.AddSingleton<LoginViewModel>();
                    services.AddSingleton(new Updater("http://p2p.fscopilot.com:2320"));

                    if (!isDev)
                    {
                        services.AddSingleton<INetwork>(sp =>
                        {
                            var cfg = ConnectionConfig.Load();
                            var host = serverOverride ?? cfg.ServerAddress;
                            var peerId = peerIdOverride ?? cfg.PeerId;
                            // A command-line switch wins for this run; otherwise Connection settings decides.
                            var mode = ipDirect ? ConnectionModes.IpDirect
                                : p2pNetwork ? ConnectionModes.Direct
                                : relayNetwork || !direct ? ConnectionModes.Relay
                                : ConnectionModes.Normalize(cfg.ConnectionMode);
                            Log.Information("[Application] Server {Host}, connection type {Mode}", host, mode);
                            return mode switch
                            {
                                ConnectionModes.Direct => new P2PNetwork(host, peerId, cfg.Username),
                                ConnectionModes.IpDirect => new DirectNetwork(peerId, cfg.Username,
                                    directPortOverride ?? cfg.DirectPort, "0.0.0.0"),
                                ConnectionModes.Relay => new HybridNetwork(host, peerId, cfg.Username, direct: false),
                                _ => new HybridNetwork(host, peerId, cfg.Username)
                            };
                        });
                        services.AddSingleton(sp => new MasterSwitch(
                            sp.GetRequiredService<SimClient>(),
                            sp.GetRequiredService<INetwork>(),
                            peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton(sp => new PositionAuthority(
                            sp.GetRequiredService<SimClient>(),
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<MasterSwitch>(),
                            sp.GetRequiredService<Settings>(),
                            peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton<Coordinator>();
                        services.AddSingleton<EnvironmentSync>();
                        services.AddSingleton<WeatherSync>();
                        services.AddSingleton<AircraftStateSync>();
                        // Registers the sharing packets; constructed after Coordinator so the
                        // packet table is the same on every peer.
                        services.AddSingleton(sp =>
                        {
                            sp.GetRequiredService<Coordinator>();
                            return new ShareSwitch(peerIdOverride ?? ConnectionConfig.Load().PeerId,
                                sp.GetRequiredService<INetwork>());
                        });
                        services.AddSingleton<TrafficReceiver>();
                        services.AddSingleton<TrafficHost>();
                        services.AddSingleton<RadioVolume>();
                        services.AddSingleton<AtcHost>();
                        services.AddSingleton<AtcReceiver>();
                        services.AddSingleton<GsxSync>();
                        services.AddSingleton<AtcVoice>();
                        services.AddSingleton<CpdlcSync>();
                        services.AddSingleton<JetwaySync>();
                        services.AddSingleton<SessionRole>();
                        services.AddSingleton<HoppieSettingsStore>();
                        services.AddSingleton<HoppieTransparentCaptureManager>();
                        services.AddSingleton<HoppieCaptureAutomation>();
                        services.AddSingleton(sp => new HoppieProxyService(
                            peerIdOverride ?? ConnectionConfig.Load().PeerId,
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<HoppieSettingsStore>(),
                            sp.GetRequiredService<SessionRole>(),
                            sp.GetRequiredService<HoppieTransparentCaptureManager>()));
                        services.AddSingleton(sp => new CrewCheck(sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<Settings>(), peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton<ShareViewModel>();
                        services.AddSingleton(sp =>
                        {
                            sp.GetRequiredService<ShareSwitch>();
                            sp.GetRequiredService<TrafficHost>();
                            sp.GetRequiredService<GsxSync>();   // registers its packets: same order on every PC
                            sp.GetRequiredService<AtcVoice>();
                            sp.GetRequiredService<CpdlcSync>();
                            sp.GetRequiredService<JetwaySync>();
                            sp.GetRequiredService<HoppieProxyService>();   // registers its packets
                            sp.GetRequiredService<CrewCheck>();   // last: registers its packet
                            var cfg = ConnectionConfig.Load();
                            return new MainViewModel(
                                peerIdOverride ?? cfg.PeerId,
                                cfg.Username,
                                sp.GetRequiredService<INetwork>(),
                                sp.GetRequiredService<SimClient>(),
                                sp.GetRequiredService<MasterSwitch>(),
                                sp.GetRequiredService<Coordinator>(),
                                sp.GetRequiredService<Updater>(),
                                sp.GetRequiredService<PanelServer>(),
                                sp.GetRequiredService<ShareViewModel>(),
                                sp.GetRequiredService<EnvironmentSync>(),
                                sp.GetRequiredService<WeatherSync>(),
                                sp.GetRequiredService<AircraftStateSync>(),
                                sp.GetRequiredService<SessionRole>(),
                                sp.GetRequiredService<HoppieCaptureAutomation>()
                            );
                        });
                    }
                    else
                    {
                        services.AddSingleton<DevelopViewModel>();
                    }
                },
                null)
            .RegisterReactiveUIViewsFromEntryAssembly()
            .WithInterFont()
            .LogToTrace();
    }
}
