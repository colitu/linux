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
    /// <summary>
    /// Pings every location with a probe address (see <see cref="ColituLatency"/>) and keeps the
    /// results, failed ones too, for the automatic order. Returns the successful pings by server id.
    /// </summary>
    public async Task<Dictionary<string, int>> MeasurePingsAsync(IReadOnlyCollection<ColituVpnServer> servers)
    {
        // Only a round taken with nothing of the VPN up decides which servers are unreachable.
        var vpnOff = Status == ColituVpnStatus.Disconnected;
        if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting && string.IsNullOrEmpty(ColituNetwork.ProbeInterfaceName()))
        {
            // With the tunnel up a probe that cannot be bound to the physical interface goes through the
            // tunnel and measures the distance to the exit, not to the server. The list shows the last
            // VPN-off pings instead (ColituReachability), else a display-only ping through the tunnel.
            await MeasureTunnelPingsAsync(servers.Where(ColituLatency.CanProbe).DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToList());
            return [];
        }
        var network = CurrentNetworkKey();
        var measured = await ColituLatency.MeasureAllAsync(servers);
        var at = DateTimeOffset.UtcNow;
        await RefreshPingRouteTargetsAsync(servers, TimeSpan.FromSeconds(1));
        // Only the servers that were measured (at most ColituLatency.MaxServers): the rest keep their old ping.
        var dialled = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers.Where(ColituLatency.CanProbe).DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).Take(ColituLatency.MaxServers))
        {
            dialled[server.Id!] = measured.TryGetValue(server.Id!, out var dialledMs) ? dialledMs : null;
            _pings[server.Id!] = new ColituPingSample(measured.TryGetValue(server.Id!, out var ms) ? ms : null, at, network);
            // Every measurement is a probe event (the last one of each hour per node is kept); routes are not nodes.
            if (!server.IsMultihop)
            {
                ColituInsights.Instance.AddEvent(new ColituAcEvent
                {
                    Kind = "probe",
                    NodeId = server.Id,
                    Outcome = measured.ContainsKey(server.Id!) ? "ok" : "fail",
                    Ms = measured.TryGetValue(server.Id!, out var probeMs) ? probeMs : null
                });
            }
        }
        _reachability.RecordRound(dialled, vpnOff, at);
        var failedCount = dialled.Count(item => item.Value == null);
        ColituEngineJournal.Instance.Add(ColituEngineJournal.PingRound, new
        {
            vpn_off = vpnOff,
            connected = Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting,
            total = dialled.Count,
            ok = dialled.Count - failedCount,
            failed = failedCount,
            unpinned = 0,
            path = "pinned"
        }, at);
        if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting)
        {
            // Not measurable bound to the interface and no VPN-off ping of the last 30 min: a display-only
            // ping through the tunnel, so the row does not say "— ms" for a server that is alive.
            await MeasureTunnelPingsAsync(dialled.Keys
                .Where(id => _reachability.NeedsTunnelPing(id, measured.ContainsKey(id), at))
                .Select(id => servers.First(server => string.Equals(server.Id, id, StringComparison.OrdinalIgnoreCase)))
                .ToList());
        }
        if (vpnOff)
        {
            var hidden = _reachability.Hidden(dialled.Keys, ReachabilityKeep());
            if (hidden.Count > 0)
            {
                LogConnection($"Unreachable with the VPN off (hidden from the list and the automatic choice): {hidden.Count}/{dialled.Count}");
                ColituEngineJournal.Instance.Add(ColituEngineJournal.Hidden, new { reason = "unreachable_vpn_off", servers = hidden.Order(StringComparer.OrdinalIgnoreCase).ToList(), of = dialled.Count }, at);
            }
            // TLS-PROBE-SPEC §3: the panel's measurement targets, at most every interval_h per network.
            _ = RunMeasureTargetsIfDueAsync();
            // T2: no foreign server answered (four or more, two countries or more): checked before any connect.
            if (AcEngine4Enabled && !_whitelistMode && ColituWhitelistLedger.PingsDue(servers, dialled) && _whitelistLedger.TryTakeCheck(network, at))
            {
                _ = CheckWhitelistAsync("no foreign server answered the pings with the VPN off", afterFailures: false, trigger: "pings");
            }
            // Most servers fail with the VPN off: the network may let only whitelisted addresses through.
            else if (AcEngine4Enabled && dialled.Count >= 2 && failedCount * 2 >= dialled.Count)
            {
                _ = CheckWhitelistAsync("most servers unreachable with the VPN off", afterFailures: false);
            }
        }
        return measured;
    }

    /// <summary>
    /// TLS-PROBE-SPEC §3: with the VPN off (not connected, not connecting) and targets from the panel, at most once
    /// per interval_h on this network: every target TLS-probed in parallel outside the tunnel, the whole run ≤ 8 s,
    /// one probe event each (measure:true). Cellular too; through an engaged kill switch. Only while the panel takes the events. Never throws.
    /// </summary>
    private async Task RunMeasureTargetsIfDueAsync()
    {
        try
        {
            var targets = _session.MeasureTargets;
            if (targets == null || !ColituInsights.Instance.TlsProbeEvents)
            {
                return;
            }
            var network = CurrentNetworkKey();
            var now = DateTimeOffset.UtcNow;
            var vpnOn = Status != ColituVpnStatus.Disconnected || !TunnelOff;
            TimeSpan? since = _session.MeasureRuns is { } runs && runs.TryGetValue(network, out var last) ? now - last : null;
            if (!ColituIpBlock.MeasureDue(vpnOn, targets.Targets.Count, since, targets.IntervalH) || Interlocked.Exchange(ref _measuring, 1) == 1)
            {
                return;
            }
            try
            {
                var remembered = (_session.MeasureRuns ?? []).Where(item => item.Key != network)
                    .OrderByDescending(item => item.Value).Take(31)
                    .ToDictionary(item => item.Key, item => item.Value);
                remembered[network] = now;
                lock (_sessionGate)
                {
                    _session = _session with { MeasureRuns = remembered };
                }
                SaveState();
                using var budget = new CancellationTokenSource(ColituIpBlock.MeasureRunMs);
                var results = await ColituTlsProbe.ProbeManyAsync(targets.Targets, target => target.Host, target => target.Port, target => target.Sni,
                    ColituNetwork.ProbeInterfaceName(), requirePin: false, OpenTlsProbes(), budget.Token);
                if (Status != ColituVpnStatus.Disconnected || !TunnelOff)
                {
                    // A connect started meanwhile: never a measurement taken next to (or through) the tunnel.
                    LogConnection("TLS measurement: the VPN started during the run, results dropped");
                    return;
                }
                foreach (var (target, result) in results)
                {
                    if (result != null)
                    {
                        ColituInsights.Instance.AddEvent(ColituTlsProbe.Event(target.NodeId, target.Protocol, result, measure: true));
                    }
                }
                LogConnection($"TLS measurement: {string.Join(", ", results.Where(item => item.Result != null).GroupBy(item => item.Result!.Class).Select(group => $"{group.Key} {group.Count()}"))} of {targets.Targets.Count}");
            }
            finally
            {
                Interlocked.Exchange(ref _measuring, 0);
            }
        }
        catch (Exception ex)
        {
            LogConnection($"TLS measurement failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The engaged nftables kill switch drops the TLS probes: the resolved address and port pairs get a uid-scoped
    /// 10 s exception first (like the whitelist check). Null when the switch is not engaged.
    /// </summary>
    private Func<IReadOnlyList<(IPAddress Address, int Port)>, Task>? OpenTlsProbes() =>
        _killSwitch.IsEngaged ? pairs => _killSwitch.AllowTlsProbesAsync(pairs) : null;

    /// <summary>
    /// Display-only pings through the tunnel (<see cref="ColituTunnelPing"/>) for servers without any
    /// other ping while connected. Recorded with the "tunnel" mark: shown in the list, used as the AC4
    /// latency feature (journaled as tunnel), never in the hiding decision. Never throws.
    /// </summary>
    private async Task MeasureTunnelPingsAsync(IReadOnlyCollection<ColituVpnServer> targets)
    {
        var now = DateTimeOffset.UtcNow;
        var needed = targets.Where(server => !_reachability.HasRecentOffPing(server.Id, now)).ToList();
        if (needed.Count == 0 || Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting))
        {
            return;
        }
        try
        {
            var (port, credentials) = TunnelCheckTarget();
            var results = await ColituTunnelPing.MeasureAsync(needed, port, credentials).WaitAsync(TimeSpan.FromSeconds(15));
            var at = DateTimeOffset.UtcNow;
            _reachability.RecordTunnel(results, at);
            var ok = results.Count(result => result.Value != null);
            LogConnection($"Bound pings missed {needed.Count} server(s) without a VPN-off ping of the last 30 min: measured through the tunnel (display only, never hides): {ok} ok");
            ColituEngineJournal.Instance.Add(ColituEngineJournal.PingRound, new
            {
                vpn_off = false,
                connected = true,
                path = "tunnel",
                total = results.Count,
                ok,
                failed = results.Count - ok
            }, at);
        }
        catch (Exception ex)
        {
            LogConnection($"Pings through the tunnel failed: {ex.GetType().Name}");
        }
    }

    /// <summary>The ping a location row shows (see <see cref="ColituReachability.DisplayPing"/>); null shows "— ms".</summary>
    public int? DisplayPing(string? serverId) =>
        _reachability.DisplayPing(serverId, Status != ColituVpnStatus.Disconnected, DateTimeOffset.UtcNow);

    /// <summary>
    /// Servers (and routes) the list hides: unreachable in two VPN-off rounds in a row, after the
    /// safeguards; never the connected server or the one being connected to / picked.
    /// </summary>
    public HashSet<string> HiddenServerIds(IEnumerable<string?> ids, IEnumerable<string?>? keep = null) =>
        _reachability.Hidden(ids, ReachabilityKeep().Concat(keep ?? []));

    /// <summary>The connected server and the one being connected to: never hidden.</summary>
    private List<string?> ReachabilityKeep() =>
    [
        ConnectedServer?.Id,
        Status is ColituVpnStatus.Disconnected ? null : SelectedServer?.Id,
        SavedServerId,
        .. ColituLocationSort.WhitelistKeepVisible(_lastServers, _whitelistMode)
    ];

    /// <summary>What the automatic choice ranks: the list without the unreachable servers (<see cref="ColituReachability"/>).</summary>
    private List<ColituVpnServer> AutoCandidates() =>
        _reachability.Visible(_lastServers, server => server.Id, [ConnectedServer?.Id, .. ColituLocationSort.WhitelistKeepVisible(_lastServers, _whitelistMode)]);

    /// <summary>
    /// A connect that starts before the first server list (the PC was shut down while connected):
    /// without a list the panel chooses, knowing nothing of what is blocked on this network, and keeps
    /// that server for 24 h. The list is waited for at most 4 s; after that the panel chooses as before.
    /// </summary>
    private async Task EnsureServerListAsync(CancellationToken token)
    {
        try
        {
            await GetServersAsync().WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogConnection($"Server list before connecting failed ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// Automatic mode ranks the servers by ping, and a ping is only believed for ten minutes on the
    /// network it was taken on. After a network change or a long pause most of them are stale and the
    /// order silently fell back to the panel's: a far server could come first. Measure again (at most
    /// 4 s) before ranking, outside the tunnel and while nothing blocks the probes.
    /// </summary>
    private async Task EnsureFreshPingsAsync(CancellationToken token)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var candidates = _lastServers.Where(item => !item.IsMultihop && ColituLatency.CanProbe(item)).ToList();
            if (candidates.Count == 0)
            {
                return;
            }
            var fresh = candidates.Count(item => _pings.TryGetValue(item.Id!, out var sample) && sample.IsFresh(_networkKey, now));
            if (fresh * 2 >= candidates.Count)
            {
                return;
            }
            LogConnection($"Pings are stale on this network ({fresh}/{candidates.Count} fresh); measuring before choosing the best server");
            await MeasurePingsAsync(candidates).WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogConnection($"Measuring pings before connecting failed: {ex.Message}");
        }
    }

    /// <summary>"&lt;link&gt;|&lt;client_network&gt;" of the network this computer is on now; the link kind is looked up at most every 5 s.</summary>
    private string CurrentNetworkKey()
    {
        var now = Environment.TickCount64;
        if (_linkKind == null || now - Interlocked.Read(ref _linkKindAt) > 5000)
        {
            _linkKind = ColituNetwork.LinkKind();
            Interlocked.Exchange(ref _linkKindAt, now);
        }
        return ColituAdaptiveConnect.NetworkKey(_linkKind, _session.ClientNetwork);
    }

    /// <summary>Saves the panel's view of this device's network; values fetched through the VPN never overwrite.</summary>
    private void RememberClientNetwork(ColituServersResponse servers)
    {
        var place = ColituAdaptiveConnect.ListPlace(TunnelOff, servers.ClientCountry, servers.ClientNetwork);
        lock (_sessionGate)
        {
            var country = place.Country.NullIfEmpty() ?? _session.ClientCountry;
            var network = ColituAdaptiveConnect.ResolveClientNetwork(place.Network, _session.ClientNetwork);
            var session = _session with { ClientCountry = country, ClientNetwork = network };
            if (servers.AdaptiveConnect3 is { } ac3)
            {
                // Through the VPN too: the switch belongs to the device, not to the network.
                session = session with { AdaptiveConnect3Remote = ac3 };
                ColituAdaptiveConnect3.SetRemote(ac3);
            }
            if (servers.AcEngine4 is { } ac4)
            {
                session = session with { AcEngine4Remote = ac4 };
            }
            if (servers.WhitelistProbe.Count > 0)
            {
                session = session with { WhitelistProbe = servers.WhitelistProbe };
            }
            // TLS probe events only while the last list said the panel takes their fields (an older panel refuses the whole report).
            ColituInsights.Instance.TlsProbeEvents = servers.TlsProbeEvents;
            ColituInsights.Instance.FingerprintEvents = servers.FingerprintEvents;
            if (servers.FingerprintPolicy == null)
            {
                // An old panel: the endpoint's own fingerprint, as before.
                session = session with { FingerprintPolicy = null };
            }
            else if (place.Network.IsNotEmpty() || _session.FingerprintPolicy == null)
            {
                // Through the tunnel the panel sees a foreign network: the policy of this network stays.
                session = session with { FingerprintPolicy = servers.FingerprintPolicy };
            }
            if (place.Network.IsNotEmpty() || servers.MeasureTargets != null)
            {
                // Fetched with the VPN off the list is the truth (absent = nothing to measure); through the tunnel the
                // panel sees a foreign address and sends none, so the last list stays.
                session = session with { MeasureTargets = servers.MeasureTargets };
            }
            if (place.Network.IsNotEmpty())
            {
                // Fetched with the VPN off: the token and the hints belong to this network (no hints = none blocked).
                session = session with
                {
                    NetworkHintsBlocked = servers.NetworkHintsBlocked,
                    NetworkHintsPreferred = servers.NetworkHintsPreferred,
                    NetworkHintsServers = servers.NetworkHintsServers,
                    NetworkHintsNetwork = place.Network
                };
                if (servers.NetworkToken.IsNotEmpty())
                {
                    session = session with
                    {
                        NetworkToken = servers.NetworkToken,
                        NetworkTokenNetwork = place.Network,
                        NetworkTokenAt = DateTimeOffset.UtcNow,
                        NetworkTokenPlace = ColituNetwork.PhysicalNetworkFingerprint()
                    };
                }
            }
            if (session == _session)
            {
                return;
            }
            _session = session;
        }
        SaveState();
    }

    /// <summary>The panel's tokens are valid for 48 h.</summary>
    private static readonly TimeSpan NetworkTokenValidFor = TimeSpan.FromHours(48);

    /// <summary>The network token for the network this PC is on (the last one seen with the VPN off), unless expired.</summary>
    private string? CurrentNetworkToken() =>
        _session.NetworkToken.IsNotEmpty() && string.Equals(_session.NetworkTokenNetwork, _session.ClientNetwork, StringComparison.Ordinal)
        && _session.NetworkTokenAt is { } at && DateTimeOffset.UtcNow - at < NetworkTokenValidFor
            ? _session.NetworkToken
            : null;

    /// <summary>
    /// The token sent with <c>GET /servers</c>: through WARP or a multihop exit the panel sees a foreign IP,
    /// and a valid RU token keeps the country (and the RU-only whitelist entry). Only the token of the
    /// physical network this PC is on now; after a network change none, never the old one.
    /// </summary>
    private string? ServersNetworkToken() => ServersNetworkToken(_session, ColituNetwork.PhysicalNetworkFingerprint(), DateTimeOffset.UtcNow);

    internal static string? ServersNetworkToken(ColituVpnSession session, string? currentPlace, DateTimeOffset now) =>
        session.NetworkToken.IsNotEmpty() && session.NetworkTokenNetwork.IsNotEmpty()
        && string.Equals(session.NetworkTokenNetwork, session.ClientNetwork, StringComparison.Ordinal)
        && session.NetworkTokenAt is { } at && now - at < NetworkTokenValidFor
        && session.NetworkTokenPlace.IsNotEmpty() && string.Equals(session.NetworkTokenPlace, currentPlace, StringComparison.Ordinal)
            ? session.NetworkToken
            : null;

    /// <summary>Protocols the panel's hints call blocked on the current network.</summary>
    private IReadOnlyCollection<string> HintedBlockedList() =>
        string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsBlocked ?? [] : [];

    private bool HintedBlocked(string protocol) =>
        ColituAdaptiveConnect.HintSaysBlocked(HintedBlockedList(), protocol, _adaptive, _networkKey, DateTimeOffset.UtcNow);

    /// <summary>Protocols the panel's hints call preferred on the current network (same network binding as the blocked ones).</summary>
    private IReadOnlyList<string> HintedPreferredList() =>
        string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsPreferred ?? [] : [];

    /// <summary>Asks the panel's bootstrap for the ad-blocking resolvers (<see cref="ColituAdBlock"/>); failures keep the last list.</summary>
    private async Task RefreshAdBlockAsync()
    {
        try
        {
            var bootstrap = await ColituAuthService.Instance.GetAuthorizedJsonAsync<JsonElement>("/client/bootstrap");
            if (ColituAdBlock.Remember(bootstrap))
            {
                LogConnection($"Ad-blocking resolvers from the panel: {ColituAdBlock.Servers.Length}");
            }
        }
        catch (Exception ex)
        {
            LogConnection($"Bootstrap for the ad-blocking resolvers failed ({ex.GetType().Name}); the last list stays");
        }
    }

    public async Task<ColituServersResponse> GetServersAsync()
    {
        try
        {
            var servers = await _api.GetServersAsync(ServersNetworkToken());
            RememberClientNetwork(servers);
            // Routes are looked up by id like nodes: a saved choice may be one of them.
            _lastServers = servers.Servers.Concat(servers.Multihop).ToList();
            _multihopRoutes = servers.Multihop;
            // Never blocks the caller: the recovery set follows the server list (VPN on or off).
            _ = RefreshRecoverySetIfDueAsync();
            // The ad-blocking resolvers come with the bootstrap; kept for the next connect.
            _ = RefreshAdBlockAsync();
            // Adaptive Connect 4: the decision model (6 h cache, only with the switch on).
            _ = RefreshAcModelIfDueAsync();
            // ColituGecko: whether the protocol menu offers it (once per app run, in the background).
            CheckGeckoOfferInBackground();
            if (!IsAutoSelection && SelectedServer == null && _session.SelectedServerId.IsNotEmpty())
            {
                SelectedServer = _lastServers.FirstOrDefault(s => string.Equals(s.Id, _session.SelectedServerId, StringComparison.OrdinalIgnoreCase));
            }
            if (Rotation == null)
            {
                // Known before the first connect: a rotation restricts the transports to VLESS.
                _ = TryLoadRotationAsync();
            }
            return servers;
        }
        catch (ColituApiException ex) when (IsPlanError(ex))
        {
            return new ColituServersResponse { PlanRequired = true };
        }
    }

    // ── Multihop routes and the rotating exit IP ───────────────────────────
    private List<ColituVpnServer> _multihopRoutes = [];

    /// <summary>The double-VPN routes of the last server list.</summary>
    public IReadOnlyList<ColituVpnServer> MultihopRoutes => _multihopRoutes;

    /// <summary>The account's rotating-IP preference; null until it was fetched.</summary>
    public ColituRotationPreference? Rotation { get; private set; }

    /// <summary>The exit rotates on a schedule (VLESS only, so the connection avoids Hysteria2).</summary>
    public bool RotationActive => Rotation?.Active == true;

    /// <summary>The connected tunnel is a multihop route.</summary>
    public bool OnMultihopRoute => Status == ColituVpnStatus.Connected && ConnectedServer is { IsMultihop: true };

    public async Task<ColituRotationPreference> LoadRotationAsync(CancellationToken token = default)
    {
        var preference = await _api.GetRotationAsync(token);
        Rotation = preference;
        return preference;
    }

    private async Task TryLoadRotationAsync()
    {
        try
        {
            await LoadRotationAsync();
        }
        catch (Exception ex)
        {
            // An older panel has no rotation; the preference is simply unknown (off).
            LogConnection($"Rotation preference not loaded: {ex.GetType().Name}");
        }
    }

    public async Task<ColituRotationPreference> SaveRotationAsync(int intervalSeconds, IEnumerable<string> countries, CancellationToken token = default)
    {
        var preference = await _api.SetRotationAsync(intervalSeconds, countries, token);
        Rotation = preference;
        return preference;
    }

    /// <summary>
    /// Rotation status of the node this device is connected to; null when not connected to a
    /// node (a multihop route has fixed ends and does not rotate).
    /// </summary>
    public async Task<ColituRotationStatus?> GetRotationStatusAsync(CancellationToken token = default)
    {
        if (Status != ColituVpnStatus.Connected || ConnectedServer is not { IsMultihop: false, Id: { Length: > 0 } nodeId })
        {
            return null;
        }
        return await _api.GetRotationStatusAsync(nodeId, token);
    }

    public async Task<ColituStatsResponse?> GetStatsAsync()
    {
        try
        {
            return await _api.GetStatsAsync();
        }
        catch (ColituApiException ex) when (IsPlanError(ex))
        {
            return null;
        }
    }
}
