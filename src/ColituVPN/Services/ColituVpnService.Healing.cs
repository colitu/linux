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
    /// <summary>At most one automatic transport switch per <see cref="TransportSwitchMinInterval"/>.</summary>
    internal static bool ShouldSwitchTransport(DateTimeOffset? lastSwitch, DateTimeOffset now) =>
        lastSwitch == null || now - lastSwitch.Value >= TransportSwitchMinInterval;

    /// <summary>
    /// A Russian and two foreign addresses that accept TCP on 443. While the kill switch blocks, only
    /// 8.8.8.8 answers (the app may reach it on TCP 443 as a DoH resolver: <see cref="EngageKillSwitchAsync"/>);
    /// 208.67.222.222 is no longer let through, so a browser cannot use it either.
    /// </summary>
    private static readonly IPAddress[] DirectReferences = [IPAddress.Parse("77.88.8.8"), IPAddress.Parse("208.67.222.222"), IPAddress.Parse("8.8.8.8")]; // no Cloudflare: throttled in Russia

    /// <summary>
    /// Whether the internet answers outside the tunnel (TCP 443, bound to the physical interface).
    /// True when that can't be checked (no physical interface found).
    /// </summary>
    private protected virtual async Task<bool> InternetReachableDirectAsync()
    {
        if (!ColituNetwork.HasDefaultRoute())
        {
            return false;
        }
        if (ColituNetwork.PhysicalInterfaceName() is not { } device)
        {
            return true;
        }
        var checks = DirectReferences.Select(address => ColituLatency.ConnectMsAsync(address, 443, device)).ToList();
        while (checks.Count > 0)
        {
            var done = await Task.WhenAny(checks);
            if (await done != null)
            {
                return true;
            }
            checks.Remove(done);
        }
        return false;
    }

    /// <summary>
    /// Reconnects to <paramref name="server"/> (the node the tunnel ran through) without a notice;
    /// the stall mark puts the demoted transport last. When that fails, the usual automatic
    /// reconnect takes over (with its notices: the tunnel is down then).
    /// </summary>
    private async Task SwitchTransportAsync(ColituVpnServer? server, string? detail = null)
    {
        // "Best server" ranks again: the server that just worked on this network comes first
        // (unless it is penalized), and a failure moves on to the next one.
        var target = IsAutoSelection ? null
            : server is { IsMultihop: false, Id.Length: > 0 } ? server
            : SelectedServer ?? FindServer(_session.SelectedServerId);
        var failed = false;
        var transportBefore = _activeTransport;
        // A recovery opens here and is counted when it ends (below, or in the reconnect after a failure).
        StartRecovery(detail ?? "no traffic");
        _autoReconnecting = true;
        try
        {
            if (KillSwitchApplies && !_killSwitch.IsEngaged)
            {
                // Before the core goes down: nothing may leave outside the tunnel meanwhile.
                await EngageKillSwitchAsync("switching transport");
            }
            await _connectionLock.WaitAsync();
            try
            {
                if (_userDisconnected)
                {
                    return;
                }
                SetStatus(ColituVpnStatus.Reconnecting);
                await StopCoreAsync();
                await ConnectCoreAsync(target, keepPreference: true);
                failed = Status != ColituVpnStatus.Connected;
            }
            finally
            {
                _connectionLock.Release();
            }
        }
        catch (Exception ex)
        {
            failed = true;
            LogConnection($"Transport switch did not connect: {ex.Message}");
        }
        finally
        {
            _autoReconnecting = false;
        }
        if (!_userDisconnected)
        {
            // Counted when the switch has ended, success or failure.
            NoteProtocolSwitch(transportBefore, _activeTransport, !failed);
            if (!failed)
            {
                CompleteRecovery(true);
            }
        }
        if (failed && !_userDisconnected)
        {
            await OnTunnelLostAsync(ColituAcSpec.ReasonOfText(detail ?? "no traffic"));
        }
    }

    /// <summary>The recovery at work until it connected or gave up (null: none).</summary>
    private object? _recovering;

    /// <param name="dropReason">Why the tunnel was lost (a <see cref="ColituAcSpec.Reasons"/> name), for the drop event.</param>
    private protected async Task OnTunnelLostAsync(string dropReason = "other")
    {
        // One lost tunnel has several witnesses (watchdog, address events, gecko-client): one recovery.
        var recovery = new object();
        if (_userDisconnected || Interlocked.CompareExchange(ref _recovering, recovery, null) != null)
        {
            return;
        }
        try
        {
            NoteDrop(dropReason);
            if (KillSwitchApplies && await EngageKillSwitchAsync("tunnel lost"))
            {
                Notice?.Invoke("info.killSwitch");
            }
            await AutoReconnectAsync(recovery);
        }
        finally
        {
            Interlocked.CompareExchange(ref _recovering, null, recovery);
        }
    }

    private async Task VerifyAfterResumeAsync()
    {
        // Not a fixed delay: a slow Wi-Fi that joins late would make the tunnel look dead and be rebuilt for nothing.
        var sinceWake = Stopwatch.StartNew();
        TimeSpan? upSince = null;
        while (true)
        {
            var networkUp = NetworkInterface.GetIsNetworkAvailable() && ColituNetwork.HasDefaultRoute();
            upSince = networkUp ? upSince ?? sinceWake.Elapsed : null;
            if (ColituResumeWait.ShouldCheck(sinceWake.Elapsed, upSince is { } since ? sinceWake.Elapsed - since : null) || _userDisconnected)
            {
                if (!networkUp)
                {
                    LogConnection($"Resume: the network is still not up after {sinceWake.Elapsed.TotalSeconds:0} s; checking the tunnel anyway");
                }
                break;
            }
            await Task.Delay(ColituResumeWait.PollInterval);
        }
        await CheckAfterResumeAsync();
    }

    private protected async Task CheckAfterResumeAsync()
    {
        if (Status != ColituVpnStatus.Connected || _autoReconnecting)
        {
            return;
        }
        var tunnel = ConnectedAt;
        var probe = await ProbeAfterResumeAsync();
        // The answer is about the tunnel that was checked, not about one the user got meanwhile.
        if (!probe.Success && CanWatch() && ConnectedAt == tunnel)
        {
            LogConnection($"Tunnel check after resume failed: {probe.Detail}");
            await OnTunnelLostAsync(ColituAcSpec.ResumeReason);
        }
    }

    private protected virtual Task<ColituTrafficProbeResult> ProbeAfterResumeAsync()
    {
        var (port, credentials) = TunnelCheckTarget();
        return ProbeThroughLocalProxyAsync(port, credentials: credentials);
    }

    private async Task AutoReconnectAsync(object recovery)
    {
        _autoReconnecting = true;
        var transportBefore = _activeTransport;
        // Opens a recovery unless one is already open (a failed transport switch); counted when it ends.
        StartRecovery(null);
        try
        {
            for (var attempt = 1; attempt <= 3 && !_userDisconnected; attempt++)
            {
                try
                {
                    await ReconnectAsync();
                    // Not when another connect or Disconnect took this one's place.
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                        FinishRecovery(transportBefore);
                    }
                    return;
                }
                catch (ColituPlanRequiredException)
                {
                    Notice?.Invoke("err.noPlan");
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    // The paused screen takes over; no background retries against the limit.
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Automatic reconnect attempt {attempt} failed: {ex.Message}");
                    await PauseAsync(TimeSpan.FromSeconds(attempt * 3));
                    if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting || _connectionLock.CurrentCount == 0)
                    {
                        // The user connected (or is connecting) meanwhile: the next attempt would cancel
                        // that connect or tear the new tunnel down.
                        LogConnection("Automatic reconnect stopped: a connect started meanwhile");
                        return;
                    }
                }
            }

            if (_userDisconnected)
            {
                return;
            }

            CompleteRecovery(false);
            LastError = Loc.I["err.reconnectFailed"];
            SetStatus(ColituVpnStatus.Error);
            Notice?.Invoke("err.reconnectFailed");
            // From here on the user may connect; a loss of that tunnel is a new one.
            Interlocked.CompareExchange(ref _recovering, null, recovery);

            // With the kill switch holding the connection closed, keep retrying in
            // the background so the internet returns as soon as the VPN can. "Best server" moves
            // on each time: the servers that failed are penalized on this network and rank last
            // (the oldest penalty first), so the retries walk down the list instead of hitting
            // the same node every 20 s. A server the user picked stays the target.
            while (!_userDisconnected && _killSwitch.IsEngaged && Status == ColituVpnStatus.Error && ColituAuthService.Instance.DevicePause == null)
            {
                await PauseAsync(TimeSpan.FromSeconds(20));
                if (_userDisconnected || !_killSwitch.IsEngaged || Status != ColituVpnStatus.Error || _connectionLock.CurrentCount == 0)
                {
                    continue;
                }
                try
                {
                    await ReconnectAsync();
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                    }
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Background reconnect failed: {ex.Message}");
                    SetStatus(ColituVpnStatus.Error);
                }
            }
        }
        finally
        {
            _autoReconnecting = false;
        }
    }
}
