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
    /// <summary>The AC4 order, or null when the AC 3 rules apply (no model yet, unknown version).</summary>
    private List<ColituVpnServer>? DecideAc4(string network, DateTimeOffset now, bool forConnect)
    {
        var servers = AutoCandidates();
        // Connected and not measurable pinned: the tunnel ping (display value) stands in, marked "tunnel".
        var tunnelLatency = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? Latency(ColituVpnServer server)
        {
            if (server.Id == null)
            {
                return null;
            }
            if (_pings.TryGetValue(server.Id, out var sample) && sample.EffectiveMs(network, now) is { } ms)
            {
                return ms;
            }
            if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting && _reachability.TunnelPing(server.Id, now) is { } tunnelMs)
            {
                tunnelLatency.Add(server.Id);
                return tunnelMs;
            }
            return null;
        }
        var pairs = ColituLmPlanner.Candidates(servers, Latency, HintedServers(), (id, protocol) => _lmHistory.Outcomes(network, id, protocol, now),
            _whitelistMode, _session.ClientCountry);
        var input = new ColituLmInput
        {
            Model = ColituLmPlanner.ModelFor(_lmModel.Model, _session.ClientCountry),
            ModelAgeH = _lmModel.AgeH(now),
            EngineEnabled = true,
            Country = _session.ClientCountry ?? "",
            NetworkType = InsightNetworkType,
            WhitelistMode = _whitelistMode,
            Seed = _lmSeed,
            Candidates = pairs.Select(pair => pair.Candidate).ToList()
        };
        var decision = ColituLm.Decide(input);
        if (decision.Engine != ColituLm.EngineAc4)
        {
            // No model yet: AC 3 rules, except that whitelist mode keeps to the whitelist servers.
            var whitelist = _whitelistMode ? ColituLmPlanner.WhitelistOrder(servers, Latency, _session.ClientCountry) : [];
            if (forConnect)
            {
                _lmLead = null;
                _lastOrderEngine = ColituLm.EngineAc3;
                JournalDecision(input, decision, pairs, null, whitelist.Count > 0 ? "ac3_whitelist" : _lmModel.Model == null ? "ac3_no_model" : input.Model == null ? "ac3_model_country" : "ac3_model_version", tunnelLatency);
            }
            return whitelist.Count > 0 ? whitelist : null;
        }
        var (order, lead) = ColituLmPlanner.Order(decision, pairs);
        // A server that just carried nothing on this network (penalized for 30 minutes) goes last:
        // the model alone put the same dead server first on every reconnect and auto-connect.
        var demoted = ColituTransportOrder.PenalizedLast(order, item => item.Id != null && _adaptive.IsPenalized(network, item.Id, now));
        if (!ReferenceEquals(demoted, order))
        {
            if (forConnect)
            {
                LogConnection($"Adaptive Connect 4: penalized server(s) moved last ({string.Join(", ", order.Where(item => item.Id != null && _adaptive.IsPenalized(network, item.Id, now)).Select(item => item.Id))})");
            }
            if (lead != null && !string.Equals(demoted.FirstOrDefault()?.Id, order.FirstOrDefault()?.Id, StringComparison.OrdinalIgnoreCase))
            {
                lead = null;
            }
            order = demoted;
        }
        if (forConnect)
        {
            _lastOrderEngine = ColituLm.EngineAc4;
            _lmLead = order.FirstOrDefault()?.Id is { } first && lead != null ? (first, lead) : null;
            var reason = decision.Choice == null ? "no_eligible" : decision.Explored ? "explore" : _whitelistMode && !decision.WhitelistNone ? "whitelist" : "score";
            JournalDecision(input, decision, pairs, decision.Choice, reason, tunnelLatency);
            if (decision.Stale)
            {
                _ = RefreshAcModelIfDueAsync();
            }
        }
        return order;
    }

    private void JournalDecision(ColituLmInput input, ColituLmDecision decision, IReadOnlyList<(ColituLmCandidate Candidate, ColituVpnServer Server)> pairs, int? choice, string reason,
        IReadOnlySet<string>? tunnelLatency = null)
    {
        ColituEngineJournal.Instance.Add(ColituEngineJournal.Decision, new
        {
            engine = decision.Engine,
            reason,
            model_version = input.Model?.Version,
            model_generated_at = input.Model?.GeneratedAt,
            model_city = input.Model?.City,
            model_age_h = Math.Round(input.ModelAgeH, 2),
            stale = decision.Stale,
            explored = decision.Explored,
            whitelist_mode = input.WhitelistMode,
            whitelist_none = decision.WhitelistNone,
            flags = new { ac_engine_4 = AcEngine4Enabled, adaptive_connect_3 = _session.AdaptiveConnect3Remote },
            country = input.Country,
            network_type = input.NetworkType,
            seed = input.Seed,
            candidates = pairs.Select((pair, index) => new
            {
                node_id = pair.Candidate.NodeId,
                protocol = pair.Candidate.Protocol,
                entry = pair.Candidate.EntryCountry,
                exit = pair.Candidate.ExitCountry,
                latency_ms = pair.Candidate.LatencyMs,
                latency_source = tunnelLatency?.Contains(pair.Candidate.NodeId) == true ? "tunnel" : null,
                history = pair.Candidate.History?.Count ?? 0,
                scope = input.Model?.ScopeOf(input.Country, pair.Candidate.NodeId),
                scored = decision.Candidates is { } scored && index < scored.Count ? scored[index] : null
            }).ToList(),
            ranking = decision.Ranking,
            choice = choice is { } chosen && chosen < pairs.Count ? new { node_id = pairs[chosen].Candidate.NodeId, protocol = pairs[chosen].Candidate.Protocol } : null
        });
    }

    /// <summary>
    /// The <c>engine</c> section of the support report: the journal, the servers the list hides now,
    /// the model version and the switches (masked and size-limited by <see cref="ColituDiagnosticsEngine"/>).
    /// </summary>
    public System.Text.Json.Nodes.JsonObject? EngineDiagnostics()
    {
        var now = DateTimeOffset.UtcNow;
        var hidden = HiddenServerIds(_lastServers.Select(server => server.Id));
        var hiddenNow = _lastServers
            .Where(server => server.Id != null && hidden.Contains(server.Id))
            .Select(server => (object)new
            {
                kind = "hidden_now",
                node_id = server.Id,
                name = server.Name,
                country = server.CountryCode,
                multihop = server.IsMultihop,
                reason = "unreachable_vpn_off"
            })
            .ToList();
        var model = _lmModel.Model;
        var flags = new Dictionary<string, object?>
        {
            ["ac_engine_4"] = AcEngine4Enabled,
            ["adaptive_connect_3"] = _session.AdaptiveConnect3Remote,
            ["whitelist_mode"] = _whitelistMode,
            ["engine"] = AcEngine4Enabled && model?.Version == ColituLm.FormatVersion ? ColituLm.EngineAc4 : ColituLm.EngineAc3,
            ["model_country"] = model?.Country,
            ["model_city"] = model?.City,
            ["prior_scope_city"] = model?.ScopeCounts(model.Country).City,
            ["prior_scope_country"] = model?.ScopeCounts(model.Country).Country,
            ["model_age_h"] = model == null ? null : Math.Round(_lmModel.AgeH(now), 2),
            ["model_stale"] = model != null && _lmModel.AgeH(now) > ColituLm.StaleAfterH,
            ["explore"] = model?.Explore,
            ["halflife_h"] = model?.HalflifeH,
            ["network_type"] = ColituAcSpec.NetworkType(_linkKind),
            ["network_country"] = _session.ClientCountry,
            ["history_records"] = _lmHistory.Count,
            ["servers"] = _lastServers.Count,
            ["whitelist_servers"] = _lastServers.Count(server => server.WhitelistOk),
            ["status"] = Status.ToString()
        };
        var version = model == null ? null
            : $"{model.Version}{(model.GeneratedAt is { Length: > 0 } at ? $" {at}" : "")}{(model.City is { Length: > 0 } city ? $" {model.Country}/{city}" : "")}";
        return ColituDiagnosticsEngine.Build(ColituEngineJournal.Instance.Snapshot(), hiddenNow, version, flags, KnownServerHosts());
    }

    /// <summary>One outcome of this device with a server and protocol on the current network (AC4 history + journal).</summary>
    private void RecordLmOutcome(string? serverId, string? protocol, bool ok, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(protocol) || ColituAcSpec.NodeId(serverId) == null)
        {
            return;
        }
        _lmHistory.Record(_networkKey, serverId, protocol, ok, DateTimeOffset.UtcNow);
        ColituEngineJournal.Instance.Add(ColituEngineJournal.Outcome, new { node_id = serverId, protocol, outcome = ok ? "ok" : "fail", reason });
    }

    /// <summary>No core runs, so a request leaves from this device's own network (the status alone cannot tell: Error and early Connecting have no tunnel either).</summary>
    private static bool TunnelOff => !CoreManager.Instance.IsCoreRunning;

    /// <summary>Fetches the AC4 model when it is due (none, older than 6 h, another country); never throws.</summary>
    private async Task RefreshAcModelIfDueAsync()
    {
        // With the VPN off the panel takes the country from the request; through the tunnel from the
        // token, and without one it would only see the exit: the last model stays.
        var vpnOff = TunnelOff;
        var networkToken = vpnOff ? null : CurrentNetworkToken();
        if (!AcEngine4Enabled || (!vpnOff && networkToken == null) || !_lmModel.TakeFetchSlot(DateTimeOffset.UtcNow, _session.ClientCountry))
        {
            return;
        }
        try
        {
            var model = await _api.GetAcModelAsync(networkToken);
            if (model != null)
            {
                _lmModel.Set(model, DateTimeOffset.UtcNow);
                LogConnection($"Adaptive Connect 4 model fetched: version {model.Version}, country {(model.Country is { Length: > 0 } c ? c : "-")}{(model.City is { Length: > 0 } city ? $", city {city}" : "")}, generated {model.GeneratedAt}");
            }
        }
        catch (Exception ex)
        {
            LogConnection($"Adaptive Connect 4 model fetch failed ({ex.GetType().Name}); {(_lmModel.Model != null ? "the stale model stays" : "AC 3 rules until it comes")}");
        }
    }

    /// <summary>
    /// A connect failed: three failed servers in two countries (T1, if the check did not run inside the
    /// connect), else the second failed connect in a row, start a whitelist check (AC4, VPN off by then).
    /// </summary>
    private void NoteConnectFailure()
    {
        var inRow = Interlocked.Increment(ref _connectFailuresInRow);
        if (!AcEngine4Enabled)
        {
            return;
        }
        if (WhitelistServersDue())
        {
            _ = Task.Run(() => CheckWhitelistAsync("servers failed in a connect", afterFailures: true, trigger: "servers"));
        }
        else if (inRow >= 2)
        {
            _ = Task.Run(() => CheckWhitelistAsync("two connection failures in a row", afterFailures: true));
        }
    }

    /// <summary>T1 holds on this network (AC4, not in whitelist mode yet) and the 60 s debounce lets a check run now (slot taken).</summary>
    private bool WhitelistServersDue()
    {
        var network = CurrentNetworkKey();
        return AcEngine4Enabled && !_whitelistMode && _whitelistLedger.ServersDue(network) && _whitelistLedger.TryTakeCheck(network, DateTimeOffset.UtcNow);
    }

    /// <summary>A server carried nothing in a connect: into the whitelist ledger when the failure blames the server or the network.</summary>
    private void NoteWhitelistServerFailure(Exception ex, string? serverId, ColituVpnServer? server)
    {
        var network = CurrentNetworkKey();
        var kind = ColituWhitelistLedger.Classify(ex, _credentialsRefused,
            networkChanged: !string.Equals(network, _networkKey, StringComparison.Ordinal), hasNetwork: ColituNetwork.HasDefaultRoute());
        var country = server != null ? ColituLmPlanner.Countries(server).Entry : "";
        // A network that changed during the attempt starts its own (empty) ledger.
        if (_whitelistLedger.Note(network, serverId, country, kind))
        {
            LogConnection($"Whitelist ledger: server {serverId} ({(country.Length > 0 ? country : "-")}) failed, {_whitelistLedger.Count} on this network");
        }
    }

    /// <summary>
    /// One whitelist check (≤ 4 s, TCP 443 to the foreign and domestic sets, outside the tunnel). On
    /// entering whitelist mode: a notice, the ac-event, a re-check every 5 minutes and, after failed
    /// connects in automatic mode, a connect to the best whitelist server. Without any flagged server
    /// only the notice and the log. It ends when the foreign set works again. Never throws.
    /// <paramref name="trigger"/>: "servers" (T1) or "pings" (T2), already debounced by the ledger.
    /// <paramref name="inConnect"/>: run by the automatic connect itself (T1); it switches to the whitelist
    /// servers on its own, so no second connect starts here. Returns true when whitelist mode was entered
    /// and at least one whitelist server is there.
    /// </summary>
    private async Task<bool> CheckWhitelistAsync(string reason, bool afterFailures, string? trigger = null, bool inConnect = false)
    {
        if (!AcEngine4Enabled || (Status == ColituVpnStatus.Connecting && !inConnect) || Interlocked.Exchange(ref _whitelistChecking, 1) == 1)
        {
            return false;
        }
        try
        {
            var nowTicks = Environment.TickCount64;
            // Outside the 5-minute re-check, at most one check a minute (ping rounds can be frequent).
            if (!afterFailures && trigger == null && reason != "re-check" && nowTicks - Interlocked.Read(ref _whitelistCheckedAt) < 60_000)
            {
                return false;
            }
            Interlocked.Exchange(ref _whitelistCheckedAt, nowTicks);
            var domestic = ColituWhitelist.DomesticSet(_session.WhitelistProbe, _session.ClientCountry);
            if (domestic.Count == 0)
            {
                LogConnection($"Whitelist check skipped ({reason}): no domestic hosts for country {(_session.ClientCountry ?? "-")}");
                return false;
            }
            var foreign = ColituWhitelist.ForeignSet(_lastServers, server => DisplayPing(server.Id));
            var vpnUp = Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting;
            // Kill switch engaged (between servers of a connect, or fail-closed after one): its drop policy
            // would stop the probes; the resolved addresses get a 10 s, uid-scoped exception first.
            Func<IReadOnlyList<IPAddress>, Task>? openProbes = _killSwitch.IsEngaged ? addresses => _killSwitch.AllowWhitelistProbesAsync(addresses) : null;
            var check = await ColituWhitelist.CheckAsync(foreign, domestic, ColituNetwork.ProbeInterfaceName(), requirePin: vpnUp, beforeProbe: openProbes);
            if (check == null)
            {
                LogConnection($"Whitelist check skipped ({reason}): the probes cannot be kept outside the tunnel");
                return false;
            }
            var was = _whitelistMode;
            var next = ColituWhitelist.NextState(was, check);
            LogConnection($"Whitelist check ({reason}{(trigger != null ? $", trigger {trigger}" : "")}): foreign {check.ForeignOk}/{check.ForeignTotal}, domestic {check.DomesticOk}/{check.DomesticTotal}, {check.Ms} ms -> {(next ? "whitelist mode" : "normal")}");
            ColituEngineJournal.Instance.Add(ColituEngineJournal.Whitelist, new
            {
                reason,
                trigger,
                foreign_ok = check.ForeignOk,
                foreign_total = check.ForeignTotal,
                domestic_ok = check.DomesticOk,
                domestic_total = check.DomesticTotal,
                ms = check.Ms,
                was,
                state = next ? "on" : "off",
                flag = check.Flag(next)
            });
            // Entering whitelist mode clears the ledger; "normal" needs one more failed server for T1.
            _whitelistLedger.CheckDone(CurrentNetworkKey(), next);
            if (next == was)
            {
                return false;
            }
            _whitelistMode = next;
            ColituInsights.Instance.AddEvent(new ColituAcEvent
            {
                Kind = "whitelist",
                State = next ? "on" : "off",
                ForeignOk = check.ForeignOk,
                ForeignTotal = check.ForeignTotal,
                DomesticOk = check.DomesticOk,
                DomesticTotal = check.DomesticTotal,
                Ms = check.Ms
            });
            if (!next)
            {
                _whitelistTimer?.Dispose();
                _whitelistTimer = null;
                LogConnection("Whitelist mode ended: the foreign hosts answer again");
                StatusChanged?.Invoke(Status);
                return false;
            }
            _whitelistTimer?.Dispose();
            _whitelistTimer = new System.Threading.Timer(_ => _ = CheckWhitelistAsync("re-check", afterFailures: false), null, ColituWhitelist.RecheckEvery, ColituWhitelist.RecheckEvery);
            var flagged = _lastServers.Count(server => server.WhitelistOk && server.Available
                && (!server.IsMultihop || ColituLmPlanner.WhitelistRoute(server, _session.ClientCountry)));
            if (flagged == 0)
            {
                LogConnection("Whitelist mode: no server is flagged whitelist_ok; notice only");
                Notice?.Invoke("notice.whitelistNone");
                return false;
            }
            LogConnection($"Whitelist mode: automatic mode uses the {flagged} whitelist server(s), bridges first");
            Notice?.Invoke("notice.whitelistOn");
            if (inConnect)
            {
                // The running automatic connect goes on with the whitelist servers itself (same user action).
                return true;
            }
            if (afterFailures && IsAutoSelection && !_userDisconnected && Status is ColituVpnStatus.Error or ColituVpnStatus.Disconnected)
            {
                try
                {
                    await ConnectAsync(null);
                }
                catch (Exception ex)
                {
                    LogConnection($"Whitelist mode: connecting to a whitelist server failed ({ex.GetType().Name})");
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Whitelist check failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _whitelistChecking, 0);
        }
    }


    /// <summary>Servers the panel hints as blocked in this country, for the network the hints came on.</summary>
    private IReadOnlyCollection<string> HintedServers()
    {
        IReadOnlyCollection<string> blocked = string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsServers ?? [] : [];
        return blocked.Count == 0 ? blocked : ColituLocationSort.AddressBlocked(_lastServers, blocked, _whitelistMode);
    }
}
