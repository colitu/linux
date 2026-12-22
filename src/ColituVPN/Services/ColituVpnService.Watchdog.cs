using System.Diagnostics;
using Process = System.Diagnostics.Process;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ServiceLib.Handler.Builder;
using ServiceLib.Handler.Fmt;
using ServiceLib.Services.CoreConfig;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Helper;
using ServiceLib.Services;

namespace v2rayN.Desktop.Services;

public partial class ColituVpnService
{
    // ── Health watch: restart a dropped tunnel ─────────────────────────────
    private void StartWatchdog()
    {
        // Suspend and resume show up as a stalled tunnel; the traffic probe below catches them.
        // Every second: cheap (are the cores running?); the traffic checks keep their own pace.
        _watchdog = new Timer(_ => _ = WatchdogTickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            // Marks from now on belong to the network the computer is on now.
            _linkKind = null;
            if (_geckoOnly)
            {
                ColituGecko.Instance.SendNetwork(CurrentNetworkKey());
            }
            if (Status == ColituVpnStatus.Connected)
            {
                _networkKey = CurrentNetworkKey();
                _ = VerifyAfterResumeAsync();
            }
            else if (KillSwitchHeldAfterFailure)
            {
                _ = RetryHeldConnectOnNewNetworkAsync();
            }
        };
    }

    /// <summary>The network the last held retry (or the failure) was on.</summary>
    private string? _heldRetryNetwork;
    private int _heldRetryBusy;

    /// <summary>
    /// Fail-closed after a failed connect: when the network changes (another Wi-Fi, the adapter came
    /// back) one automatic retry runs per network; the internet stays closed until it connects.
    /// </summary>
    private async Task RetryHeldConnectOnNewNetworkAsync()
    {
        if (Interlocked.Exchange(ref _heldRetryBusy, 1) == 1)
        {
            return;
        }
        try
        {
            // Several address events per change: act once things have settled.
            await Task.Delay(TimeSpan.FromSeconds(3));
            var network = CurrentNetworkKey();
            if (!KillSwitchHeldAfterFailure || _userDisconnected || _connectionLock.CurrentCount == 0
                || string.Equals(network, _heldRetryNetwork, StringComparison.Ordinal))
            {
                return;
            }
            _heldRetryNetwork = network;
            LogConnection("Network changed while the kill switch holds after a failed connect; retrying once");
            try
            {
                await ConnectSavedAsync();
            }
            catch (Exception ex)
            {
                LogConnection($"Retry after the network change failed: {ex.Message}");
            }
            StatusChanged?.Invoke(Status);
        }
        finally
        {
            Interlocked.Exchange(ref _heldRetryBusy, 0);
        }
    }

