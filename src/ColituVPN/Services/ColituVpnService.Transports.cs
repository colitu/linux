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
    /// <summary>
    /// Imports every transport offered by the panel for the selected location
    /// (primary first) and returns the matching v2rayN profiles in that order.
    /// </summary>
    private static readonly string[] ImportSchemes = ["vless://", "trojan://", "hysteria2://", "ss://"];

    /// <summary>True when every non-empty line of the config is one of the share-link schemes the app builds.</summary>
    internal static bool IsLinksOnly(string? rawConfig)
        => !string.IsNullOrWhiteSpace(rawConfig)
           && rawConfig.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)
               .All(line => ImportSchemes.Any(scheme => line.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)));

    private async Task<List<(ColituConfigCandidate Candidate, ProfileItem Profile)>> ImportConfigAsync(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        var candidates = config.Candidates;
        LogConnection($"Importing config for serverId={config.ServerId ?? server?.Id}, revision={config.Revision}, candidates={string.Join(",", candidates.Select(item => item.Protocol))}");
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(config.RawConfig))
        {
            throw new InvalidOperationException("Server config is not ready.");
        }

        // RawConfig is built locally from share links. Anything else must never reach v2rayN's
        // importer, whose fallbacks register unrecognised text as a full core config.
        if (!IsLinksOnly(config.RawConfig))
        {
            throw new InvalidOperationException("Server config could not be imported.");
        }
        var rawConfig = config.RawConfig;
        if (ChosenFingerprint() is { } fingerprint)
        {
            // FP-SPEC §4: the four TLS transports use the fingerprint learned for this network.
            rawConfig = ColituFingerprint.Apply(rawConfig, candidates, fingerprint);
            LogConnection($"uTLS fingerprint on this network: {fingerprint}");
        }
        var imported = await ConfigHandler.AddBatchServers(_config, rawConfig, ColituSubId, true);
        if (imported <= 0) throw new InvalidOperationException("Server config could not be imported.");

        var profiles = await AppManager.Instance.ProfileItems(ColituSubId) ?? [];
        var used = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<(ColituConfigCandidate Candidate, ProfileItem Profile)>();
        foreach (var candidate in candidates)
        {
            var type = candidate.Protocol switch
            {
                "hysteria2" => EConfigType.Hysteria2,
                "vless-reality" or "vless-xhttp" or "vless-ws" or "vless-reality-relay" => EConfigType.VLESS,
                "trojan" => EConfigType.Trojan,
                "shadowsocks" => EConfigType.Shadowsocks,
                _ => (EConfigType?)null
            };
            // Both VLESS transports import as VLESS profiles; the network tells them apart.
            var wantedNetwork = candidate.Protocol switch { "vless-xhttp" => "xhttp", "vless-ws" => "ws", _ => null };
            var profile = profiles.FirstOrDefault(item => type != null && item.ConfigType == type && !used.Contains(item.IndexId)
                && (type != EConfigType.VLESS
                    || (wantedNetwork == null
                        ? !string.Equals(item.Network, "xhttp", StringComparison.OrdinalIgnoreCase) && !string.Equals(item.Network, "ws", StringComparison.OrdinalIgnoreCase)
                        : string.Equals(item.Network, wantedNetwork, StringComparison.OrdinalIgnoreCase))));
            if (profile == null) continue;
            used.Add(profile.IndexId);
            ordered.Add((candidate, profile));
        }

        if (ordered.Count == 0)
        {
            throw new InvalidOperationException("Imported server was not found in v2rayN profiles.");
        }

        var serverId = config.ServerId ?? server?.Id;
        _serverOutageThisRound = false;
        _ipBlockedThisRound = false;
        _tlsGate?.Cancel();
        _tlsGate = null;
        _roundLatency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _roundTls = [];
        var lastGood = _adaptive.LastGoodTransport(_networkKey, serverId, DateTimeOffset.UtcNow);
        var offered = ordered.Select(item => item.Candidate.Protocol).ToList();
        bool Stalled(string protocol) => _adaptive.IsStalled(_networkKey, serverId, protocol, DateTimeOffset.UtcNow);
        _marksIgnored = ColituTransportOrder.MarksCoverAlmostAll(offered, Stalled);
        // Adaptive Connect 3.0: no memory of this network (no last good transport for this server),
        // so what worked for most devices here goes first, and the latency probe is skipped. Own
        // experience (a last good transport) and a round with ignored marks keep the usual order.
        if (ColituAdaptiveConnect3.HintedStartActive(_marksIgnored)
            && ColituNetworkHintsPolicy.HintedStart(ordered, item => item.Candidate.Protocol, HintedPreferredList(),
                protocol => Stalled(protocol) || HintedBlocked(protocol), lastGood,
                rest => rest.OrderBy(item => TransportRank(item.Candidate.Protocol, 0, Stalled(item.Candidate.Protocol),
                    hintedBlocked: HintedBlocked(item.Candidate.Protocol)))) is { } hinted)
        {
            LogConnection($"no memory of this network, starting with the hinted [{string.Join(", ", hinted.Select(item => item.Candidate.Protocol))}]");
            LogConnection($"Transport order: {string.Join(" > ", hinted.Select(item => item.Candidate.Protocol))} (hinted, no probe)");
            // No round probe here: the ip_blocked TLS probes run next to the first attempt and are only looked at
            // when it fails (a first attempt that works never waits for them).
            var tlsTargets = hinted.ToList();
            _tlsGate = new ColituTlsGate(cancel => ProbeRoundTlsAsync(tlsTargets, cancel));
            return PreferLmLead(hinted, serverId);
        }
        // TLS probes of up to two ports run next to the TCP probe (at most 3 s more): a network that resets the
        // TLS handshake to this address on two ports blocks the server, not a transport.
        var tlsProbe = ProbeRoundTlsAsync(ordered);
        var latency = await MeasureTransportLatencyAsync(ordered);
        _roundLatency = latency;
        var tls = await tlsProbe;
        _serverOutageThisRound = ColituTransportOrder.ServerOutage(latency) && await InternetReachableDirectAsync();
        if (_serverOutageThisRound)
        {
            LogConnection("No transport of this server answers outside the tunnel while the internet does: a server outage, failed transports of this round are not marked");
        }
        else
        {
            NoteRoundTls(tls);
        }
        if (_marksIgnored)
        {
            var proven = _adaptive.ProvenOnNetwork(_networkKey, DateTimeOffset.UtcNow);
            LogConnection($"stall marks cover (almost) every transport ({string.Join(", ", offered.Where(Stalled))}): a network problem, ignored for this round");
            ordered = ordered
                .OrderBy(item => ColituTransportOrder.IgnoredMarksTier(item.Candidate.Protocol,
                    protocol => string.Equals(lastGood, protocol, StringComparison.OrdinalIgnoreCase) || proven.Contains(protocol, StringComparer.OrdinalIgnoreCase),
                    Stalled, _failedThisConnect.Contains))
                .ThenBy(item => TransportRank(item.Candidate.Protocol, latency.GetValueOrDefault(LatencyKey(item), -1), false, false, HintedBlocked(item.Candidate.Protocol)))
                .ThenBy(item => latency.GetValueOrDefault(LatencyKey(item), int.MaxValue))
                .ToList();
        }
        else
        {
            ordered = ordered
                .OrderBy(item => TransportRank(item.Candidate.Protocol, latency.GetValueOrDefault(LatencyKey(item), -1), serverId, lastGood))
                .ThenBy(item => latency.GetValueOrDefault(LatencyKey(item), int.MaxValue))
                .ToList();
        }
        LogConnection($"Transport order: {string.Join(" > ", ordered.Select(item => $"{item.Candidate.Protocol}({LatencyText(latency, LatencyKey(item))})"))}");
        return PreferLmLead(ordered, serverId);
    }

    /// <summary>Adaptive Connect 4 chose this server with a protocol: it goes first here, the rest stays behind it as fallback.</summary>
    private List<(ColituConfigCandidate Candidate, ProfileItem Profile)> PreferLmLead(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> ordered, string? serverId)
    {
        // Transports that keep freezing right after the connect on this network go last; the stall
        // mark alone does not hold them back (a connect that passes the short check lifts it).
        var now = DateTimeOffset.UtcNow;
        var flapping = ordered.Where(item => _flaps.IsDemoted(_networkKey, serverId, item.Candidate.Protocol, now)).ToList();
        if (flapping.Count > 0 && flapping.Count < ordered.Count)
        {
            ordered = ordered.Except(flapping).Concat(flapping).ToList();
            LogConnection($"Dropped right after connecting here recently, tried last: {string.Join(", ", flapping.Select(item => item.Candidate.Protocol))}");
        }
        if (_lmLead is not { } lead || !string.Equals(lead.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
            || _adaptive.IsStalled(_networkKey, serverId, lead.Protocol, now)
            || _flaps.IsDemoted(_networkKey, serverId, lead.Protocol, now))
        {
            return ordered;
        }
        var first = ordered.Where(item => string.Equals(item.Candidate.Protocol, lead.Protocol, StringComparison.OrdinalIgnoreCase)).ToList();
        if (first.Count == 0 || ordered.IndexOf(first[0]) <= 0)
        {
            return ordered;
        }
        LogConnection($"Adaptive Connect 4 chose {lead.Protocol} on this server: it goes first");
        return first.Concat(ordered.Where(item => !first.Contains(item))).ToList();
    }

    /// <summary>The key of a transport's endpoint in the round's latency map (protocol and port).</summary>
    private static string LatencyKey((ColituConfigCandidate Candidate, ProfileItem Profile) item) =>
        ColituTransportOrder.EndpointKey(item.Candidate.Protocol, item.Profile.Port);

    private static string LatencyText(Dictionary<string, int> latency, string key)
    {
        if (!latency.TryGetValue(key, out var ms)) return "udp";
        return ms < 0 ? "unreachable" : $"{ms} ms";
    }

    /// <summary>
    /// TCP connect time to each TCP transport's endpoint, two attempts in parallel, best of two, keyed by
    /// endpoint (<see cref="ColituTransportOrder.EndpointKey"/>): two endpoints of one protocol keep two values.
    /// Hysteria2 is UDP and has no cheap handshake, so it is not measured. -1 = no answer.
    /// </summary>
    private async Task<Dictionary<string, int>> MeasureTransportLatencyAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles)
    {
        var tasks = profiles
            .Where(item => item.Profile.ConfigType != EConfigType.Hysteria2)
            .Select(async item =>
            {
                var attempts = await Task.WhenAll(TcpConnectMsAsync(item.Profile.Address, item.Profile.Port), TcpConnectMsAsync(item.Profile.Address, item.Profile.Port));
                var reachable = attempts.Where(ms => ms >= 0).ToList();
                return (item.Candidate.Protocol, item.Profile.Port, Ms: reachable.Count > 0 ? reachable.Min() : -1);
            })
            .ToList();
        var measured = await Task.WhenAll(tasks);
        var result = ColituTransportOrder.EndpointLatency(measured);
        foreach (var (protocol, _, ms) in measured)
        {
            ColituInsights.Instance.AddEvent(new ColituAcEvent
            {
                Kind = "probe",
                NodeId = _attemptNodeId,
                Protocol = protocol,
                Outcome = ms >= 0 ? "ok" : "fail",
                Ms = ms >= 0 ? ms : null
            });
        }
        return result;
    }

    /// <summary>
    /// TLS-PROBE-SPEC §2: TLS probes of up to two endpoints of distinct ports among the TLS TCP transports, outside
    /// the tunnel (bound to the physical interface, through the kill switch), in parallel. The whole run ends 5.5 s after
    /// the round start, next to the TCP probe's 2.5 s: at most 3 s more. Never throws; empty when nothing was probed.
    /// </summary>
    private async Task<List<(string Protocol, ColituTlsResult Result)>> ProbeRoundTlsAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, CancellationToken cancel = default)
    {
        try
        {
            var picked = ColituIpBlock.PickEndpoints(profiles.Where(item => item.Profile.ConfigType != EConfigType.Hysteria2),
                item => item.Candidate.Protocol, item => item.Profile.Port);
            if (picked.Count == 0)
            {
                return [];
            }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(ColituTlsProbe.ConnectTimeoutMs + ColituTlsProbe.HandshakeTimeoutMs);
            // Bound to the physical interface; an engaged kill switch lets exactly these address and port pairs through for 10 s.
            var results = await ColituTlsProbe.ProbeManyAsync(picked, item => item.Profile.Address, item => item.Profile.Port, item => item.Profile.Sni,
                ColituNetwork.ProbeInterfaceName(), requirePin: false, OpenTlsProbes(), budget.Token);
            return results.Where(item => item.Result != null).Select(item => (item.Item.Candidate.Protocol, item.Result!)).ToList();
        }
        catch (Exception ex)
        {
            LogConnection($"TLS probe failed ({ex.GetType().Name}); no ip_blocked check this round");
            return [];
        }
    }

    /// <summary>Applies the classifier to this round's TLS probes: ip_blocked skips the server (one probe event per port).</summary>
    private void NoteRoundTls(List<(string Protocol, ColituTlsResult Result)> tls)
    {
        _roundTls = tls.Select(item => item.Result).ToList();
        if (tls.Count == 0)
        {
            return;
        }
        var results = tls.Select(item => item.Result).ToList();
        var summary = string.Join(", ", tls.Select(item => $"{item.Protocol}:{item.Result.Port} {item.Result.Class} {item.Result.Ms} ms"));
        if (ColituIpBlock.IsBlocked(results))
        {
            _ipBlockedThisRound = true;
            LogConnection($"TLS probe: reset on two ports ({summary}): the network blocks this server's address (ip_blocked)");
            foreach (var (protocol, result) in tls)
            {
                // Dropped by the queue unless the panel set features.tls_probe_events.
                ColituInsights.Instance.AddEvent(ColituTlsProbe.Event(_attemptNodeId, protocol, result, measure: false));
            }
        }
        else if (ColituIpBlock.OneReset(results))
        {
            LogConnection($"TLS probe: one reset, not blocked ({summary})");
        }
    }

    private static async Task<int> TcpConnectMsAsync(string address, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await client.ConnectAsync(address, port, cts.Token);
            return (int)watch.ElapsedMilliseconds;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Fixed order of the transports by how well they survive lossy links and censorship (the shared
    /// Adaptive Connect vectors, engine/transport.go): Hysteria2 (QUIC) keeps working where TCP
    /// transports stall; Reality with the vision flow is the most robust TCP transport; Trojan and
    /// plain Shadowsocks are recognised by DPI the fastest, so they only follow. Measured latency
    /// only breaks ties.
    /// </summary>
    internal static int TransportPriority(string protocol) => protocol switch
    {
        "hysteria2" => 0,
        "vless-reality" => 1,
        "vless-xhttp" => 2,
        "trojan" => 3,
        "shadowsocks" => 4,
        "vless-reality-relay" => 5,
        "vless-ws" => 6,
        _ => 7
    };

    /// <summary>
    /// <see cref="TransportPriority"/>, with unreachable endpoints and transports that stalled
    /// recently (on this server, or on this network as a whole) moved to the back of the line for a
    /// while. The transport that last carried traffic on this server and network goes first while
    /// it is reachable.
    /// </summary>
    private int TransportRank(string protocol, int latencyMs, string? serverId, string? lastGood = null) =>
        TransportRank(protocol, latencyMs, _adaptive.IsStalled(_networkKey, serverId, protocol, DateTimeOffset.UtcNow),
            string.Equals(lastGood, protocol, StringComparison.OrdinalIgnoreCase), HintedBlocked(protocol));

    /// <param name="hintedBlocked">The network hints call it blocked on this network (and it has not
    /// worked here in the last 24 h): it goes behind every other transport.</param>
    internal static int TransportRank(string protocol, int latencyMs, bool stalledRecently, bool lastGood = false, bool hintedBlocked = false)
    {
        if (lastGood && !stalledRecently && (latencyMs >= 0 || protocol == "hysteria2"))
        {
            return -1;
        }
        var rank = TransportPriority(protocol);
        if (latencyMs < 0 && protocol != "hysteria2")
        {
            rank += 10;
        }
        if (stalledRecently)
        {
            rank += 20;
        }
        if (hintedBlocked)
        {
            rank += 40;
        }
        return rank;
    }

    /// <summary>
    /// Starts the core with each candidate transport until traffic flows through
    /// one of them, then reports the observations back to the panel. With a
    /// <paramref name="serverBudget"/> (automatic mode) no further transport is started once
    /// another one would not fit in it: the next server gets the time instead.
    /// </summary>
    /// <summary>
    /// The server does not know this device's new credentials yet (refused by the core, or the
    /// panel's credentials_pending): it is tried again every <see cref="CredentialRetryInterval"/>
    /// until it works or the settle window ends; the last failure is rethrown.
    /// </summary>
    private async Task RetryWhileCredentialsSettleAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, ColituVpnConfigResponse config, ColituVpnServer? server, CancellationToken token, TimeSpan? serverBudget, bool automatic)
    {
        var window = ColituCredentialSettle.Window(automatic);
        var settle = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            LogConnection($"New credentials not on the server yet ({(config.CredentialsPending ? "panel: pending" : "refused by the server")}); retry {attempt} in {CredentialRetryInterval.TotalSeconds:0} s");
            await StopCoreAsync();
            await Task.Delay(CredentialRetryInterval, token);
            _credentialsRefused = false;
            try
            {
                await StartFirstWorkingProfileAsync(profiles, config, server, token, serverBudget);
                return;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ColituSpareServerWins)
                && ColituCredentialSettle.ShouldRetry(settle.Elapsed, window))
            {
            }
        }
    }

    /// <summary>The fingerprint the TLS transports use on this network (FP-SPEC §4); null on an old panel (no policy).</summary>
    private string? ChosenFingerprint()
    {
        if (_session.FingerprintPolicy is not { } policy)
        {
            return null;
        }
        _fpDeviceId ??= ColituAuthService.Instance.DeviceId;
        return ColituFingerprint.Name(_fpMemory.Choose(policy, _fpDeviceId, _networkKey, DateTimeOffset.UtcNow));
    }

    /// <summary>This round's TLS probe class for <paramref name="port"/>: the same port's result, else a failed one, else ok; null without probes.</summary>
    private string? RoundTlsClass(int port)
    {
        var tls = _roundTls;
        if (tls.Count == 0)
        {
            return null;
        }
        return tls.FirstOrDefault(item => item.Port == port)?.Class
            ?? tls.FirstOrDefault(item => item.Class != ColituTlsClass.Ok)?.Class
            ?? ColituTlsClass.Ok;
    }

    /// <summary>
    /// FP-SPEC §5: a TLS transport carried nothing although its port answers (and the TLS probe, when it ran, said ok):
    /// its fingerprint is marked failed on this network and, within the budget of 2 per connect, the same profile with the
    /// next choice is returned to be tried right after. Null: no fingerprint-type failure, no policy, or nothing new to try.
    /// </summary>
    private async Task<(ColituConfigCandidate Candidate, ProfileItem Profile)?> FingerprintRetryAsync(ColituConfigCandidate candidate, ProfileItem profile, long ms)
    {
        var current = ColituFingerprint.Name(profile.Fingerprint);
        if (_session.FingerprintPolicy is not { } policy || current == null || !ColituFingerprint.TakesFingerprint(candidate.Protocol))
        {
            return null;
        }
        var tcpOk = _roundLatency.TryGetValue(LatencyKey((candidate, profile)), out var latency)
            ? latency >= 0
            : await TcpConnectMsAsync(profile.Address, profile.Port) >= 0;
        var probe = RoundTlsClass(profile.Port);
        if (!ColituFingerprint.IsFingerprintFailure(candidate.Protocol, tcpOk, probe))
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        _fpMemory.MarkFailed(_networkKey, current, now);
        SaveState();
        if (!ColituFingerprint.ShouldRetry(candidate.Protocol, tcpOk, probe, _fpRetriesThisConnect))
        {
            LogConnection($"uTLS fingerprint {current} failed on {candidate.Protocol} here; no fingerprint retry left in this connect");
            return null;
        }
        _fpDeviceId ??= ColituAuthService.Instance.DeviceId;
        var next = _fpMemory.Choose(policy, _fpDeviceId, _networkKey, now);
        if (next.Length == 0 || next == current)
        {
            return null;
        }
        profile.Fingerprint = next;
        if (await ConfigHandler.AddServerCommon(_config, profile) != 0)
        {
            return null;
        }
        _fpRetriesThisConnect++;
        // A retry is a connect event of its own (FP-SPEC §6): the failed fingerprint is reported here.
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "connect",
            NodeId = _attemptNodeId,
            Protocol = candidate.Protocol,
            Outcome = "fail",
            Reason = "tls",
            Ms = ColituAcSpec.ClampMs(ms),
            FirstTry = false,
            Mode = _attemptAutomatic ? "auto" : "manual",
            Engine = _attemptAutomatic ? _attemptEngine : null,
            Fingerprint = current
        });
        var probeNote = probe == null ? "" : ", TLS probe ok";
        LogConnection($"uTLS fingerprint {current} carried nothing on {candidate.Protocol} (port answers{probeNote}): retrying it with {next}");
        return (candidate, profile);
    }

    /// <summary>
    /// ip_blocked (TLS-PROBE-SPEC §2): the network resets TLS to this address on two ports. No transport of it
    /// (Hysteria2 and Shadowsocks included) is tried and none is marked; the server is penalized for 30 minutes and
    /// fails at once: the automatic connect notes it once in the whitelist ledger and moves on, a picked one fails here.
    /// </summary>
    private void ThrowIpBlocked(ColituVpnConfigResponse config, ColituVpnServer? server, int skipped)
    {
        var blockedServer = config.ServerId ?? server?.Id;
        _adaptive.Penalize(_networkKey, blockedServer, DateTimeOffset.UtcNow);
        SaveState();
        LogConnection($"Server {blockedServer}: the network resets TLS to its address (ip_blocked); {skipped} transport(s) skipped, none is marked");
        throw new ColituConnectException(Loc.I["err.ipBlocked"]);
    }

    private async Task StartFirstWorkingProfileAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, ColituVpnConfigResponse config, ColituVpnServer? server, CancellationToken token, TimeSpan? serverBudget = null)
    {
        if (_ipBlockedThisRound)
        {
            ThrowIpBlocked(config, server, profiles.Count);
        }
        if (_serverOutageThisRound)
        {
            if (ColituTransportOrder.NothingCanConnect(profiles, LatencyKey, _roundLatency))
            {
                // No UDP transport to fall back on and no TCP port answered: each one would cost 6-8 s.
                var outageServer = config.ServerId ?? server?.Id;
                _adaptive.Penalize(_networkKey, outageServer, DateTimeOffset.UtcNow);
                SaveState();
                LogConnection($"Server outage and no transport left to try; server {outageServer} penalized for 30 minutes");
                throw new ColituConnectException(Loc.I["err.unreachable"]);
            }
            var reachable = ColituTransportOrder.WithoutSilent(profiles, LatencyKey, _roundLatency);
            if (reachable.Count < profiles.Count)
            {
                LogConnection($"Server outage: transports whose port does not answer are skipped this round ({string.Join(", ", profiles.Except(reachable).Select(item => item.Candidate.Protocol))})");
                profiles = reachable;
            }
        }
        var observations = new List<ColituProtocolObservation>();
        var watch = Stopwatch.StartNew();
        // Spares that failed together with their primary in this connect ("server|transport"): not reused.
        var excludedSpares = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var swappedFirstRound = false;
        try
        {
            for (var index = 0; index < profiles.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var (candidate, profile) = profiles[index];
                if (index > 0 && serverBudget is { } budget && watch.Elapsed + TransportBudget > budget)
                {
                    LogConnection($"Server time budget spent ({watch.ElapsedMilliseconds} ms of {budget.TotalSeconds:0} s); {profiles.Count - index} transport(s) not tried");
                    throw new ColituConnectException(Loc.I["err.unreachable"]);
                }
                var isLast = index == profiles.Count - 1;
                foreach (var host in new[] { profile.Address, profile.Sni })
                {
                    if (host.IsNotEmpty()) _serverHosts.Add(host);
                }
                if (await ConfigHandler.SetDefaultServerIndex(_config, profile.IndexId) != 0)
                {
                    throw new InvalidOperationException("Imported server could not be selected as default.");
                }
                _attemptProtocol = candidate.Protocol;
                _attemptFingerprint = ColituFingerprint.TakesFingerprint(candidate.Protocol) ? ColituFingerprint.Name(profile.Fingerprint) : null;
                LogConnection($"Trying transport {candidate.Protocol}: index={profile.IndexId}, address={ColituLogPrivacy.ForLog(profile.Address)}:{profile.Port}");

                try
                {
                    _lastCoreMessage = null;
                    _sparePlan = PlanSpare(candidate.Protocol, profile, profiles, config, server, excludedSpares);
                    await ReloadCoreAsync(token);
                    // Hysteria2's first QUIC handshake right after the TUN adapter appears sometimes
                    // needs longer than one round; it gets a second one unless the server refused us.
                    // Speed budget: start plus check stay within about 8 s per pair (2 x 4 s, or 6 s).
                    var rounds = isLast || candidate.Protocol == "hysteria2" ? 2 : 1;
                    var roundTimeout = TimeSpan.FromSeconds(rounds == 2 ? 4 : 6);
                    var pairWatch = Stopwatch.StartNew();
                    var plan = _sparePlan;
                    var spareVerify = plan != null ? _spareVerifyInbound : null;
                    // Parallel connect: the primary alone (colitu-verify) and the spare alone
                    // (colitu-verify-spare) at the same time, in one core start.
                    var primaryTask = VerifyConnectionActiveAsync(server, rounds, token, roundTimeout, primaryOnly: true);
                    var spareTask = spareVerify == null ? null
                        : ProbeThroughLocalProxyAsync(spareVerify.Port, rounds, token, roundTimeout: roundTimeout, credentials: new NetworkCredential(spareVerify.User, spareVerify.Password));
                    var probe = await primaryTask;
                    // A primary that passed wins the round: the spare's answer is not waited for (an
                    // unreachable spare held every such connect for its whole round timeout, ~6 s).
                    var spareProbe = spareTask == null ? null
                        : probe.Success ? (spareTask.IsCompletedSuccessfully ? spareTask.Result : null)
                        : await spareTask;
                    var graceOk = false;
                    if (!probe.Success && spareProbe is { Success: true } && _verifyInbound is { } verify)
                    {
                        // Only the spare answered: the primary still gets 1.5 s.
                        graceOk = (await ProbeThroughLocalProxyAsync(verify.Port, 1, token, roundTimeout: ColituParallelConnect.PrimaryGrace,
                            credentials: new NetworkCredential(verify.User, verify.Password))).Success;
                    }
                    var outcome = ColituParallelConnect.Decide(probe.Success, spareProbe?.Success, graceOk);
                    if (plan != null && spareProbe != null)
                    {
                        var winner = outcome switch
                        {
                            ColituParallelOutcome.PrimaryWins => candidate.Protocol,
                            ColituParallelOutcome.SwapRoles => Describe(plan),
                            _ => "none"
                        };
                        LogConnection($"parallel round: {candidate.Protocol} vs {Describe(plan)} → winner {winner} in {pairWatch.ElapsedMilliseconds} ms");
                    }
                    observations.Add(new ColituProtocolObservation { Protocol = candidate.Protocol, Reachable = probe.Success || graceOk, LatencyMs = probe.LatencyMs });
                    if (plan != null && spareProbe != null && plan.NextServerId == null && plan.Protocol != candidate.Protocol)
                    {
                        // The spare ran on this node too: report it, or a transport that mostly runs as
                        // the spare (XHTTP) only ever shows up when it failed as a primary.
                        observations.Add(new ColituProtocolObservation { Protocol = plan.Protocol, Reachable = spareProbe.Success, LatencyMs = spareProbe.LatencyMs });
                    }
                    if (_tlsGate is { } gate && (outcome == ColituParallelOutcome.PrimaryWins || spareProbe is not { Success: true }))
                    {
                        // Hinted start: the first attempt ended. Carried traffic → the TLS probes are cancelled, never
                        // waited for. Failed → their result (≤ 3 s more): ip_blocked skips the server before any mark.
                        _tlsGate = null;
                        if (await gate.AfterAttemptAsync(outcome == ColituParallelOutcome.PrimaryWins) is { } tls)
                        {
                            NoteRoundTls(tls);
                            if (_ipBlockedThisRound)
                            {
                                ThrowIpBlocked(config, server, profiles.Count - index);
                            }
                        }
                    }
                    if (outcome == ColituParallelOutcome.PrimaryWins)
                    {
                        // The spare of the first round, promoted after a swap, is still the first try.
                        if (index > 0 && !(index == 1 && swappedFirstRound))
                        {
                            _connectFallback = true;
                        }
                        _activeTransport = candidate.Protocol;
                        _activeFingerprint = (candidate.Protocol, _attemptFingerprint);
                        if (_attemptFingerprint != null && _session.FingerprintPolicy != null)
                        {
                            // FP-SPEC §5: a success records ok for this fingerprint on this network.
                            _fpMemory.MarkOk(_networkKey, _attemptFingerprint, DateTimeOffset.UtcNow);
                            SaveState();
                        }
                        return;
                    }
                    // Without internet every transport fails: say so instead of blaming (and marking)
                    // each one in turn. Checked directly, outside the tunnel.
                    if (!_credentialsRefused && spareProbe is not { Success: true } && !await InternetReachableDirectAsync())
                    {
                        observations.Clear();
                        LogConnection("No internet outside the tunnel either; not trying the other transports");
                        throw new ColituConnectException(Loc.I["warn.noInternet"], offline: true);
                    }
                    // A transport that carried nothing goes last on the next attempts too (UDP blocked on
                    // this network): 10 minutes, 6 h once another transport carries traffic here. Refused
                    // credentials are a server still applying new ones, not a property of the transport.
                    if (!_credentialsRefused)
                    {
                        if (!_serverOutageThisRound)
                        {
                            _adaptive.MarkStalled(_networkKey, config.ServerId ?? server?.Id, candidate.Protocol, DateTimeOffset.UtcNow, provisional: true);
                            RecordLmOutcome(config.ServerId ?? server?.Id, candidate.Protocol, ok: false, "no_traffic");
                        }
                        _failedThisConnect.Add(candidate.Protocol);
                    }
                    if (outcome != ColituParallelOutcome.SwapRoles && !_credentialsRefused && !_serverOutageThisRound
                        && await FingerprintRetryAsync(candidate, profile, pairWatch.ElapsedMilliseconds) is { } retry)
                    {
                        // FP-SPEC §5: the same transport on the same server once more, with the next fingerprint.
                        profiles = new List<(ColituConfigCandidate Candidate, ProfileItem Profile)>(profiles);
                        profiles.Insert(index + 1, retry);
                        isLast = false;
                    }
                    if (outcome == ColituParallelOutcome.SwapRoles && plan != null)
                    {
                        swappedFirstRound = swappedFirstRound || index == 0;
                        if (plan.NextServerId != null && _spareServer is { } spareServer)
                        {
                            // The spare's server and transport take the lead (one quick reload, new spare).
                            throw new ColituSpareServerWins(spareServer, plan.Protocol);
                        }
                        // Same server: the spare's transport is the next primary; a new spare is picked
                        // (neither the failed transport, now marked, nor the new primary).
                        var next = profiles.FindIndex(index + 1, item => item.Candidate.Protocol == plan.Protocol);
                        if (next > index + 1)
                        {
                            var promoted = profiles[next];
                            profiles.RemoveAt(next);
                            profiles.Insert(index + 1, promoted);
                        }
                        isLast = index == profiles.Count - 1;
                    }
                    else if (outcome == ColituParallelOutcome.BothFailed && plan != null)
                    {
                        excludedSpares.Add(SpareKey(plan.ServerId, plan.Protocol));
                    }
                    if (isLast)
                    {
                        if (_serverOutageThisRound)
                        {
                            // No port answered and nothing carried traffic: the server is out on this
                            // network. Without this a picked server (and AC4) started on it again at once.
                            _adaptive.Penalize(_networkKey, config.ServerId ?? server?.Id, DateTimeOffset.UtcNow);
                            SaveState();
                        }
                        // No transport carried traffic: report it instead of claiming a connection.
                        throw new ColituConnectException(Loc.I["err.unreachable"]);
                    }
                }
                catch (Exception ex) when (!isLast && ex is not (OperationCanceledException or ColituConnectException { Offline: true } or ColituSpareServerWins))
                {
                    observations.Add(new ColituProtocolObservation { Protocol = candidate.Protocol, Reachable = false });
                    LogConnection($"Transport {candidate.Protocol} failed: {ex.Message}");
                }

                await StopCoreAsync();
            }
        }
        finally
        {
            // Leaving the server (any way): TLS probes still running are not needed any more.
            _tlsGate?.Cancel();
            _tlsGate = null;
            // Observations are per node; a route's id is not one.
            if (config.Server?.IsMultihop != true && server?.IsMultihop != true)
            {
                _ = _api.ReportProtocolObservationsAsync(config.ServerId ?? server?.Id, observations, CurrentNetworkToken());
            }
        }
    }
}
