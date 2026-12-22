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

public sealed partial class ColituVpnService
{
    // ── Warm spare: a second path inside the running core ──────────────────
    /// <summary>The spare's settings may take this long; after that the connect goes on without them.</summary>
    private static readonly TimeSpan SpareFetchBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Automatic mode: fetches the settings of the next ranked server (not failed, not penalized
    /// on this network) for the warm spare, next to the primary's. Null when there is no such
    /// server or the setting is off.
    /// </summary>
    private ColituSpareFetch? StartSpareFetch(bool automatic, IReadOnlyList<ColituVpnServer> ranked, ColituVpnServer? target, IReadOnlyCollection<string> failed, CancellationToken token)
    {
        if (!automatic || !Preferences.WarmSpareEnabled)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var spare = ranked.FirstOrDefault(item => item.Id is { Length: > 0 } id
            && !string.Equals(id, target?.Id, StringComparison.OrdinalIgnoreCase)
            && !failed.Contains(id, StringComparer.OrdinalIgnoreCase)
            && !_adaptive.IsPenalized(_networkKey, id, now)
            && !HintedServers().Contains(id, StringComparer.OrdinalIgnoreCase));
        return spare == null ? null : new ColituSpareFetch(spare.Id!, FetchSpareServerAsync(spare, token));
    }

    private async Task<ColituSpareServer?> FetchSpareServerAsync(ColituVpnServer server, CancellationToken token)
    {
        var cacheKey = SpareCacheKey(server.Id!);
        ColituVpnConfigResponse? config = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(SpareFetchBudget);
            config = await _api.GetConfigAsync(null, budget.Token, node: server.Id);
            if (config != null)
            {
                SaveCachedConfig(cacheKey, config);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LogConnection($"Warm spare settings for server {server.Id} not fetched in {SpareFetchBudget.TotalSeconds:0} s ({ex.GetType().Name})");
        }
        return ToSpareServer(config ?? LoadCachedConfig(cacheKey), server.Id!, cached: config == null);
    }

    /// <summary>The spare server's transports as profiles (never stored in the profile list); null when unusable.</summary>
    private ColituSpareServer? ToSpareServer(ColituVpnConfigResponse? config, string serverId, bool cached = true)
    {
        if (config == null || config.Server?.IsMultihop == true
            || (config.ServerId.IsNotEmpty() && !string.Equals(config.ServerId, serverId, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        if (RotationActive)
        {
            // A rotating exit runs on VLESS only, the spare too.
            config = ColituApiClient.RestrictToVless(config);
            if (config == null)
            {
                return null;
            }
        }
        var items = config.Candidates
            .Select(candidate => (candidate.Protocol, Item: FmtHandler.ResolveConfig(
                ColituFingerprint.WithFingerprint(candidate.ShareLink, candidate.Protocol, ChosenFingerprint()), out _)))
            .Where(item => item.Item != null && item.Protocol.IsNotEmpty())
            // The import defaults (TLS for Hysteria2/TUIC): without them sing-box would not start at all.
            .Select(item => (item.Protocol, Item: ColituWarmSpare.NormalizeSpareProfile(item.Item!)))
            .ToList();
        foreach (var (_, item) in items)
        {
            // The kill switch lets the known server addresses through (cached settings were never pinned here).
            if (IPAddress.TryParse(item.Address, out var address))
            {
                ColituNetwork.RememberServerAddress(address);
            }
        }
        return items.Count == 0 ? null : new ColituSpareServer(serverId, items, config, cached);
    }

    /// <summary>The spare server if its settings are already here (or cached); the connect never waits for them.</summary>
    private ColituSpareServer? TakeSpareServer(ColituSpareFetch? fetch, string? primaryId)
    {
        if (fetch == null)
        {
            return null;
        }
        ColituSpareServer? spare;
        if (fetch.Task.IsCompleted)
        {
            spare = fetch.Task.IsCompletedSuccessfully ? fetch.Task.Result : null;
        }
        else
        {
            LogConnection("Warm spare settings not here yet; connecting with the cached ones, if any");
            spare = ToSpareServer(LoadCachedConfig(SpareCacheKey(fetch.ServerId)), fetch.ServerId, cached: true);
        }
        return spare != null && !string.Equals(spare.ServerId, primaryId, StringComparison.OrdinalIgnoreCase) ? spare : null;
    }

    private static string SpareCacheKey(string serverId) => serverId;

    /// <summary>
    /// The spare behind <paramref name="primaryProtocol"/> (Adaptive Connect 2.0). Automatic mode: a
    /// transport proven on this network on the next ranked server (the primary's own first; same
    /// family allowed), only if nothing is proven the other family. Otherwise (manual server, or
    /// nothing fits there) the same server: the other family, Shadowsocks last, never the primary's
    /// own transport. Stalled transports, penalized servers, multihop routes and what failed as a
    /// spare in this connect (<paramref name="excluded"/>, "server|transport") never; hinted-blocked
    /// ones only when nothing else is left. Only transports the primary's core can run.
    /// </summary>
    private ColituSparePlan? PlanSpare(string primaryProtocol, ProfileItem primary, List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles,
        ColituVpnConfigResponse config, ColituVpnServer? server, ISet<string>? excluded = null)
    {
        if (!SpareAllowed(Preferences, server, config))
        {
            LogConnection(Preferences.WarmSpareEnabled ? "warm spare none: multihop route" : "warm spare none: turned off");
            return null;
        }
        var singBox = ColituWarmSpare.IsUdp(primaryProtocol);
        var serverId = config.ServerId ?? server?.Id;
        var now = DateTimeOffset.UtcNow;
        var proven = _adaptive.ProvenOnNetwork(_networkKey, now);
        bool Excluded(string? id, string protocol) => excluded?.Contains(SpareKey(id, protocol)) == true;
        if (_spareServer is { } other && !string.Equals(other.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
            && !_adaptive.IsPenalized(_networkKey, other.ServerId, now)
            && ColituWarmSpare.ChooseOnNextServer(primaryProtocol, other.Items.Select(item => item.Protocol), singBox,
                protocol => proven.Contains(protocol, StringComparer.OrdinalIgnoreCase),
                protocol => SpareStalled(other.ServerId, protocol) || Excluded(other.ServerId, protocol), HintedBlocked) is { } choice)
        {
            var plan = new ColituSparePlan(primary.IndexId, other.Items.First(item => item.Protocol == choice.Protocol).Item, choice.Protocol, other.ServerId, choice.Reason, other.ServerId);
            LogSpareAttached(plan, primaryProtocol, proven, other.Items.Select(item => item.Protocol), other.Cached ? "cached" : "fetched");
            return plan;
        }
        if (ColituWarmSpare.ChooseOnSameServer(primaryProtocol, profiles.Select(item => item.Candidate.Protocol), singBox,
                protocol => SpareStalled(serverId, protocol), HintedBlocked, protocol => Excluded(serverId, protocol)) is { } same)
        {
            var plan = new ColituSparePlan(primary.IndexId, profiles.First(item => item.Candidate.Protocol == same.Protocol).Profile, same.Protocol, serverId, same.Reason);
            LogSpareAttached(plan, primaryProtocol, proven, profiles.Select(item => item.Candidate.Protocol), "fetched");
            return plan;
        }
        LogConnection($"warm spare none: nothing fits behind {primaryProtocol} (proven here [{string.Join(", ", proven)}])");
        return null;
    }

    private void LogSpareAttached(ColituSparePlan plan, string primaryProtocol, IEnumerable<string> proven, IEnumerable<string> offered, string source)
    {
        var stalled = offered.Distinct(StringComparer.OrdinalIgnoreCase).Where(protocol => _adaptive.IsStalled(_networkKey, plan.ServerId, protocol, DateTimeOffset.UtcNow));
        LogConnection($"warm spare attached: {plan.NextServerId ?? "same server"}/{plan.Protocol} (primary {primaryProtocol}; spare reason: {plan.Reason}; proven here [{string.Join(", ", proven)}]; stalled [{string.Join(", ", stalled)}]; profile {source})");
    }

    /// <summary>Stall marks for the spare choice; ignored in a round where they cover (almost) every transport.</summary>
    private bool SpareStalled(string? serverId, string protocol) =>
        !_marksIgnored && _adaptive.IsStalled(_networkKey, serverId, protocol, DateTimeOffset.UtcNow);

    private static string SpareKey(string? serverId, string protocol) => $"{serverId ?? "-"}|{protocol}";

    private static string Describe(ColituSparePlan plan) => $"{plan.NextServerId ?? "same server"}/{plan.Protocol}";

    /// <summary>No spare with the setting off or on a multihop route (its ends are fixed).</summary>
    internal static bool SpareAllowed(ColituVpnPreferences preferences, ColituVpnServer? server, ColituVpnConfigResponse config) =>
        preferences.WarmSpareEnabled && server is not { IsMultihop: true } && config.Server is not { IsMultihop: true };

    /// <summary>
    /// Adds the planned spare to the main
    /// core's config (the TUN front of an Xray tunnel and other configs stay as generated). Any
    /// problem leaves the config without a spare.
    /// </summary>
    private string ApplyWarmSpare(CoreConfigContext context, string json)
    {
        var plan = _sparePlan;
        if (plan == null || !string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            var singBox = context.RunCoreType == ECoreType.sing_box;
            if (!ColituWarmSpare.RunsOn(plan.Protocol, singBox))
            {
                LogConnection($"Warm spare {plan.Protocol} does not run in {context.RunCoreType}; none this time");
                return json;
            }
            var spareContext = context with { Node = plan.Spare };
            var generated = singBox
                ? new CoreConfigSingboxService(spareContext).GenerateClientConfigContent()
                : new CoreConfigV2rayService(spareContext).GenerateClientConfigContent();
            var outbound = generated.Success && generated.Data?.ToString() is { } spareJson ? ColituWarmSpare.FindOutbound(spareJson) : null;
            // The connect check reaches the primary through this inbound, never the spare.
            var verify = ColituWarmSpare.NewVerifyInbound();
            // And the spare alone, for the parallel connect and the spare health probe.
            var spareVerify = ColituWarmSpare.NewVerifyInbound();
            var merged = outbound == null ? null
                : singBox ? ColituWarmSpare.ApplySingbox(json, outbound, verify: verify, spareVerify: spareVerify)
                : ColituWarmSpare.ApplyXray(json, outbound, verify: verify, spareVerify: spareVerify);
            if (merged == null)
            {
                LogConnection($"Warm spare {plan.Protocol} could not be added to the {context.RunCoreType} config; none this time");
                return json;
            }
            var problems = singBox ? ColituWarmSpare.SingboxProblems(merged) : ColituWarmSpare.XrayProblems(merged);
            if (problems.Count > 0)
            {
                LogConnection($"Warm spare config failed its tag check ({string.Join("; ", problems.Take(3))}); none this time");
                return json;
            }
            _verifyInbound = verify;
            _spareVerifyInbound = spareVerify;
            foreach (var host in new[] { plan.Spare.Address, plan.Spare.Sni })
            {
                if (host.IsNotEmpty()) _serverHosts.Add(host);
            }
            LogConnection($"Warm spare: {plan.Protocol} on server {plan.ServerId} behind the primary ({context.RunCoreType}, probe every {(singBox ? ColituWarmSpare.SingboxProbeInterval : ColituWarmSpare.XrayProbeInterval).TotalSeconds:0} s)");
            return merged;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyWarmSpare", ex);
            return json;
        }
    }

    /// <summary>
    /// The primary is dead and the warm spare carries the traffic: no reconnect. The primary is marked
    /// for the next connect; the spare's server and transport become the remembered good ones (they lead it).
    /// </summary>
    private void OnSpareCarries()
    {
        var plan = _sparePlan;
        var serverId = ConnectedServer?.Id;
        var now = DateTimeOffset.UtcNow;
        if (plan == null)
        {
            return;
        }
        // The spare took over within the session: a recovery event without a reconnect (not a counted recovery).
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "recovery",
            NodeId = NodeIdOf(ConnectedServer),
            Protocol = _activeTransport,
            ToProtocol = plan.Protocol,
            Outcome = "ok",
            Reason = "timeout",
            Ms = _lastDetectMs ?? 0,
            DetectMs = _lastDetectMs ?? 0,
            Spare = true
        });
        var shortMark = _adaptive.MarkMidSessionStall(_networkKey, serverId, _activeTransport, now, provisional: true);
        LogConnection($"{serverId}/{_activeTransport} is dead, the warm spare {plan.ServerId}/{plan.Protocol} carries the traffic; it leads the next connect{(shortMark ? " (proven here: short penalty)" : "")}");
        NoteFlap("the warm spare took over");
        if (plan.ServerId is { Length: > 0 } spareServer)
        {
            _adaptive.RememberGoodServer(_networkKey, spareServer, now);
            _adaptive.RememberGoodTransport(_networkKey, spareServer, plan.Protocol, now);
        }
        SaveState();
    }

    /// <summary>
    /// Spare health probe while the primary is healthy (60 s for a UDP spare, 180 s for a TCP one);
    /// 2 misses while online: a replacement by the spare rules, swapped in when the tunnel is quiet.
    /// </summary>
    private async Task WatchSpareAsync(long now)
    {
        if (_pendingSpare != null)
        {
            await TrySwapSpareAsync(now);
            return;
        }
        var plan = _sparePlan;
        var spareVerify = _spareVerifyInbound;
        if (plan == null || spareVerify == null || _watch.PrimaryMisses > 0 || _watch.PrimaryDeclaredDead || _watch.SpareDeadUnreplaced
            || now - _lastSpareProbeAt < (long)ColituSpareHealth.Interval(plan.Protocol).TotalMilliseconds)
        {
            return;
        }
        _lastSpareProbeAt = now;
        var probe = await ProbeThroughLocalProxyAsync(spareVerify.Port, 1, roundTimeout: TimeSpan.FromSeconds(5), credentials: new NetworkCredential(spareVerify.User, spareVerify.Password));
        if (!CanWatch() || !ReferenceEquals(plan, _sparePlan))
        {
            return;
        }
        var online = probe.Success || await InternetReachableDirectAsync();
        LogConnection(probe.Success ? $"spare probe ok: {Describe(plan)} in {probe.LatencyMs} ms" : $"spare probe miss: {Describe(plan)} ({probe.Detail})");
        if (!_spareHealth.Probe(probe.Success, online))
        {
            return;
        }
        var replacement = await FindReplacementSpareAsync(plan);
        if (replacement == null)
        {
            _watch.SpareDeadUnreplaced = true;
            LogConnection($"spare replaced: nothing can replace {Describe(plan)} (dead); keeping it, 2 primary misses reconnect");
            return;
        }
        _pendingSpare = replacement;
        ResetSpareSwapDeferral();
        await TrySwapSpareAsync(now);
    }

    /// <summary>A dead spare's replacement: another ranked server first (not the dead spare's), then the primary's own server.</summary>
    private async Task<ColituSparePlan?> FindReplacementSpareAsync(ColituSparePlan dead)
    {
        var primary = await ConfigHandler.GetDefaultServer(_config);
        var primaryProtocol = _activeTransport;
        var serverId = ConnectedServer?.Id;
        if (primary == null || primaryProtocol == null)
        {
            return null;
        }
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SpareKey(dead.ServerId, dead.Protocol) };
        var config = new ColituVpnConfigResponse { ServerId = serverId, Server = ConnectedServer };
        if (IsAutoSelection)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var candidate in RankedServers().Where(item => item.Id is { Length: > 0 } id
                && !string.Equals(id, serverId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(id, dead.NextServerId, StringComparison.OrdinalIgnoreCase)
                && !_adaptive.IsPenalized(_networkKey, id, now)).Take(2))
            {
                if (await FetchSpareServerAsync(candidate, CancellationToken.None) is not { } fetched)
                {
                    continue;
                }
                _spareServer = fetched;
                if (PlanSpare(primaryProtocol, primary, _currentProfiles, config, ConnectedServer, excluded) is { NextServerId: not null } plan)
                {
                    return plan;
                }
            }
        }
        _spareServer = null;
        return PlanSpare(primaryProtocol, primary, _currentProfiles, config, ConnectedServer, excluded);
    }

    private void ResetSpareSwapDeferral()
    {
        _spareSwapDeferredSince = 0;
        _spareSwapDeferKey = null;
    }

    /// <summary>
    /// Swaps the pending spare in by reloading the core: at once when the tunnel carried under 10 KB in
    /// the last 10 s (or the traffic is unknown), after 2 minutes of deferral also under 32 KB
    /// (<see cref="ColituSpareHealth.SwapDeferral"/>). The log says why only when the reason changes.
    /// </summary>
    private async Task TrySwapSpareAsync(long now)
    {
        var next = _pendingSpare;
        if (next == null)
        {
            return;
        }
        var bytes = TrafficInWindow();
        var deferredFor = _spareSwapDeferredSince == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(now - _spareSwapDeferredSince);
        var decision = ColituSpareHealth.SwapDeferral(bytes < 0 ? null : bytes, deferredFor);
        if (!decision.Now)
        {
            if (_spareSwapDeferredSince == 0)
            {
                _spareSwapDeferredSince = now;
            }
            if (_spareSwapDeferKey != decision.Key)
            {
                _spareSwapDeferKey = decision.Key;
                LogConnection($"spare swap deferred: {decision.Reason}");
            }
            return;
        }
        if (decision.Key == "light")
        {
            LogConnection($"spare swap: {decision.Reason}");
        }
        ResetSpareSwapDeferral();
        var old = _sparePlan;
        _pendingSpare = null;
        if (next.NextServerId != null && _spareServer is { } spareServer)
        {
            await AllowSpareServerAsync(spareServer);
        }
        _sparePlan = next;
        _spareHealth.Reset();
        LogConnection($"spare replaced: {(old == null ? "none" : Describe(old))} → {Describe(next)} ({next.Reason}; the old one missed {ColituSpareHealth.MissesForDead} probes)");
        if (!await ReloadCoreForSpareAsync("spare replaced") && !_userDisconnected)
        {
            await OnTunnelLostAsync();
        }
    }
}
