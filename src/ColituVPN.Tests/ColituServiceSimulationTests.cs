using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using ServiceLib.Manager;
using ServiceLib.Models;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>
/// The service's own connect, disconnect, reload, reconnect and kill-switch code over a simulated computer:
/// core, network, desktop proxy, nftables and panel are replaced, nothing real is started or changed.
/// Waits of the reconnect loops run 200 times faster.
/// </summary>
internal sealed class SimulatedVpnService : ColituVpnService
{
    // Field initialisers run before the base constructor reads the state file.
    public readonly string StateFile = Path.Combine(Path.GetTempPath(), $"colitu-sim-{Guid.NewGuid():N}.json");
    private readonly Rules _rules;
    private int _failReloads;
    public volatile bool Internet = true;
    public volatile bool AdBlockAnswers = true;
    public volatile bool CoreUp;
    public volatile bool GeckoUp;
    public volatile bool ProxyFails;
    public volatile bool Ended;
    public int Starts;
    public int StopMs = 5;
    public int StartMs = 5;
    /// <summary>Awaited inside the next stop of the core (null: none).</summary>
    public Func<Task>? DuringStop;
    /// <summary>Awaited while the next kill-switch engage looks its addresses up (null: none).</summary>
    public Func<Task>? DuringLookup;
    /// <summary>The answer of the next check after a wake-up (null: whether <see cref="ConnectionsDied"/>).</summary>
    public Func<Task<bool>>? ResumeProbe;
    public volatile bool ConnectionsDied;
    /// <summary>Holds the watchdog's traffic check: it does nothing (the tests that look at one path only).</summary>
    public volatile bool WatchdogBlind;
    public Func<string?, Task<ColituGeckoConfigResult>> Panel = _ => Task.FromResult(Offered());
    public readonly ConcurrentQueue<string> Notices = new();
    /// <summary>"Connected" with the kill switch on, but without its rules.</summary>
    public readonly ConcurrentQueue<string> Leaks = new();

    /// <summary>The computer's nftables rules; a root command takes a moment.</summary>
    private sealed class Rules
    {
        public volatile bool On;
        /// <summary>Holds the next command, which has started (null: none).</summary>
        public Func<Task>? During;

        public async Task<(int ExitCode, string Error)> RunAsync(string script, string password)
        {
            if (Interlocked.Exchange(ref During, null) is { } during) await during();
            await Task.Delay(1);
            On = script != ColituKillSwitch.ReleaseScript;
            return (0, "");
        }
    }

    public SimulatedVpnService() : this(new Rules()) { }

    private SimulatedVpnService(Rules rules) : base(live: false, new ColituKillSwitch(rules.RunAsync))
    {
        _rules = rules;
        Notice += Notices.Enqueue;
        StatusChanged += status =>
        {
            if (KillSwitchApplies && !Filters && status is ColituVpnStatus.Connected) Leaks.Enqueue("connected without rules");
        };
    }

    /// <summary>Awaited inside the next root command of the kill switch.</summary>
    public Func<Task>? DuringCommand { set => _rules.During = value; }

    /// <summary>The internet is closed outside the tunnel.</summary>
    public bool Filters => _rules.On;

    public static ColituGeckoConfigResult Offered(string? key = null) =>
        new(ColituGeckoOffer.Offered, new ColituGeckoSignedConfig(Encoding.UTF8.GetBytes("{}"), "1:00", key));

    /// <summary>The next <paramref name="count"/> starts of the core fail.</summary>
    public void FailStarts(int count) => Volatile.Write(ref _failReloads, count);