    internal async Task WatchdogTickAsync()
    {
        // The timer fires every second while a probe can take up to 14 s: one tick at a time,
        // or two overlapping ticks would both start an automatic reconnect.
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            return;
        }
        try
        {
            await WatchdogCheckAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.Watchdog", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    private async Task WatchdogCheckAsync()
    {
        if (Status != ColituVpnStatus.Connected || _connectionLock.CurrentCount == 0 || _autoReconnecting)
        {
            return;
        }
        if (!CoreAlive)
        {
            LogConnection("VPN core stopped unexpectedly; reconnecting");
            await OnTunnelLostAsync("core_crash");
            return;
        }
        // In TUN mode with Xray the adapter belongs to a separate root sing-box. If only that
        // one dies, the local SOCKS probe below still passes while apps bypass the tunnel.
        if (TunCoreDied)
        {
            LogConnection("TUN core stopped unexpectedly; reconnecting");
            await OnTunnelLostAsync("core_crash");
            return;
        }

        await WatchTrafficAsync(Environment.TickCount64);
    }

    private protected virtual bool CoreAlive => CoreManager.Instance.IsCoreRunning;
    private protected virtual bool TunCoreDied => CoreManager.Instance.PreCoreExited;

    private bool _offlineLogged;

    private bool CanWatch() => Status == ColituVpnStatus.Connected && _connectionLock.CurrentCount > 0 && !_autoReconnecting && !_userDisconnected;

    private protected async Task OnWatchHealthyAsync(long now)
    {
        _probeFailures = 0;
        _offlineLogged = false;
        await CheckAdBlockDnsAsync(now);
    }

    /// <summary>
    /// Ad blocking on: are its DoH servers still answering through the tunnel? Three silent checks
    /// pause it and the tunnel is rebuilt with normal DNS, so a dead resolver no longer takes every
    /// name lookup (and so the whole internet) down; a recheck every 10 minutes brings it back
    /// (Y20, same as Windows). Runs only after a healthy tunnel check, so a dead tunnel never counts.
    /// </summary>
    private async Task CheckAdBlockDnsAsync(long now)
    {
        var preferences = Preferences;
        var health = ColituAdBlock.Health;
        if (!preferences.AdBlockEnabled || !AdBlockAvailable || !health.Due(now))
        {
            return;
        }
        var (port, credentials) = TunnelCheckTarget();
        var answered = await AdBlockDnsAnswersAsync(port, credentials);
        if (!CanWatch())
        {
            return;
        }
        var change = health.Record(answered, Environment.TickCount64);
        if (change == ColituAdBlockChange.None)
        {
            if (!answered && !health.Paused)
            {
                LogConnection($"Ad-blocking DNS did not answer ({health.Misses}/{ColituAdBlockHealth.MissesToPause})");
            }
            return;
        }
        var paused = change == ColituAdBlockChange.Paused;
        LogConnection(paused
            ? "Ad-blocking DNS servers do not answer; ad blocking paused, normal DNS until they are back"
            : "Ad-blocking DNS servers answer again; ad blocking back on");
        Notice?.Invoke(paused ? "warn.adBlockPaused" : "info.adBlockBack");
        // The reconnect builds the config again: with ad blocking paused it gets normal DNS.
        _ = ReconnectForAdBlockAsync();
    }

    private async Task ReconnectForAdBlockAsync()
    {
        try
        {
            await ReconnectAsync();
        }
        catch (Exception ex)
        {
            // Nobody asked for this reconnect, so nobody would press the button again: the usual recovery.
            LogConnection($"Reconnect after the ad-blocking change failed: {ex.Message}");
            if (!_userDisconnected && Status == ColituVpnStatus.Error)
            {
                await OnTunnelLostAsync();
            }
        }
    }

    private protected virtual Task<bool> AdBlockDnsAnswersAsync(int port, NetworkCredential? credentials) =>
        ColituAdBlock.AnyServerAnswersAsync(ColituAdBlockDohServers, port, credentials, TimeSpan.FromSeconds(6));

    private Task OnWatchOfflineAsync()
    {
        if (!_offlineLogged)
        {
            _offlineLogged = true;
            LogConnection("No internet outside the tunnel either; keeping the tunnel and waiting for the connection to return");
        }
        return Task.CompletedTask;
    }

    /// <summary>3 misses, no spare: Hysteria2 switches transport; a TCP transport is marked (10 minutes) and the tunnel reconnects.</summary>
    private async Task OnWatchPrimaryDeadAsync(string detail)
    {
        NoteFlap("it stopped carrying traffic");
        if (_activeTransport == "hysteria2")
        {
            await OnHysteriaStalledAsync(detail);
            return;
        }
        if (_activeTransport != null)
        {
            // The device is online (the watcher checked) and the transport died alone (no spare; both
            // paths dead is a Reconnect, which marks nothing): 10 minutes, 6 h once another transport carries traffic here.
            var shortMark = _adaptive.MarkMidSessionStall(_networkKey, ConnectedServer?.Id, _activeTransport, DateTimeOffset.UtcNow, provisional: true);
            SaveState();
            LogConnection(shortMark
                ? $"Transport {_activeTransport} stalled; proven here: short penalty, it goes last on this server and network for 90 s"
                : $"Transport {_activeTransport} stalled; it goes last on this server and network for 10 minutes (6 h once another transport carries traffic here)");
        }
        LogConnection($"Tunnel carries no traffic ({detail}); reconnecting");
        await OnTunnelLostAsync(ColituAcSpec.ReasonOfText(detail ?? "no traffic"));
    }

    private async Task OnWatchReconnectAsync(string detail)
    {
        NoteFlap("both paths stopped carrying traffic");
        LogConnection(_watch.SpareDeadUnreplaced
            ? $"The primary misses behind a dead spare ({detail}); reconnecting"
            : $"Both paths carry no traffic ({detail}); reconnecting");
        // The watcher only gets here with the internet working outside the tunnel. Primary and spare
        // died together: the server or the path to it, so the transport gets no stall mark
        // (MarkTransportAfterRestart); marking it put the worst transport first once an outage ended.
        // A spare on another server dying at the same time points at this computer's network
        // (or a frozen app), not at the primary's server: it is kept.
        var spareOnOtherServer = _sparePlan is { NextServerId.Length: > 0 } plan
            && !string.Equals(plan.NextServerId, ConnectedServer?.Id, StringComparison.OrdinalIgnoreCase);
        if (spareOnOtherServer)
        {
            LogConnection($"Both paths died, the spare on another server too: the network, not server {ConnectedServer?.Id}; server kept");
        }
        if (ShouldLeaveServerAfterRestart(IsAutoSelection, internetDirect: true, bothPathsDead: true, spareOnOtherServer) && ConnectedServer?.Id is { } deadServer)
        {
            // Primary and spare carried nothing: the reconnect would try this server's transports
            // first (about 9 s on Windows) before the next server.
            _adaptive.Penalize(_networkKey, deadServer, DateTimeOffset.UtcNow);
            SaveState();
            LogConnection($"Server {deadServer} carried nothing on either path; penalized for 30 minutes, the reconnect starts on the next server");
        }
        await OnTunnelLostAsync(ColituAcSpec.ReasonOfText(detail ?? "no traffic"));
    }

    /// <summary>
    /// Automatic mode leaves a server whose primary and spare both died mid-session while the
    /// internet works outside the tunnel. A server the user picked is kept, and so is the server
    /// when the spare ran on another server: two servers dying at once is this computer's network.
    /// Same rule on Windows and Android.
    /// </summary>
    internal static bool ShouldLeaveServerAfterRestart(bool automatic, bool internetDirect, bool bothPathsDead, bool spareOnOtherServer = false) =>
        automatic && internetDirect && bothPathsDead && !spareOnOtherServer;

    /// <summary>
    /// The transport gets a stall mark after the watcher's verdict only when the internet works outside
    /// the tunnel and it died alone: primary and spare dead together is the server's or the path's fault.
    /// Same rule on Windows and Android.
    /// </summary>
    internal static bool MarkTransportAfterRestart(bool internetDirect, bool bothPathsDead) => internetDirect && !bothPathsDead;

    /// <summary>The spare server's addresses were remembered with its settings: re-apply the kill switch rules.</summary>
    private async Task AllowSpareServerAsync(ColituSpareServer spare)
    {
        if (_killSwitch.IsEngaged && KillSwitchApplies)
        {
            await EngageKillSwitchAsync($"allow the new spare server {spare.ServerId}");
        }
    }

    /// <summary>Reloads the core with the same primary and the new spare; true when traffic flows again.</summary>
    private async Task<bool> ReloadCoreForSpareAsync(string reason)
    {
        if (!await _connectionLock.WaitAsync(0))
        {
            return true;
        }
        _autoReconnecting = true;
        try
        {
            if (Status != ColituVpnStatus.Connected || _userDisconnected)
            {
                return true;
            }
            LogConnection($"Reloading the VPN core ({reason})");
            _lastCoreMessage = null;
            await StopCoreAsync();
            ResetDirectConnections();
            await ReloadCoreAsync();
            var probe = await VerifyConnectionActiveAsync(ConnectedServer, 2);
            return probe.Success;
        }
        catch (Exception ex)
        {
            LogConnection($"VPN core reload failed: {ex.Message}");
            return false;
        }
        finally
        {
            _autoReconnecting = false;
            _connectionLock.Release();
        }
    }


    // ── Adaptive Connect 2.0: mid-session watcher, spare probe, spare swap ──
    /// <summary>A check through a working tunnel answers in well under a second; 3 s is a miss.</summary>
    private static readonly TimeSpan WatchProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Every 5 s for the first 90 s after the connect, then every 30 s (every transport). With a spare
    /// the primary alone (colitu-verify) and the normal path are checked at once; see <see cref="ColituTunnelWatch"/>.
    /// Between the rounds the spare's own health is probed and a replacement swapped in when quiet.
    /// </summary>
    private protected virtual async Task WatchTrafficAsync(long now)
    {
        SampleTraffic(now);
        var sinceConnect = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.Zero;
        if (now - _lastTrafficCheckAt < (long)ColituTunnelWatch.Interval(sinceConnect, _watch.Confirming).TotalMilliseconds)
        {
            await WatchSpareAsync(now);
            return;
        }
        _lastTrafficCheckAt = now;
        var roundStarted = Environment.TickCount64;
        var (port, credentials) = TunnelCheckTarget();
        var verify = _verifyInbound;
        var normalTask = ProbeThroughLocalProxyAsync(port, 1, roundTimeout: WatchProbeTimeout, credentials: credentials);
        var primaryTask = verify == null ? null
            : ProbeThroughLocalProxyAsync(verify.Port, 1, roundTimeout: WatchProbeTimeout, credentials: new NetworkCredential(verify.User, verify.Password));
        var normal = await normalTask;
        var primary = primaryTask == null ? null : await primaryTask;
        if (!CanWatch())
        {
            return;
        }
        var miss = !normal.Success || primary is { Success: false };
        var online = !miss || await InternetReachableDirectAsync();
        if (!CanWatch())
        {
            return;
        }
        var action = _watch.Round(primary?.Success, normal.Success, online);
        TrackDetection(miss && online, !miss, action, roundStarted);
        var detail = primary is { Success: false } ? primary.Detail : normal.Detail;
        if (miss && action == ColituWatchAction.None)
        {
            LogConnection($"Tunnel check missed (primary {(primary == null ? "-" : primary.Success ? "ok" : "miss")} {_watch.PrimaryMisses}/{ColituTunnelWatch.MissesForDead}, normal {(normal.Success ? "ok" : "miss")} {_watch.NormalMisses}/{ColituTunnelWatch.MissesForDead}): {detail}");
        }
        switch (action)
        {
            case ColituWatchAction.None:
                if (normal.Success)
                {
                    await OnWatchHealthyAsync(now);
                }
                return;
            case ColituWatchAction.Offline:
                await OnWatchOfflineAsync();
                return;
            case ColituWatchAction.SpareCarries:
                OnSpareCarries();
                return;
            case ColituWatchAction.PrimaryDead:
                await OnWatchPrimaryDeadAsync(detail);
                return;
            case ColituWatchAction.Reconnect:
                await OnWatchReconnectAsync(detail);
                return;
        }
    }

    /// <summary>detection_ms: from the first missed round of an outage to the watcher's verdict that the path is dead.</summary>
    private void TrackDetection(bool missWhileOnline, bool healthy, ColituWatchAction action, long roundStarted)
    {
        if (healthy)
        {
            _firstMissTick = 0;
            _lastDetectMs = null;
            return;
        }
        if (missWhileOnline && _firstMissTick == 0)
        {
            _firstMissTick = roundStarted;
        }
        if (action is ColituWatchAction.PrimaryDead or ColituWatchAction.Reconnect or ColituWatchAction.SpareCarries && _firstMissTick > 0)
        {
            var detected = Environment.TickCount64 - _firstMissTick;
            ColituInsights.Instance.Observe("detection_ms", detected);
            _lastDetectMs = (int)Math.Clamp(detected, 0, ColituAcSpec.MaxMs);
            _firstMissTick = -1;
        }
    }

    private void SampleTraffic(long now)
    {
        var bytes = ColituNetwork.PhysicalBytes();
        if (bytes < 0)
        {
            return;
        }
        _trafficSamples.Enqueue((now, bytes));
        while (_trafficSamples.Count > 0 && now - _trafficSamples.Peek().Tick > 15_000)
        {
            _trafficSamples.Dequeue();
        }
    }

    /// <summary>Bytes over the physical adapter in the last 10 s; -1 when unknown (counts as quiet).</summary>
    private long TrafficInWindow()
    {
        var samples = _trafficSamples.ToArray();
        if (samples.Length < 2)
        {
            return -1;
        }
        var latest = samples[^1];
        var start = samples.LastOrDefault(sample => latest.Tick - sample.Tick >= (long)ColituSpareHealth.QuietWindow.TotalMilliseconds, samples[0]);
        return Math.Max(0, latest.Bytes - start.Bytes);
    }

    private const long TrafficCheckIntervalMs = 10_000;
    private const int HysteriaStallChecks = ColituTunnelWatch.MissesForDead;
    private static readonly TimeSpan TransportSwitchMinInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Hysteria2 stopped carrying traffic in the middle of a session (Russian mobile networks
    /// throttle long-lived UDP flows). With the internet still there, the transport is demoted on
    /// this server and network for 6 hours and the same server is reconnected with the next transport,
    /// silently (one log line, no notice), at most once a minute. Without internet the usual
    /// reconnect runs (no demotion: the transport is not to blame).
    /// </summary>
    private async Task OnHysteriaStalledAsync(string detail)
    {
        if (!await InternetReachableDirectAsync())
        {
            LogConnection($"Tunnel carries no traffic ({detail}) and nothing answers outside it either; reconnecting");
            await OnTunnelLostAsync("no_network");
            return;
        }
        if (Status != ColituVpnStatus.Connected || _autoReconnecting || _userDisconnected
            || !ShouldSwitchTransport(_lastTransportSwitch, DateTimeOffset.UtcNow))
        {
            // Switched less than a minute ago: the verdict stays (one miss short), so the switch
            // happens as soon as the gap ends instead of after three more misses.
            _watch.Defer(ColituWatchAction.PrimaryDead);
            return;
        }
        _lastTransportSwitch = DateTimeOffset.UtcNow;
        var server = ConnectedServer;
        var shortMark = _adaptive.MarkMidSessionStall(_networkKey, server?.Id, "hysteria2", DateTimeOffset.UtcNow, provisional: false);
        SaveState();
        LogConnection($"Hysteria2 stalled mid-session ({HysteriaStallChecks} checks, last: {detail}); demoted on this server and network for {(shortMark ? "90 s (proven here: short penalty)" : "6 hours")}, switching to the next transport");
        await SwitchTransportAsync(server, detail);
    }
}