    private protected override string StatePath() => StateFile;
    private protected override bool CoreAlive => CoreUp;
    private protected override bool TunCoreDied => false;
    private protected override bool GeckoAlive => GeckoUp;
    private protected override Task EnsureCoreReadyAsync() => Task.CompletedTask;
    private protected override void EnsureSudoForTun() { }
    private protected override Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences) => Task.CompletedTask;
    private protected override Task<bool> AdBlockDnsAnswersAsync(int port, NetworkCredential? credentials) => Task.FromResult(AdBlockAnswers);
    private protected override Task<bool> InternetReachableDirectAsync() => Task.FromResult(Internet);
    private protected override Task PauseAsync(TimeSpan time) => Task.Delay(time / 200);
    private protected override Task<ColituGeckoConfigResult> AskGeckoConfigAsync(string? deviceKey, CancellationToken token) => Panel(deviceKey);

    private protected override Task<bool> SetSystemProxyAsync(bool off) =>
        ProxyFails ? throw new IOException("gsettings") : Task.FromResult(true);

    private protected override async Task<ColituKillSwitch.Allowance> AllowedOutsideAsync()
    {
        if (Interlocked.Exchange(ref DuringLookup, null) is { } during) await during();
        return new ColituKillSwitch.Allowance { Servers = [], Api = [], ApiPorts = [], Resolvers = [], AdapterResolvers = [] };
    }

    private protected override async Task StopCoreAsync()
    {
        if (Interlocked.Exchange(ref DuringStop, null) is { } during) await during();
        await Task.Delay(StopMs);
        CoreUp = false;
        GeckoUp = false;
    }

    private protected override async Task ReloadCoreAsync(CancellationToken token = default)
    {
        Interlocked.Increment(ref Starts);
        await Task.Delay(StartMs, token);
        if (Interlocked.Decrement(ref _failReloads) >= 0) throw new InvalidOperationException("VPN core failed to start");
        CoreUp = true;
        GeckoUp = true;
    }

    private protected override async Task<ColituTrafficProbeResult> VerifyConnectionActiveAsync(ColituVpnServer? server, int rounds = 2,
        CancellationToken token = default, TimeSpan? roundTimeout = null, bool primaryOnly = false)
    {
        await Task.Delay(2, token);
        return new ColituTrafficProbeResult(CoreUp && GeckoUp && Internet, "simulated");
    }

    private protected override async Task<bool> TryGeckoStepAsync(bool manual, string why, CancellationToken token)
    {
        UseGeckoOnly();
        await StopCoreAsync();
        await ReloadCoreAsync(token);
        if (!(await VerifyConnectionActiveAsync(null, 1, token)).Success) throw new ColituConnectException("no traffic");
        return true;
    }

    private protected override async Task WatchTrafficAsync(long now)
    {
        if (WatchdogBlind) return;
        if (Internet && GeckoUp) await OnWatchHealthyAsync(now);
        else await OnTunnelLostAsync("no traffic");
    }

    private protected override async Task<ColituTrafficProbeResult> ProbeAfterResumeAsync()
    {
        var works = Interlocked.Exchange(ref ResumeProbe, null) is { } probe ? await probe() : !ConnectionsDied;
        return new ColituTrafficProbeResult(works, "simulated");
    }

    public Task ResumeAsync() => CheckAfterResumeAsync();

    public Task LoseTunnelAsync() => OnTunnelLostAsync("core_crash");

    public Task<bool> ArmAsync() => EngageKillSwitchAsync("late recovery");

    public void KillCore() => CoreUp = false;

    public void KillGecko()
    {
        GeckoUp = false;
        OnGeckoExited("gecko-client exited");
    }

    public void RaiseFloor(long issued) => OnGeckoFloorChanged(issued, null);
}

/// <summary>Replaces parts of the process-wide app state: nothing else runs beside it.</summary>
[CollectionDefinition("ColituGecko sidecar", DisableParallelization = true)]
public sealed class ColituGeckoSidecarCollection;

[Collection("ColituGecko sidecar")]
public sealed class ColituServiceSimulationTests : IDisposable
{
    private static readonly FieldInfo ConfigField = typeof(AppManager).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private readonly object? _config = ConfigField.GetValue(AppManager.Instance);
    private readonly string _sudo = AppManager.Instance.LinuxSudoPwd;
    private readonly CancellationTokenSource _ticking = new();
    private readonly ConcurrentQueue<SimulatedVpnService> _services = new();
    /// <summary>COLITU_SIM_SEEDS: more for a long run.</summary>
    private static readonly int Seeds = int.TryParse(Environment.GetEnvironmentVariable("COLITU_SIM_SEEDS"), out var seeds) ? seeds : 20;
    private static readonly int FirstSeed = int.TryParse(Environment.GetEnvironmentVariable("COLITU_SIM_FIRST"), out var first) ? first : 1;
    private static readonly ColituVpnServer Server = new() { Id = "sim-1", Host = "192.0.2.1" };

    public ColituServiceSimulationTests()
    {
        ConfigField.SetValue(AppManager.Instance, new Config
        {
            CoreBasicItem = new(), TunModeItem = new(), SystemProxyItem = new(), GuiItem = new(), SimpleDNSItem = new(), Inbound = []
        });
        AppManager.Instance.LinuxSudoPwd = "simulated";
        ColituAdBlock.Health.Reset();
    }

    public void Dispose()
    {
        _ticking.Cancel();
        ColituAdBlock.ResetForTest(null);
        ColituAdBlock.Health.Reset();
        AppManager.Instance.LinuxSudoPwd = _sudo;
        ConfigField.SetValue(AppManager.Instance, _config);
        foreach (var vpn in _services)
        {
            vpn.Ended = true;
            try { File.Delete(vpn.StateFile); } catch (IOException) { }
        }
    }

    private async Task<SimulatedVpnService> ConnectedAsync(bool killSwitch = true, bool adBlock = false, bool connect = true, bool watchdog = true)
    {
        var vpn = new SimulatedVpnService();
        _services.Enqueue(vpn);
        vpn.SelectServer(Server);
        await vpn.LoadGeckoConfigAsync(CancellationToken.None);
        await vpn.UpdatePreferencesAsync(vpn.Preferences with
        {
            KillSwitchEnabled = killSwitch, AdBlockEnabled = adBlock, ConnectionMode = ColituConnectionModes.Tun
        });
        vpn.SetPreferredTransport(ColituGeckoRules.Protocol);
        vpn.GeckoPicked.Should().BeTrue();
        if (connect)
        {
            await vpn.ConnectAsync(Server);
            (vpn.Status, vpn.Filters).Should().Be((ColituVpnStatus.Connected, killSwitch));
        }
        if (watchdog)
        {
            _ = Task.Run(async () =>
            {
                while (!_ticking.IsCancellationRequested && !vpn.Ended)
                {
                    await vpn.WatchdogTickAsync();
                    await Task.Delay(5);
                }
            });
        }
        return vpn;
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 4000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < ms)
        {
            if (condition()) return true;
            await Task.Delay(5);
        }
        return condition();
    }

    private static string State(SimulatedVpnService vpn) =>
        $"status {vpn.Status}, core {vpn.CoreUp}, gecko {vpn.GeckoUp}, rules {vpn.Filters}, starts {vpn.Starts}, notices {string.Join(",", vpn.Notices)}";

    [Fact]
    public async Task CoreDies_IsConnectedAgain()
    {
        var vpn = await ConnectedAsync();
        vpn.KillCore();
        (await UntilAsync(() => vpn is { CoreUp: true, Status: ColituVpnStatus.Connected })).Should().BeTrue(State(vpn));
        vpn.Filters.Should().BeTrue();
    }

    [Fact]
    public async Task AdBlockPauses_AndTheReconnectFails_TriesAgain()
    {
        ColituAdBlock.ResetForTest(["https://dns.example/dns-query"]);
        var vpn = await ConnectedAsync(adBlock: true);
        vpn.FailStarts(1);
        vpn.AdBlockAnswers = false;
        // Two silent checks already; the watchdog's next one pauses ad blocking.
        ColituAdBlock.Health.Record(false, long.MinValue / 4);
        ColituAdBlock.Health.Record(false, long.MinValue / 4);
        (await UntilAsync(() => ColituAdBlock.Health.Paused)).Should().BeTrue();
        (await UntilAsync(() => vpn.Starts >= 3 && vpn is { CoreUp: true, Status: ColituVpnStatus.Connected })).Should().BeTrue(State(vpn));
    }

    [Fact]
    public async Task GeckoClientDies_AndTheFirstReconnectFails_KeepsTryingAndTellsTheUser()
    {
        var vpn = await ConnectedAsync();
        vpn.WatchdogBlind = true;
        // The reload and the first reconnect fail; the second would work.
        vpn.FailStarts(2);
        vpn.KillGecko();
        (await UntilAsync(() => vpn is { GeckoUp: true, Status: ColituVpnStatus.Connected } && vpn.Starts >= 4)).Should().BeTrue(State(vpn));
        (await UntilAsync(() => vpn.Notices.Contains("info.reconnected"))).Should().BeTrue();
    }

    [Fact]
    public async Task GeckoClientDies_WhileTheConnectionIsBusy_IsStartedAgainAfterwards()
    {
        var vpn = await ConnectedAsync();
        vpn.WatchdogBlind = true;
        // Something else holds the connection for a moment; the status stays "Connected".
        var busy = (SemaphoreSlim)typeof(ColituVpnService).GetField("_connectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vpn)!;
        await busy.WaitAsync();
        vpn.KillGecko();
        await Task.Delay(8);
        busy.Release();
        (await UntilAsync(() => vpn is { GeckoUp: true, Status: ColituVpnStatus.Connected })).Should().BeTrue(State(vpn));
    }

    [Fact]
    public async Task DisconnectWhileAReconnectStopsTheCore_EndsTheReconnect()
    {
        var vpn = await ConnectedAsync();
        var starts = vpn.Starts;
        Task? disconnect = null;
        vpn.DuringStop = () =>
        {
            disconnect = vpn.DisconnectAsync();
            return Task.CompletedTask;
        };
        await vpn.ReconnectAsync();
        await disconnect!;
        (vpn.Status, vpn.CoreUp, vpn.Filters).Should().Be((ColituVpnStatus.Disconnected, false, false));
        vpn.Starts.Should().Be(starts, "the user disconnected before the core was started again");
    }

    [Fact]
    public async Task DisconnectWhileAConnectWaits_Wins()
    {
        var vpn = await ConnectedAsync(connect: false);
        vpn.StartMs = 60;
        var first = vpn.ConnectAsync(Server);
        var second = vpn.ConnectAsync(Server);
        await vpn.DisconnectAsync();
        await Task.WhenAll(first, second);
        await Task.Delay(50);
        (vpn.Status, vpn.CoreUp, vpn.Filters).Should().Be((ColituVpnStatus.Disconnected, false, false));
        vpn.Starts.Should().BeLessThanOrEqualTo(1, "the connect that waited was already unwanted");
    }

    [Fact]
    public async Task ReconnectThatWaitedForADisconnect_DoesNotBringTheTunnelBack()
    {
        var vpn = await ConnectedAsync();
        vpn.StopMs = 40;
        var disconnect = vpn.DisconnectAsync();
        var reconnect = vpn.ReconnectAsync();
        await Task.WhenAll(disconnect, reconnect);
        (vpn.Status, vpn.CoreUp, vpn.Filters).Should().Be((ColituVpnStatus.Disconnected, false, false));
    }

    [Fact]
    public async Task DisconnectOpensTheInternet_EvenWhenTheProxyCannotBeRestored()
    {
        var vpn = await ConnectedAsync();
        vpn.ProxyFails = true;
        try { await vpn.DisconnectAsync(); } catch (IOException) { }
        vpn.Filters.Should().BeFalse("nothing opens it again after a disconnect");
        vpn.Status.Should().Be(ColituVpnStatus.Disconnected);
    }

    [Fact]
    public async Task SignOutForgetsTheAccount_EvenWhenTheProxyCannotBeRestored()
    {
        var vpn = await ConnectedAsync();
        vpn.ProxyFails = true;
        await vpn.ForgetAccountAsync();
        (vpn.SelectedServer, vpn.Filters).Should().Be((null, false));
        AppManager.Instance.LinuxSudoPwd.Should().BeEmpty();
    }

    [Fact]
    public async Task ARecoveryThatArmsLate_DoesNotCloseTheInternetAfterADisconnect()
    {
        var vpn = await ConnectedAsync();
        await vpn.DisconnectAsync();
        (await vpn.ArmAsync()).Should().BeFalse();
        vpn.Filters.Should().BeFalse();
        vpn.Notices.Should().NotContain("err.killSwitch");
        await vpn.ConnectAsync(Server);
        (vpn.Status, vpn.Filters).Should().Be((ColituVpnStatus.Connected, true), "the next connect arms as usual");
    }

    [Fact]
    public async Task DisconnectWhileTheRulesAreLookedUp_LeavesTheInternetOpen()
    {
        var vpn = await ConnectedAsync(watchdog: false);
        var lookup = new TaskCompletionSource();
        vpn.DuringLookup = () => lookup.Task;
        var arming = vpn.ArmAsync();
        await vpn.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        lookup.SetResult();
        await arming;
        vpn.Filters.Should().BeFalse("the user disconnected while the addresses were looked up");
    }

    [Fact]
    public async Task KillSwitchTurnedOffWhileItIsTurnedOn_EndsOff()
    {
        var vpn = await ConnectedAsync(killSwitch: false, watchdog: false);
        var lookup = new TaskCompletionSource();
        vpn.DuringLookup = () => lookup.Task;
        var on = vpn.UpdatePreferencesAsync(vpn.Preferences with { KillSwitchEnabled = true });
        await vpn.UpdatePreferencesAsync(vpn.Preferences with { KillSwitchEnabled = false }).WaitAsync(TimeSpan.FromSeconds(5));
        lookup.SetResult();
        await on;
        vpn.Filters.Should().BeFalse("the switch is off on the screen");
    }

    [Fact]
    public async Task KillSwitchTurnedOffWhileItsRulesAreInstalled_EndsOff()
    {
        var vpn = await ConnectedAsync(killSwitch: false, watchdog: false);
        var command = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        vpn.DuringCommand = () =>
        {
            started.SetResult();
            return command.Task;
        };
        var on = vpn.UpdatePreferencesAsync(vpn.Preferences with { KillSwitchEnabled = true });
        await started.Task;
        var off = vpn.UpdatePreferencesAsync(vpn.Preferences with { KillSwitchEnabled = false });
        command.SetResult();
        await Task.WhenAll(on, off).WaitAsync(TimeSpan.FromSeconds(5));
        vpn.Filters.Should().BeFalse("the switch is off on the screen");
    }

    [Fact]
    public async Task TwoReportsOfOneLostTunnel_ReconnectOnce()
    {
        var vpn = await ConnectedAsync(watchdog: false);
        var starts = vpn.Starts;
        vpn.ConnectionsDied = true;
        // One network change raises several address events, and each one checks the tunnel.
        await Task.WhenAll(vpn.ResumeAsync(), vpn.ResumeAsync(), vpn.ResumeAsync());
        vpn.Status.Should().Be(ColituVpnStatus.Connected);
        vpn.Starts.Should().Be(starts + 1, State(vpn));
        vpn.Notices.Count(notice => notice == "info.reconnected").Should().Be(1);
    }

    [Fact]
    public async Task AReconnectTheUserReplaced_IsNotReportedAsReconnected()
    {
        var vpn = await ConnectedAsync(watchdog: false);
        vpn.StartMs = 60;
        var recovery = vpn.LoseTunnelAsync();
        (await UntilAsync(() => vpn.Starts == 2)).Should().BeTrue();
        vpn.Internet = false;
        var user = vpn.SwitchServerAsync(Server);
        await recovery;
        await Record.ExceptionAsync(() => user);
        vpn.Status.Should().NotBe(ColituVpnStatus.Connected);
        vpn.Notices.Should().NotContain("info.reconnected", State(vpn));
    }

    [Fact]
    public async Task ACheckOfTheOldTunnel_DoesNotTearTheNewOneDown()
    {
        var vpn = await ConnectedAsync(watchdog: false);
        var probe = new TaskCompletionSource<bool>();
        vpn.ResumeProbe = () => probe.Task;
        var check = vpn.ResumeAsync();
        await vpn.SwitchServerAsync(Server);
        var starts = vpn.Starts;
        probe.SetResult(false);
        await check;
        (vpn.Status, vpn.Starts).Should().Be((ColituVpnStatus.Connected, starts), State(vpn));
    }

    [Fact]
    public async Task SwitchToAServerThatIsDown_DoesNotStayReconnecting()
    {
        var vpn = await ConnectedAsync();
        await Record.ExceptionAsync(() => vpn.SwitchServerAsync(new ColituVpnServer { Id = "sim-2", Available = false }));
        (await UntilAsync(() => vpn.Status is ColituVpnStatus.Error or ColituVpnStatus.Connected)).Should().BeTrue(State(vpn));
    }

    [Fact]
    public async Task SettingsSavedFromAnOldCopy_DoNotLowerTheGeckoFloor()
    {
        var vpn = await ConnectedAsync(connect: false, watchdog: false);
        var screen = vpn.Preferences;
        vpn.RaiseFloor(1_800_000_000);
        await vpn.UpdatePreferencesAsync(screen with { AdvancedMode = true });
        vpn.Preferences.GeckoMinIssued.Should().Be(1_800_000_000);
        vpn.Preferences.AdvancedMode.Should().BeTrue();
    }

    [Fact]
    public async Task StateChangedFromManySides_LosesNothing()
    {
        var vpn = await ConnectedAsync(connect: false, watchdog: false);
        await Task.WhenAll(
            Task.Run(() => { for (var i = 1; i <= 300; i++) vpn.SetAdvancedMode(i % 2 == 0); }),
            Task.Run(() => { for (var i = 1; i <= 300; i++) vpn.RaiseFloor(1_700_000_000 + i); }),
            Task.Run(() => { for (var i = 1; i <= 300; i++) vpn.SetPremiumSeenUntil($"until-{i}"); }));
        vpn.AdvancedMode.Should().BeTrue();
        vpn.Preferences.GeckoMinIssued.Should().Be(1_700_000_300);
        vpn.PremiumSeenUntil.Should().Be("until-300");
        // And the file holds the last state, whole.
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(vpn.StateFile));
        saved.RootElement.ToString().Should().Contain("until-300").And.Contain("1700000300");
    }

    /// <summary>Random orders of everything that can happen; whatever the order, the end state is the one the user asked for.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RandomEvents_EndInTheStateTheUserAskedFor(bool killSwitch)
    {
        await Parallel.ForEachAsync(Enumerable.Range(FirstSeed, Seeds), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (seed, _) =>
        {
            var random = new Random(seed);
            var vpn = await ConnectedAsync(killSwitch);
            var wanted = true;
            var trace = new List<string>();
            var tasks = new List<Task>();
            for (var step = 0; step < 14; step++)
            {
                var action = random.Next(10);
                trace.Add(action.ToString());
                switch (action)
                {
                    case 0: vpn.KillCore(); break;
                    case 1: vpn.FailStarts(random.Next(1, 4)); vpn.KillCore(); break;
                    case 2: wanted = false; tasks.Add(vpn.DisconnectAsync()); break;
                    case 3: wanted = true; tasks.Add(Quiet(vpn.ConnectAsync(Server))); break;
                    case 4 when wanted: tasks.Add(Quiet(vpn.SwitchServerAsync(Server))); break;
                    case 5 when vpn.Status == ColituVpnStatus.Connected: tasks.Add(Quiet(vpn.ReconnectAsync())); break;
                    case 6: vpn.Internet = false; break;
                    case 7: vpn.Internet = true; break;
                    case 8: vpn.KillGecko(); break;
                    case 9: tasks.Add(vpn.ResumeAsync()); break;
                }
                await Task.Delay(random.Next(0, 12));
            }
            vpn.Internet = true;
            vpn.FailStarts(0);
            var because = $"seed {seed}, events {string.Join(",", trace)}, wanted {wanted}";
            var all = Task.WhenAll(tasks);
            if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60))) != all)
            {
                Assert.Fail($"{because}: never finished: {string.Join(" ", tasks.Select((task, i) => $"{i}:{task.Status}"))}; {State(vpn)}");
            }
            await all;
            if (!wanted)
            {
                (await UntilAsync(() => vpn is { Status: ColituVpnStatus.Disconnected, CoreUp: false, Filters: false })).Should().BeTrue($"{because}: {State(vpn)}");
                await Task.Delay(120);
                (vpn.Status, vpn.CoreUp, vpn.Filters).Should().Be((ColituVpnStatus.Disconnected, false, false), because);
            }
            else
            {
                // Connected, or an error the user sees; never an endless "Connecting" and never "Connected" without a core.
                (await UntilAsync(() => vpn is { Status: ColituVpnStatus.Connected, CoreUp: true, GeckoUp: true } || (!killSwitch && vpn.Status == ColituVpnStatus.Error)
                    || (vpn.Status == ColituVpnStatus.Error && vpn.KillSwitchHeldAfterFailure))).Should().BeTrue($"{because}: {State(vpn)}");
            }
            vpn.Ended = true;
            vpn.Leaks.Should().BeEmpty(because);
        });

        static async Task Quiet(Task task)
        {
            try { await task; }
            catch (Exception ex) when (ex is ColituConnectException or OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task NextAccount_NeverGetsThePreviousAccountsGeckoConfiguration()
    {
        var vpn = await ConnectedAsync(connect: false, watchdog: false);
        vpn.GeckoOffer.Should().Be(ColituGeckoOffer.Offered);
        // An answer still on its way when the user signs out.
        var answer = new TaskCompletionSource<ColituGeckoConfigResult>();
        vpn.Panel = _ => answer.Task;
        var late = vpn.LoadGeckoConfigAsync(CancellationToken.None);
        ColituGeckoStore.Instance.ForgetAccount();
        vpn.OnGeckoAccountForgotten();
        answer.SetResult(SimulatedVpnService.Offered());
        (await late).Signed.Should().BeNull();
        vpn.GeckoOffer.Should().Be(ColituGeckoOffer.Unknown);
        // The next account's first question gets no answer: nothing of the old one may stand in.
        vpn.Panel = _ => throw new HttpRequestException("offline");
        await vpn.LoadGeckoConfigAsync(CancellationToken.None);
        vpn.GeckoOffer.Should().NotBe(ColituGeckoOffer.Offered);
    }
}
