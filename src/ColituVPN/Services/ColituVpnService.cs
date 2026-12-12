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
    public static ColituVpnService Instance { get; } = new();

    private const string ColituSubId = "colitu-api";
    private const string ColituRoutingRemarks = "Colitu VPN Protection";
    internal const string LanDirectRuleId = "colitu-lan-direct";
    private readonly ColituApiClient _api = ColituApiClient.Instance;
    private readonly Config _config = AppManager.Instance.Config;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private bool _coreReady;
    private ColituVpnSession _session = new();
    private ESysProxyType? _restoreSysProxyType;
    private string? _lastCoreMessage;
    private volatile bool _credentialsRefused;

    private List<ColituVpnServer> _lastServers = [];
    // The TUN ping rule's exe path: set only for a root-owned install (RootCoreGuard.TrustedAppPath).
    private static readonly Lazy<string?> TrustedAppPath = new(RootCoreGuard.TrustedAppPath);
    private Timer? _watchdog;
    private readonly ColituKillSwitch _killSwitch = new();
    /// <summary>When the last traffic check of this session ran (Environment.TickCount64).</summary>
    private long _lastTrafficCheckAt;
    private int _probeFailures;
    /// <summary>The last automatic transport switch after a mid-session Hysteria2 stall.</summary>
    private DateTimeOffset? _lastTransportSwitch;
    private bool _autoReconnecting;
    private bool _userDisconnected;
    private CancellationTokenSource? _connectCts;
    private bool _otherVpnWarned;
    /// <summary>
    /// Adaptive Connect memory per network: last-good server and transport, stalled transports,
    /// penalized servers (all expire). Saved with the state; written by the watchdog (thread pool)
    /// and read while a connect orders the servers and transports.
    /// </summary>
    private readonly ColituAdaptiveMemory _adaptive = new();
    /// <summary>Last ping of each server (failed ones too), with the network it was taken on.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ColituPingSample> _pings = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>AC4 honest list: unreachable servers (VPN-off rounds) and the ping a row shows.</summary>
    private readonly ColituReachability _reachability = new();
    /// <summary>AC4: the last decision model from the panel (6 h, stale one kept offline).</summary>
    private readonly ColituLmModelStore _lmModel = new(Utils.GetConfigPath("colitu-ac-model.json"));
    /// <summary>AC4: this device's outcomes per (network hash, server, protocol); never leaves the device.</summary>
    private readonly ColituLmHistory _lmHistory = new(Utils.GetConfigPath("colitu-lm-history.json"));
    /// <summary>AC4 exploration seed: a new one per automatic connect, so the list shows what the connect will use.</summary>
    private uint _lmSeed = ColituLm.RandomSeed();
    /// <summary>AC4: the protocol the decision chose for its server (tried first there); null for none.</summary>
    private (string ServerId, string Protocol)? _lmLead;
    /// <summary>Engine of the last automatic order: "ac4" or "ac3".</summary>
    private string _lastOrderEngine = ColituLm.EngineAc3;
    /// <summary>AC4 whitelist mode (mobile operator whitelist detected).</summary>
    private volatile bool _whitelistMode;
    private int _whitelistChecking;
    private long _whitelistCheckedAt;
    private System.Threading.Timer? _whitelistTimer;
    /// <summary>Connects that failed in a row (offline ones too): two start a whitelist check.</summary>
    private int _connectFailuresInRow;
    /// <summary>Servers that failed in connects on this network: three in two countries start a whitelist check (T1).</summary>
    private readonly ColituWhitelistLedger _whitelistLedger = new();
    /// <summary>Network key of the current connect / tunnel: stall marks and penalties are filed under it.</summary>
    private string _networkKey = ColituAdaptiveConnect.NetworkKey("other", null);
    private string? _linkKind;
    private long _linkKindAt;
    /// <summary>The spare path the next core config gets behind the primary; null for none.</summary>
    private volatile ColituSparePlan? _sparePlan;
    /// <summary>Automatic mode: the next ranked server's transports, fetched next to the primary's settings.</summary>
    private ColituSpareServer? _spareServer;
    /// <summary>The running core's loopback check inbound that reaches the primary only; null without a spare.</summary>
    private volatile ColituVerifyInbound? _verifyInbound;
    /// <summary>The running core's second check inbound, to the spare alone; null without a spare.</summary>
    private volatile ColituVerifyInbound? _spareVerifyInbound;
    /// <summary>The tunnel as a whole (<see cref="ColituWarmSpare.CheckInboundTag"/>), set at every core start.</summary>
    private volatile ColituVerifyInbound? _checkInbound;
    /// <summary>The profile whose config gets the check inbound (not the TUN front of an Xray tunnel).</summary>
    private volatile string? _checkIndexId;
    /// <summary>Adaptive Connect 2.0 mid-session watcher (every transport; spare-aware).</summary>
    private readonly ColituTunnelWatch _watch = new();
    // Transports that keep dropping right after they connect on this network (DPI freezes).
    private readonly ColituFlapGuard _flaps = new();
    private readonly ColituSpareHealth _spareHealth = new();
    private long _lastSpareProbeAt;
    /// <summary>A replacement for a dead spare, waiting for a quiet moment to reload the core.</summary>
    private ColituSparePlan? _pendingSpare;
    /// <summary>When the pending spare swap was first held back (0: not held back); reset by a swap or a new spare target.</summary>
    private long _spareSwapDeferredSince;
    private string? _spareSwapDeferKey;
    /// <summary>Bytes on the physical adapter, sampled every watchdog second (for "the tunnel is quiet").</summary>
    private readonly Queue<(long Tick, long Bytes)> _trafficSamples = new();
    /// <summary>The primary server's transports of the current connect (the same-server spare picks from them).</summary>
    private List<(ColituConfigCandidate Candidate, ProfileItem Profile)> _currentProfiles = [];
    /// <summary>Transports that failed during the current connect (they go last when marks are ignored).</summary>
    private readonly HashSet<string> _failedThisConnect = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last settings fetch of this connect failed on every API base at the network level (the cached settings, if any, were used).</summary>
    private volatile bool _apiUnreachable;
    /// <summary>The stall marks covered (almost) every transport in this round and are ignored.</summary>
    private bool _marksIgnored;
    /// <summary>
    /// This round's latency probe found no TCP transport of the server answering while the internet
    /// works outside the tunnel: a server outage. Its failed transports get no stall mark (once the
    /// outage ended, the marks put the worst transport first, for 6 h once it carried traffic).
    /// </summary>
    private bool _serverOutageThisRound;
    /// <summary>
    /// This round's TLS probes (TLS-PROBE-SPEC §2) were reset on two distinct ports: the network blocks the
    /// server's address. Every transport of it is skipped, none gets a stall mark.
    /// </summary>
    private bool _ipBlockedThisRound;
    /// <summary>
    /// AC3 hinted start (no round probe): the ip_blocked TLS probes running next to the first transport attempt;
    /// null once used, or on the probed path.
    /// </summary>
    private ColituTlsGate? _tlsGate;
    /// <summary>A measurement run (panel targets, VPN off) is under way.</summary>
    private int _measuring;
    /// <summary>This round's TCP connect times per endpoint (<see cref="ColituTransportOrder.EndpointKey"/>; -1: no answer); empty when not measured.</summary>
    private Dictionary<string, int> _roundLatency = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A manual server where every transport failed: the error offers "Try the fastest server".</summary>
    public bool OfferFastestServer { get; private set; }
    private string? _activeTransport;
    /// <summary>Names and addresses of the current VPN server; the only hosts kept readable in core log lines.</summary>
    private readonly HashSet<string> _serverHosts = new(StringComparer.OrdinalIgnoreCase);
    private int _watchdogBusy;
    // ── Telemetry (anonymous statistics, see ColituInsights / ColituAcEvents) ──
    /// <summary>Tick of the first watch miss of the current outage (0: none, -1: already measured).</summary>
    private long _firstMissTick;
    /// <summary>How long the last outage took to detect (ms); for the recovery event.</summary>
    private int? _lastDetectMs;
    private string? _recNode;
    private string? _recProtocol;
    private string _recReason = "other";
    private int? _recDetectMs;
    private string? _lastDropReason;
    /// <summary>The node and transport the current connect attempt is on (for a failed connect's event).</summary>
    private string? _attemptNodeId;
    private string? _attemptProtocol;
    /// <summary>uTLS fingerprint of the transport being tried (FP-SPEC); null for a transport without one.</summary>
    private string? _attemptFingerprint;
    /// <summary>The transport that carried traffic and its fingerprint, for the connect event.</summary>
    private (string Protocol, string? Fingerprint)? _activeFingerprint;
    private bool _attemptAutomatic;
    /// <summary>Learned uTLS fingerprint per network (FP-SPEC §3), kept in the app state.</summary>
    private readonly ColituFpMemory _fpMemory = new();
    /// <summary>Fingerprint retries of this connect, all servers together (FP-SPEC §5: at most 2).</summary>
    private int _fpRetriesThisConnect;
    /// <summary>This round's TLS probe results (FP-SPEC §5 asks them whether a failure is the uTLS hello).</summary>
    private List<ColituTlsResult> _roundTls = [];
    private string? _fpDeviceId;
    /// <summary>What ordered the server of the current automatic connect: "ac4", "ac3" or "panel"; null for a manual connect.</summary>
    private string? _attemptEngine;
    /// <summary>The connect needed another server or transport than the first one tried (first_try = false).</summary>
    private bool _connectFallback;
    /// <summary>The status saved by the previous run; Connected here means it did not exit cleanly.</summary>
    private ColituVpnStatus _statusAtLastExit = ColituVpnStatus.Disconnected;

    /// <summary>The transport the current tunnel runs on (hysteria2, vless-reality, …); for support diagnostics.</summary>
    public string? ConnectedProtocol => Status == ColituVpnStatus.Connected ? _activeTransport : null;

    private ColituVpnService()
    {
        // The API path order: RU relays earlier in Russia, the whitelist relay first in whitelist mode.
        ColituEndpointList.RouteContextProvider = () => new ColituRouteContext(_session.ClientCountry, _whitelistMode);
        // Before LoadState writes the state file: a missing statistics file next to an existing
        // state file is an update, not a new install (first_connect_* stays untouched then).
        ColituInsights.Instance.Touch();
        LoadState();
        // The TUN ping rule's addresses are never read back from disk (L3-04): the file sat in the
        // user's folder, so anything running as the user could have sent the app's direct traffic to
        // addresses of its choice. They come from the server list at every connect; a file an
        // earlier version kept is removed.
        DeleteLegacyPingTargets();
        // The warm spare goes into the generated core config before the core starts.
        CoreConfigHandler.ClientConfigPostProcessor = PostProcessConfig;
        InitGecko();
        StartWatchdog();
    }

    public event Action<ColituVpnStatus>? StatusChanged;

    public ColituVpnStatus Status { get; private set; } = ColituVpnStatus.Disconnected;
    /// <summary>The location the user chose; null means "best server".</summary>
    public ColituVpnServer? SelectedServer { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? ConnectedAt { get; private set; }
    public ColituVpnPreferences Preferences => _session.Preferences.Normalize();

    /// <summary>
    /// Proxy mode is the default (TUN asks for the sudo password), so Colitu offers TUN once:
    /// on the first start, and once to users who already ran an older version. The offer
    /// never changes the mode by itself; only the user's answer does.
    /// </summary>
    public bool ShouldOfferTun => !_session.TunOfferAnswered && !Preferences.IsTunMode && ColituKillSwitch.SudoAvailable && TunCoresSafe.Value;

    /// <summary>The TUN offer is decided once per run (the cores' ownership does not change while it runs).</summary>
    private static readonly Lazy<bool> TunCoresSafe = new(() => TunCoreProblem() == null);

    public void MarkTunOfferAnswered()
    {
        _session = _session with { TunOfferAnswered = true };
        SaveState();
    }

    /// <summary>The plan-end banner was closed today (it comes back the next day).</summary>
    public bool PlanNoticeDismissedToday => _session.PlanNoticeDismissedOn == DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public void DismissPlanNoticeForToday()
    {
        _session = _session with { PlanNoticeDismissedOn = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        SaveState();
    }

    /// <summary>Expiry of the last Premium (bought, gifted or from an invite) seen on this install (ColituUpsell).</summary>
    public string? PremiumSeenUntil => _session.PremiumSeenUntil;

    /// <summary>Remembers (or forgets, with null) the end of the last Premium seen.</summary>
    public void SetPremiumSeenUntil(string? until)
    {
        if (_session.PremiumSeenUntil == until)
        {
            return;
        }
        _session = _session with { PremiumSeenUntil = until };
        SaveState();
    }

    /// <summary>
    /// Raised with a localization key for events the user should hear about even
    /// when they did not trigger them (automatic reconnects, dropped tunnels).
    /// </summary>
    public event Action<string>? Notice;

    /// <summary>The node the tunnel actually runs through (the panel may pick or fall back).</summary>
    public ColituVpnServer? ConnectedServer { get; private set; }

    /// <summary>"Best server": the panel chooses the recommended node.</summary>
    public bool IsAutoSelection => SelectedServer == null
        && (_session.SelectedServerId.IsNullOrEmpty() || string.Equals(_session.SelectionMode, ColituServerSelectionModes.Best, StringComparison.OrdinalIgnoreCase));

    /// <summary>The user picked the virtual "Beyaz Liste" row of <see cref="SavedServerId"/>: connect with vless-ws only.</summary>
    public bool WhitelistSelected => !IsAutoSelection && _session.SelectedWhitelist;

    public string? SavedServerId => IsAutoSelection ? null : SelectedServer?.Id ?? _session.SelectedServerId;

    // ── Simple / Advanced mode ─────────────────────────────────────────────
    /// <summary>Advanced mode: the expert settings are shown. Hidden settings keep their values and keep working.</summary>
    public bool AdvancedMode => Preferences.AdvancedMode;

    /// <summary>
    /// Simple mode only shows this as one line on the home screen: an expert setting changes what
    /// the connection does (split tunnelling, a rotating exit, a multihop route, or the kill switch
    /// holding the internet closed).
    /// </summary>
    public bool AdvancedSettingsActive => AdvancedSettingsOn(Preferences, RotationActive,
        SelectedServer is { IsMultihop: true }, KillSwitchEngaged && Status != ColituVpnStatus.Connected);

    /// <summary>
    /// The kill switch is on by default on desktop, so it only counts while it holds the internet
    /// closed; split tunnelling, a rotating exit and a chosen multihop route always count.
    /// </summary>
    internal static bool AdvancedSettingsOn(ColituVpnPreferences preferences, bool rotation, bool multihopSelected, bool killSwitchHolding) =>
        ColituSplitTunnel.IsActive(preferences) || rotation || multihopSelected || killSwitchHolding;

    /// <summary>
    /// Switches between Simple and Advanced mode: only what the screens show changes (no reconnect).
    /// Going Simple with a multihop route picked, the next connect uses the automatic choice; a live
    /// connection is not touched.
    /// </summary>
    /// <summary>Order of the locations list (ping, name or load); kept with the other preferences.</summary>
    public string LocationSort => ColituLocationSort.Normalize(_session.Preferences.LocationSort);

    public void SetLocationSort(string mode)
    {
        _session = _session with { Preferences = _session.Preferences with { LocationSort = ColituLocationSort.Normalize(mode) } };
        SaveState();
    }

    /// <summary>Starred servers, newest first (<see cref="ColituServerPicks"/>); kept with the other preferences.</summary>
    public IReadOnlyList<string> FavoriteServerIds => Preferences.FavoriteServerIds ?? [];

    /// <summary>The last three servers connected to, newest first.</summary>
    public IReadOnlyList<string> RecentServerIds => Preferences.RecentServerIds ?? [];

    /// <summary>Stars or unstars a server; true when it is a favourite now.</summary>
    public bool ToggleFavoriteServer(string id)
    {
        var favorites = ColituServerPicks.ToggleFavorite(FavoriteServerIds, id, out var added);
        _session = _session with { Preferences = _session.Preferences with { FavoriteServerIds = favorites } };
        SaveState();
        return added;
    }

    /// <summary>Remembers a server the tunnel came up on (saved only when the list changes).</summary>
    public void RememberRecentServer(string? id)
    {
        var recent = ColituServerPicks.AddRecent(RecentServerIds, id);
        if (recent.SequenceEqual(RecentServerIds, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { RecentServerIds = recent } };
        SaveState();
    }

    public void SetAdvancedMode(bool advanced)
    {
        _session = _session with { Preferences = _session.Preferences with { AdvancedMode = advanced } };
        SaveState();
        if (!advanced && SelectedServer is { IsMultihop: true })
        {
            LogConnection("Simple mode: the multihop route is no longer the connection target; best server from the next connect");
            SetSelection(null);
        }
    }

    /// <summary>A localization key telling what the connect does right now ("Trying another server…"); null otherwise.</summary>
    public string? ConnectStage { get; private set; }

    /// <summary>
    /// The server "best server" connects to first (rank[0] of <see cref="RankedServers"/>); the
    /// location list and the home card show the same one. Null before the list is loaded.
    /// </summary>
    /// <summary>
    /// Host names and addresses of the servers the app knows (the list and the connected one).
    /// Connection reports keep them readable while other hosts are masked.
    /// </summary>
    public IReadOnlyList<string> KnownServerHosts()
    {
        return _lastServers.Append(ConnectedServer)
            .Select(server => server?.Host)
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Select(host => host!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ColituVpnServer? RecommendedServer => RankedServers().FirstOrDefault();

    /// <summary>The order automatic mode tries the servers in on the current network (see <see cref="ColituAdaptiveConnect.Rank"/>).</summary>
    public List<ColituVpnServer> RankedServers() => RankedServers(forConnect: false);

    /// <summary>
    /// With <c>features.ac_engine_4</c> on and a model fetched, the AC4 decision model orders the
    /// servers; otherwise (flag off, no model, unknown model version) the AC 3 rules do, unchanged.
    /// <paramref name="forConnect"/>: the decision is journaled and its protocol leads on its server.
    /// </summary>
    private List<ColituVpnServer> RankedServers(bool forConnect)
    {
        var now = DateTimeOffset.UtcNow;
        var network = CurrentNetworkKey();
        if (AcEngine4Enabled && DecideAc4(network, now, forConnect) is { } ordered)
        {
            return ordered;
        }
        if (forConnect)
        {
            _lastOrderEngine = ColituLm.EngineAc3;
        }
        return ColituAdaptiveConnect.Rank(AutoCandidates(), _pings, _adaptive, network, _session.ClientCountry, now, HintedServers());
    }

    /// <summary>The panel's Adaptive Connect 4 switch for this device (kept while the panel cannot be reached).</summary>
    public bool AcEngine4Enabled => _session.AcEngine4Remote == true;

    /// <summary>AC4 whitelist mode is on (the operator lets only allowed addresses through).</summary>
    public bool WhitelistMode => _whitelistMode;

    /// <summary>Country of this device's network as the panel last saw it with the VPN off.</summary>
    public string? NetworkCountry => _session.ClientCountry;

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
                _session = _session with { MeasureRuns = remembered };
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

    /// <summary>Connects to <paramref name="server"/>, or to the panel's recommended node when null.</summary>
    public async Task ConnectAsync(ColituVpnServer? server)
    {
        await _connectionLock.WaitAsync();
        try
        {
            _userDisconnected = false;
            var insightWatch = Stopwatch.StartNew();
            try
            {
                await ConnectCoreAsync(server);
            }
            catch (ColituConnectException ex) when (!ex.Offline)
            {
                // A real failure (not "this computer has no internet"); plan, paused-device and
                // sudo-password errors are other exception types and are not counted.
                ColituInsights.Instance.ConnectFinished(false, insightWatch.ElapsedMilliseconds);
                ColituInsights.Instance.FunctionalCheck(false);
                NoteConnectFailure();
                throw;
            }
            catch (ColituConnectException)
            {
                // "No internet" too: under an operator whitelist the direct internet check fails as well.
                NoteConnectFailure();
                throw;
            }
            if (Status == ColituVpnStatus.Connected)
            {
                _connectFailuresInRow = 0;
                _whitelistLedger.Reset();
                // A cancelled attempt ends Disconnected and counts as nothing.
                ColituInsights.Instance.ConnectFinished(true, insightWatch.ElapsedMilliseconds);
                // Connected means internet was verified through the tunnel: one check per connect,
                // not one per transport tried.
                ColituInsights.Instance.FunctionalCheck(true);
                ColituInsights.Instance.AddFeatures(ColituInsightSpec.FeaturesOf(Preferences, manualServer: server != null, multihop: ConnectedServer is { IsMultihop: true }));
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>Connects with the saved choice (a specific location or the best server).</summary>
    public async Task ConnectSavedAsync()
    {
        if (!IsAutoSelection && SelectedServer == null && _session.SelectedServerId.IsNotEmpty() && FindServer(_session.SelectedServerId) == null)
        {
            // Auto-connect starts before the server list: a saved location is then not known yet,
            // and connecting "best server" instead would silently take the user elsewhere. The
            // panel gets a few seconds; only without an answer does the best server stand in.
            try
            {
                await GetServersAsync().WaitAsync(SavedServerLookup);
            }
            catch (Exception ex)
            {
                LogConnection($"Saved location not known yet and the server list did not come ({ex.GetType().Name}); best server instead");
            }
        }
        await ConnectAsync(IsAutoSelection ? null : SelectedServer ?? FindServer(_session.SelectedServerId));
    }

    /// <summary>How long a connect waits for the server list to find the saved location.</summary>
    internal static TimeSpan SavedServerLookup { get; set; } = TimeSpan.FromSeconds(4);

    private ColituVpnServer? FindServer(string? id)
    {
        return id.IsNullOrEmpty()
            ? null
            : _lastServers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="keepPreference">
    /// An automatic transport switch to the node already in use: the device's preferred node on the
    /// panel (the user's choice, possibly "best server") is left as it is.
    /// </param>
    private async Task ConnectCoreAsync(ColituVpnServer? server, bool keepPreference = false)
    {
        if (server is { Available: false })
        {
            throw new ColituConnectException(Loc.I["err.unreachable"]);
        }

        EnsureSudoForTun();
        await EnsureCoreReadyAsync();
        _connectCts?.Cancel();
        var attempt = _connectCts = new CancellationTokenSource();
        var token = attempt.Token;
        var killSwitchEngagedHere = false;
        ConnectStage = null;
        _sparePlan = null;
        _spareServer = null;
        _pendingSpare = null;
        ResetSpareSwapDeferral();
        _failedThisConnect.Clear();
        _fpRetriesThisConnect = 0;
        _activeFingerprint = null;
        _attemptFingerprint = null;
        ResetGeckoForConnect();
        _lmLead = null;
        _apiUnreachable = false;
        OfferFastestServer = false;
        SetStatus(ColituVpnStatus.Connecting);
        LastError = null;
        _lastCoreMessage = null;
        _credentialsRefused = false;
        SaveState();
        // "Best server": this app ranks the servers itself and moves on to the next one when one
        // carries no traffic on this network. A server the user picked is never switched.
        var automatic = server == null;
        _attemptAutomatic = automatic;
        var connectWatch = Stopwatch.StartNew();
        _connectFallback = false;
        _attemptNodeId = NodeIdOf(server);
        _attemptProtocol = null;
        _attemptEngine = null;
        // ColituGecko picked in the protocol menu: a Gecko-only connection, whatever the server.
        var geckoPicked = false;

        try
        {
            LogConnection($"Connecting to {(server == null ? "best server" : $"server id={server.Id}, name={server.Name}")}");
            _linkKind = null;
            _networkKey = CurrentNetworkKey();
            if (Preferences.IsTunMode && !_otherVpnWarned && ColituNetwork.CompetingVpnAdapter() is { } other)
            {
                _otherVpnWarned = true;
                LogConnection($"Another VPN adapter holds a default route: {other}");
                Notice?.Invoke("warn.otherVpn");
            }

            if (automatic && !KillSwitchEngaged)
            {
                await EnsureFreshPingsAsync(token);
            }
            if (Preferences.IsTunMode)
            {
                // Addresses for the TUN ping rule; the resolver's cache usually has them from the last pings.
                await RefreshPingRouteTargetsAsync(_lastServers, TimeSpan.FromSeconds(3), token);
            }
            if (KillSwitchApplies)
            {
                // Fail-closed: armed before the first packet of the session (as on Windows), so a
                // connect that fails never lets traffic out with the real address. This app (its
                // uid), root (the cores), the panel and the servers stay allowed: retries work.
                var wasEngaged = _killSwitch.IsEngaged;
                killSwitchEngagedHere = await EngageKillSwitchAsync("TUN connecting") && !wasEngaged;
            }
            ColituVpnServer? connected = null;
            ColituRecoverySet? recovery = null;
            geckoPicked = GeckoPicked;
            if (!geckoPicked && !WhitelistSelected && string.Equals(Preferences.PreferredTransport, ColituGeckoRules.Protocol, StringComparison.Ordinal))
            {
                LogConnection("ColituGecko is picked but the panel does not offer it to this account: automatic");
            }
            // Adaptive Connect's steps: normal servers → Gecko-only → Whitelist (ColituConnectSteps).
            var steps = ColituConnectSteps.Plan(geckoPicked, automatic, automatic && _whitelistMode, GeckoOffer);
            if (steps.Contains(ColituConnectSteps.Gecko))
            {
                // Never waited for here; the Gecko step waits for it (at most 6 s) when nothing is cached.
                StartGeckoConfigFetch(token);
            }
            LogConnection($"Connect steps: {string.Join(" > ", steps)}");
            var geckoConnected = steps[0] == ColituConnectSteps.Gecko
                && await TryGeckoStepAsync(geckoPicked, geckoPicked ? "picked by the user" : "whitelist mode, before the whitelist servers", token);
            if (!geckoConnected)
            {
                try
                {
                if (automatic)
                {
                    // A new exploration draw per automatic connect (the list showed the previous one).
                    _lmSeed = ColituLm.RandomSeed();
                }
                var ranked = automatic ? RankedServers(forConnect: true) : [];
                var orderSource = automatic && _lastOrderEngine == ColituLm.EngineAc4 ? "ac4" : "app";
                if (automatic && ranked.Count > 1 && orderSource != "ac4")
                {
                    // The Go decision engine orders the candidates; the app's own order is the fallback.
                    (ranked, orderSource) = await ColituEngine.Instance.DecideOrderAsync("rank",
                        ColituEngine.RankRequest(AutoCandidates(), _pings, _adaptive, CurrentNetworkKey(), _session.ClientCountry, DateTimeOffset.UtcNow),
                        ranked, item => item.Id);
                }
                if (automatic)
                {
                    EmitChoiceEvent(ranked);
                    LogConnection(ranked.Count == 0
                        ? "Automatic order: no server list yet; the panel chooses"
                        : $"Automatic order ({orderSource}): {string.Join(" > ", ranked.Take(5).Select(item => item.Id))}");
                }
                // Servers that carried nothing during this connect: not tried again, and excluded when
                // the panel chooses.
                var failed = new List<string>();
                // Parallel connect: only the spare on the next server carried traffic, so it leads the next round.
                ColituSpareServerWins? swap = null;
                // Adaptive Connect 3.0: once set, the recovery set's servers replace the panel (API
                // unreachable, no usable cache); the last server failure is what the connect ends with.
                Exception? lastServerFailure = null;
                // A spare that proved it carries traffic may still be followed once after the budget ran out.
                var lateSwapUsed = false;
                // Whitelist trigger T1: once the check inside this connect finds an operator whitelist, the
                // connect goes on with the whitelist servers and a fresh server budget (same user action).
                var whitelistSwitched = false;
                var budgetFrom = TimeSpan.Zero;
                var roundBase = 0;
                TimeSpan Budgeted() => connectWatch.Elapsed - budgetFrom;
                for (var round = 1; ; round++)
                {
                    var wasSwap = swap != null;
                    var viaRecovery = recovery != null && !wasSwap;
                    // A server penalized on this network (both paths just died there) goes last, not first again.
                    var recoveryEnvelope = viaRecovery ? recovery!.NextServer(failed, PenalizedRecoveryServers(recovery!)) : null;
                    if (viaRecovery && recoveryEnvelope == null)
                    {
                        LogConnection($"Recovery set: all {recovery!.Configs.Count} server(s) tried, giving up");
                        throw lastServerFailure ?? new ColituConnectException(Loc.I["err.noServers"]);
                    }
                    var target = swap != null
                        ? FindServer(swap.Spare.ServerId) ?? swap.Spare.Config.Server ?? new ColituVpnServer { Id = swap.Spare.ServerId }
                        : viaRecovery
                        ? null
                        : automatic
                        ? ranked.FirstOrDefault(item => !failed.Contains(item.Id!, StringComparer.OrdinalIgnoreCase))
                        : server;
                    if (automatic)
                    {
                        // Per connect: the server of this round was ordered by the model or the app's rules, or chosen by the panel.
                        _attemptEngine = ColituAcSpec.EngineOfRound(ranked.Count, panelChose: target == null && !viaRecovery && !wasSwap, _lastOrderEngine == ColituLm.EngineAc4);
                    }
                    if (round > 1)
                    {
                        // First try = the first round, whichever of its pair (primary or spare) carried traffic.
                        if (!(wasSwap && round == 2)) _connectFallback = true;
                        ConnectStage = "connect.tryingOther";
                        StatusChanged?.Invoke(Status);
                        LogConnection($"Trying another server ({(viaRecovery ? $"recovery set, id={recoveryEnvelope!.Server?.Id}" : target == null ? "the panel chooses" : $"id={target.Id}")}, {connectWatch.ElapsedMilliseconds} ms into the connect)");
                    }
                    var configTask = swap != null ? Task.FromResult(swap.Spare.Config)
                        : viaRecovery ? FetchRecoveryConfigAsync(recoveryEnvelope!, token)
                        : FetchConfigAsync(target, token, keepPreference || round > 1, automatic, failed);
                    // Started after the primary's request reset the panel connections; never awaited.
                    // No new spare in the last round: a second spare winning would end the connect as failed.
                    var spareTask = lateSwapUsed ? null : viaRecovery ? StartRecoverySpare(recovery!, recoveryEnvelope!, failed, token) : StartSpareFetch(automatic, ranked, target, failed, token);
                    ColituVpnConfigResponse config;
                    try
                    {
                        config = await configTask;
                    }
                    catch (Exception ex) when (viaRecovery && !token.IsCancellationRequested)
                    {
                        // Its settings could not be turned into a connection (e.g. a rotating exit needs VLESS).
                        var skipped = recoveryEnvelope!.Server?.Id;
                        LogConnection($"Recovery server {skipped} unusable ({ex.GetType().Name}: {ex.Message}); trying the next one");
                        failed.Add(skipped!);
                        lastServerFailure = ex;
                        continue;
                    }
                    catch (Exception ex) when (!viaRecovery && !wasSwap && !token.IsCancellationRequested
                        && ColituAdaptiveConnect3.ShouldUseRecovery(automatic, _apiUnreachable && ColituRecoverySet.IsApiUnreachable(ex), cacheUsable: false))
                    {
                        // Every API base failed at the network level and nothing cached is left to try.
                        recovery = BeginRecovery();
                        if (recovery == null)
                        {
                            throw;
                        }
                        lastServerFailure = ex;
                        continue;
                    }
                    var forcedFirst = swap?.Protocol;
                    swap = null;
                    token.ThrowIfCancellationRequested();
                    if (config.ServerId.IsNotEmpty() && target?.Id is { } requested && !string.Equals(config.ServerId, requested, StringComparison.OrdinalIgnoreCase))
                    {
                        // The panel falls back to another healthy node when the preferred one is unavailable.
                        LogConnection($"Panel selected fallback node {config.ServerId} instead of {requested}");
                    }

                    connected = FindServer(config.ServerId) ?? config.Server ?? target;
                    var connectedId = config.ServerId ?? connected?.Id;
                    _attemptNodeId = connected is { IsMultihop: true } ? null : ColituAcSpec.NodeId(connectedId) ?? _attemptNodeId;
                    try
                    {
                        await ColituApiClient.PinDialHostsAsync(config, token);
                        var profiles = await ImportConfigAsync(config, connected);
                        if (forcedFirst != null && profiles.FindIndex(item => item.Candidate.Protocol == forcedFirst) is > 0 and var first)
                        {
                            // It just carried traffic as the spare: it leads.
                            var winner = profiles[first];
                            profiles.RemoveAt(first);
                            profiles.Insert(0, winner);
                        }
                        _currentProfiles = profiles;
                        await PrepareConnectionModeAsync(config.Server?.CountryCode ?? connected?.CountryCode);
                        // Whatever arrived by now (or was cached); the connect never waits for the spare.
                        _spareServer = TakeSpareServer(spareTask, connectedId);
                        // While the kill switch blocks (tunnel lost, or rules kept from a crashed run), let
                        // this attempt's server (resolved with the config) through before the core dials it.
                        if (_killSwitch.IsEngaged && KillSwitchApplies)
                        {
                            await EngageKillSwitchAsync("allow the new server before connecting");
                        }
                        // Automatic mode: about 20 s per server and 45 s for the whole connect.
                        TimeSpan? serverBudget = automatic ? ServerBudget(Budgeted()) : null;
                        // Per server: a refusal seen on the previous server says nothing about this one.
                        _credentialsRefused = false;
                        var serverWatch = Stopwatch.StartNew();
                        try
                        {
                            await StartFirstWorkingProfileAsync(profiles, config, connected, token, serverBudget);
                        }
                        catch (Exception ex) when ((_credentialsRefused || config.CredentialsPending) && !_serverOutageThisRound && !_ipBlockedThisRound
                            && ex is not (OperationCanceledException or ColituSpareServerWins))
                        {
                            // The panel creates this device's credentials for a server the first time it is
                            // chosen and pushes them to the node at once; credentials_pending says the node
                            // had not confirmed them when the settings were sent. The same server is tried
                            // again every 2 s until it takes them (a picked server longer than an automatic one).
                            // Not in a server outage: no port answered, new credentials cannot help. The retries
                            // get what is left of this server's budget, not a second full one.
                            var left = serverBudget is { } budget ? budget - serverWatch.Elapsed : (TimeSpan?)null;
                            await RetryWhileCredentialsSettleAsync(profiles, config, connected, token,
                                left is { } rest && rest < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : left, automatic);
                        }
                        break;
                    }
                    catch (ColituSpareServerWins wins) when (ShouldFollowSpare(Budgeted(), lateSwapUsed))
                    {
                        // Roles swap: the spare's server and transport lead the next round (one quick reload).
                        // Past the budget this happens once, and the connect ends on that proven server.
                        lateSwapUsed |= Budgeted() >= ConnectBudget;
                        swap = wins;
                        await StopCoreAsync();
                    }
                    catch (Exception ex) when (automatic && IsServerFailure(ex) && connectedId.IsNotEmpty())
                    {
                        // Every transport of this server failed on this network: it goes last here for
                        // 30 minutes, and the next ranked server gets its turn.
                        _adaptive.Penalize(_networkKey, connectedId, DateTimeOffset.UtcNow);
                        failed.Add(connectedId!);
                        if (target?.Id is { Length: > 0 } targetId && !failed.Contains(targetId, StringComparer.OrdinalIgnoreCase))
                        {
                            failed.Add(targetId);
                        }
                        SaveState();
                        lastServerFailure = ex;
                        NoteWhitelistServerFailure(ex, connectedId, connected ?? target);
                        if (recovery == null && !whitelistSwitched && WhitelistServersDue())
                        {
                            // T1: the third failed server (two countries or more) on this network. The check runs
                            // now, with this server's core stopped, before the next normal server is started.
                            await StopCoreAsync();
                            LogConnection($"Server {connectedId} carried no traffic ({ex.Message}); {_whitelistLedger.Count} servers failed on this network, checking for an operator whitelist");
                            if (await CheckWhitelistAsync("servers failed in a connect", afterFailures: true, trigger: "servers", inConnect: true)
                                && RankedServers(forConnect: true) is { Count: > 0 } whitelistOrder)
                            {
                                token.ThrowIfCancellationRequested();
                                // Adaptive Connect: normal → Gecko → Whitelist. Gecko gets its one try before the whitelist servers.
                                if (ColituConnectSteps.After(steps, ColituConnectSteps.Normal) == ColituConnectSteps.Gecko
                                    && await TryGeckoStepAsync(manual: false, "operator whitelist found, before the whitelist servers", token))
                                {
                                    geckoConnected = true;
                                    break;
                                }
                                whitelistSwitched = true;
                                ranked = whitelistOrder;
                                orderSource = _lastOrderEngine == ColituLm.EngineAc4 ? "ac4" : "app";
                                EmitChoiceEvent(ranked);
                                LogConnection($"Whitelist mode: this connect goes on with the whitelist servers ({orderSource}): {string.Join(" > ", ranked.Take(5).Select(item => item.Id))}");
                                budgetFrom = connectWatch.Elapsed;
                                roundBase = round;
                                continue;
                            }
                            token.ThrowIfCancellationRequested();
                        }
                        if (recovery != null)
                        {
                            // The set has at most four servers; the loop ends when none is left.
                            LogConnection($"Server {connectedId} carried no traffic on this network ({ex.Message}); penalized for 30 minutes, trying the next recovery server");
                            await StopCoreAsync();
                            continue;
                        }
                        if (round - roundBase >= ColituAdaptiveConnect.MaxServersPerConnect || Budgeted() > NextServerDeadline)
                        {
                            // The settings that failed came from the cache because the panel was unreachable:
                            // the cache is spent, so the recovery set is the last resort.
                            if (ColituAdaptiveConnect3.ShouldUseRecovery(automatic, _apiUnreachable, cacheUsable: false) && BeginRecovery() is { } begun)
                            {
                                recovery = begun;
                                await StopCoreAsync();
                                continue;
                            }
                            LogConnection($"Server {connectedId} carried no traffic ({ex.Message}); {round} server(s) tried in {connectWatch.ElapsedMilliseconds} ms, giving up");
                            throw;
                        }
                        LogConnection($"Server {connectedId} carried no traffic on this network ({ex.Message}); penalized for 30 minutes, trying the next one");
                        await StopCoreAsync();
                    }
                }
                }
                catch (Exception ex) when (automatic && !_geckoTriedThisConnect && steps.Contains(ColituConnectSteps.Gecko)
                    && !token.IsCancellationRequested && GeckoMayFollow(ex))
                {
                    // Every normal server failed: Gecko is the next step (once per connect); if it fails too, the connect ends with the servers' failure.
                    LogConnection($"Every server failed ({ex.GetType().Name}); ColituGecko is the next step");
                    if (!await TryGeckoStepAsync(manual: false, "every server failed", token))
                    {
                        throw;
                    }
                    geckoConnected = true;
                }
            }
            if (geckoConnected)
            {
                // Gecko picks its exit itself: there is no server to show or to remember.
                connected = null;
                recovery = null;
            }

            ConnectedServer = connected;
            ConnectedAt = DateTimeOffset.Now;
            ConnectStage = null;
            if (recovery != null)
            {
                LogConnection($"Connected through the recovery set (server {connected?.Id}); the server list, settings and recovery set are refreshed through the tunnel");
                _ = RefreshAfterRecoveryAsync();
            }
            if (connected is { IsMultihop: false, Id.Length: > 0 })
            {
                var now = DateTimeOffset.UtcNow;
                // A server the user picked by hand is not "the one that works best here": only the automatic
                // choice (and a recovery) makes a server lead the next automatic order.
                if (automatic)
                {
                    _adaptive.RememberGoodServer(_networkKey, connected.Id, now);
                }
                _adaptive.RememberGoodTransport(_networkKey, connected.Id, _activeTransport, now);
                RecordLmOutcome(connected.Id, _activeTransport, ok: true);
            }
            _probeFailures = 0;
            _watch.Reset();
            _spareHealth.Reset();
            _firstMissTick = 0;
            _lastDetectMs = null;
            // First traffic check 5 s after the connect; the spare's first probe after its own interval.
            _lastTrafficCheckAt = _lastSpareProbeAt = Environment.TickCount64;
            _killSwitchHeldAfterFailure = false;
            await ApplyKillSwitchForConnectedTunnelAsync();
            KillSwitchRecoveryPending = false;
            SetStatus(ColituVpnStatus.Connected);
            AfterGeckoConnected();
            EmitConnectEvent(true, connectWatch.ElapsedMilliseconds, automatic, server, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ConnectStage = null;
            LogConnection("Connection attempt cancelled");
            if (killSwitchEngagedHere) await ReleaseKillSwitchAsync("connection attempt cancelled");
            await StopCoreAsync();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
            ConnectedServer = null;
            ConnectedAt = null;
            SetStatus(ColituVpnStatus.Disconnected);
        }
        catch (Exception ex)
        {
            ConnectStage = null;
            // A server the user picked where every transport failed: offer the fastest server (one tap).
            OfferFastestServer = !automatic && !geckoPicked && server is not null && IsServerFailure(ex);
            if (!automatic && !geckoPicked && server is { Id.Length: > 0 })
            {
                // A picked server counts for the whitelist trigger too; it is never switched automatically.
                NoteWhitelistServerFailure(ex, server.Id, server);
            }
            LastError = FriendlyConnectionError(ex);
            LogConnection($"Connection failed: {ex}");
            if (!(ex is ColituApiException planError && IsPlanError(planError))
                && ex is not (ColituApiException { ErrorCode: ColituDevicePause.ErrorCode } or ColituSudoRequiredException))
            {
                EmitConnectEvent(false, connectWatch.ElapsedMilliseconds, automatic, server, ex);
            }
            await StopCoreAsync();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
            ConnectedServer = null;
            ConnectedAt = null;
            // Fail-closed: with the kill switch on, a connect that fails (every server and transport
            // tried, or no internet) keeps the rules. Disconnect, turning the kill switch off,
            // signing out and quitting remove them; a crash keeps them (adopted at the next start).
            var devicePaused = ex is ColituApiException { ErrorCode: ColituDevicePause.ErrorCode };
            var noPlan = ex is ColituApiException planApi && IsPlanError(planApi) || ColituUpsell.IsQuotaError(ex);
            if (_killSwitch.IsEngaged && ReleaseKillSwitchAfterFailure(KillSwitchApplies, devicePaused, noPlan))
            {
                // A paused device, no plan or a used-up free allowance never keeps the internet closed: there is nothing to reconnect to.
                await ReleaseKillSwitchAsync(devicePaused ? "this device is paused (device limit)" : noPlan ? "no active plan" : "connection failed, kill switch is off");
            }
            else if (_killSwitch.IsEngaged)
            {
                _killSwitchHeldAfterFailure = true;
                // The network this failure happened on gets no automatic retry; another one does (once).
                _heldRetryNetwork = CurrentNetworkKey();
                LogConnection("Connection failed: the kill switch stays armed (fail-closed) until a retry connects or the user disconnects");
            }
            SetStatus(ColituVpnStatus.Error);
            if (ex is ColituApiException api && IsPlanError(api))
            {
                throw new ColituPlanRequiredException();
            }
            if (ex is ColituApiException { ErrorCode: ColituDevicePause.ErrorCode } paused)
            {
                // The plan allows fewer devices: the kill switch must not keep the user
                // offline on the paused screen, so the rules go (when this run can remove them).
                await ReleaseKillSwitchAsync("this device is paused (device limit)");
                throw new ColituDevicePausedException(paused.DevicePause ?? new ColituDevicePause());
            }
            if (ex is ColituSudoRequiredException)
            {
                throw;
            }
            // "No internet on this computer" stays visible to the caller (it is not counted as a failed connect).
            throw new ColituConnectException(LastError, ex, offline: ColituConnectException.IsOffline(ex));
        }
    }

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
    /// <see cref="CoreConfigHandler.ClientConfigPostProcessor"/>: the warm spare, then the tunnel
    /// check inbound, to the main core's config.
    /// </summary>
    private string PostProcessConfig(CoreConfigContext context, string json)
    {
        json = AddCheckInbound(context, ApplyGecko(context, ApplyWarmSpare(context, json)));
        // Last, over everything the stages added: Xray 26.10 refuses repeated rule tags.
        return context.RunCoreType == ECoreType.Xray ? ColituXrayRuleTags.Unique(json) : json;
    }

    /// <summary>The tunnel check inbound for the config of the profile being checked (<see cref="_checkIndexId"/>).</summary>
    private string AddCheckInbound(CoreConfigContext context, string json)
    {
        if (_checkIndexId == null || !string.Equals(context.Node?.IndexId, _checkIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            var check = ColituWarmSpare.NewVerifyInbound();
            if (ColituWarmSpare.AddCheckInbound(json, context.RunCoreType == ECoreType.sing_box, check) is { } added)
            {
                _checkInbound = check;
                return added;
            }
            LogConnection("Tunnel check inbound could not be added; checks use the local proxy port");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.AddCheckInbound", ex);
        }
        return json;
    }

    /// <summary>Where a check of the whole tunnel goes: the check inbound, else the local proxy port (routing rules apply there).</summary>
    private (int Port, NetworkCredential? Credentials) TunnelCheckTarget() => _checkInbound is { } check
        ? (check.Port, new NetworkCredential(check.User, check.Password))
        : (AppManager.Instance.GetLocalPort(EInboundProtocol.socks), LocalInboundCredentials());

    /// <summary>The local SOCKS port that carries a request through the tunnel (connection panel, leak test).</summary>
    public (int Port, NetworkCredential? Credentials) TunnelProxy() => TunnelCheckTarget();

    /// <summary>TUN mode is in effect for the running core.</summary>
    public bool TunActive => _config.TunModeItem.EnableTun;

    /// <summary>The local port's per-run account while it asks for one (TUN mode), else null.</summary>
    private NetworkCredential? LocalInboundCredentials() => AppManager.Instance.LocalInboundAuthFor(_config.TunModeItem.EnableTun)
        ? new NetworkCredential(AppManager.Instance.LocalInboundUser, AppManager.Instance.LocalInboundPass)
        : null;

    /// <summary>
    /// Probe addresses for the TUN ping rule (AppManager.PingRouteTargets), from
    /// <paramref name="servers"/> (the resolver's cache usually answers). An empty answer (no server
    /// list yet, as at an automatic connect right after start) keeps the previous addresses; the
    /// next core start uses the new ones.
    /// </summary>
    private static void DeleteLegacyPingTargets()
    {
        try
        {
            File.Delete(ColituHardening.UserConfigPath("colitu-ping-targets.json"));
        }
        catch
        {
            // Best effort.
        }
    }

    private static async Task RefreshPingRouteTargetsAsync(IEnumerable<ColituVpnServer> servers, TimeSpan budget, CancellationToken token = default)
    {
        try
        {
            var targets = await ColituLatency.ResolveTargetsAsync(servers, budget, token);
            if (targets.Count > 0 && !targets.SequenceEqual(AppManager.Instance.PingRouteTargets))
            {
                AppManager.Instance.PingRouteTargets = targets;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Over budget: the previous addresses stay.
        }
    }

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

    // ── Recovery set (Adaptive Connect 3.0) ────────────────────────────────
    // GET /client/recovery: up to four config envelopes, fetched in the background next to the
    // server list and stored (encrypted, they carry the device's server credentials) next to the
    // config cache. Used only by an automatic connect that cannot reach the panel on any API base
    // and has no usable cached settings. The nodes still check the device credential: it grants
    // nothing new.
    private int _recoveryRefreshing;

    private static string RecoverySetPath() => ColituHardening.UserConfigPath("colitu-recovery.bin");

    /// <summary>The stored set (also an expired one, so that the caller deletes it); null when none or unreadable.</summary>
    private static ColituRecoverySet? LoadRecoverySet()
    {
        try
        {
            if (!File.Exists(RecoverySetPath())) return null;
            return ColituRecoverySet.Parse(System.Text.Encoding.UTF8.GetString(ColituHardening.UnprotectBytes(File.ReadAllBytes(RecoverySetPath()))));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveRecoveryJson(string json)
    {
        try
        {
            ColituHardening.WritePrivateFile(RecoverySetPath(), ColituHardening.ProtectBytes(System.Text.Encoding.UTF8.GetBytes(json)));
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.SaveRecoveryJson", ex);
        }
    }

    /// <summary>Sign-out, account deletion, 401/403 on a fetch, or a set past its <c>recovery_until</c>.</summary>
    internal static void DeleteRecoverySet()
    {
        try
        {
            if (File.Exists(RecoverySetPath())) File.Delete(RecoverySetPath());
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Fetches the set when none is stored or it is 24 h old (at most one attempt per 6 h). Never
    /// blocks start-up or a connect; works with the VPN on or off. 401/403 delete the stored set,
    /// network errors and 5xx keep it.
    /// </summary>
    private async Task RefreshRecoverySetIfDueAsync()
    {
        if (!ColituAdaptiveConnect3.RecoveryFetchAllowed() || Interlocked.Exchange(ref _recoveryRefreshing, 1) == 1)
        {
            return;
        }
        try
        {
            if (!ColituAuthService.Instance.HasSession)
            {
                return;
            }
            var user = ColituAuthService.Instance.CurrentUser?.Id ?? "-";
            var now = DateTimeOffset.UtcNow;
            var lastAttempt = string.Equals(_session.RecoveryAttemptUser, user, StringComparison.Ordinal) ? _session.RecoveryAttemptAt : null;
            if (!ColituRecoverySet.RefreshDue(LoadRecoverySet()?.GeneratedAt, lastAttempt, now))
            {
                return;
            }
            _session = _session with { RecoveryAttemptAt = now, RecoveryAttemptUser = user };
            SaveState();
            try
            {
                var json = await _api.GetRecoveryJsonAsync(_session.ClientCountry);
                if (ColituRecoverySet.Parse(json) is { } fresh)
                {
                    SaveRecoveryJson(json);
                    LogConnection($"Recovery set stored: {fresh.Configs.Count} server(s), until {fresh.RecoveryUntil:O}");
                }
                else
                {
                    LogConnection("Recovery set answer not usable; the stored one is kept");
                }
            }
            catch (ColituApiException ex) when (ColituRecoverySet.DeletesSetOnFetchFailure(ex.StatusCode, ex.ErrorCode))
            {
                DeleteRecoverySet();
                LogConnection($"Recovery set refused ({(int)ex.StatusCode}); the stored one is deleted");
            }
            catch (Exception ex)
            {
                LogConnection($"Recovery set not fetched ({ex.GetType().Name}); the stored one is kept");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.RefreshRecoverySetIfDueAsync", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _recoveryRefreshing, 0);
        }
    }

    /// <summary>Connected through the recovery set: the panel is reachable through the tunnel now, refresh everything from it.</summary>
    private async Task RefreshAfterRecoveryAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        await RefreshServerListQuietlyAsync();
    }

    /// <summary>
    /// The stored set for a connect that cannot use the panel or the cache: null (give up as before)
    /// when there is none, or it is past <c>recovery_until</c> (then it is deleted).
    /// </summary>
    private ColituRecoverySet? BeginRecovery()
    {
        if (!ColituAdaptiveConnect3.RecoveryFetchAllowed())
        {
            return null;
        }
        var set = LoadRecoverySet();
        if (set == null)
        {
            LogConnection("API unreachable and no usable cache; no recovery set stored");
            return null;
        }
        if (set.IsExpired(DateTimeOffset.UtcNow))
        {
            DeleteRecoverySet();
            LogConnection($"API unreachable and no usable cache; the recovery set is past {set.RecoveryUntil:O} and was deleted");
            return null;
        }
        LogConnection($"API unreachable and no usable cache: recovery set, {set.Configs.Count} servers (until {set.RecoveryUntil:O})");
        return set;
    }

    /// <summary>One envelope of the set as connection settings (pinned addresses, its own offline grace ignored).</summary>
    private async Task<ColituVpnConfigResponse> FetchRecoveryConfigAsync(ColituConfigEnvelopeDto envelope, CancellationToken token)
    {
        var config = await _api.GetRecoveryConfigAsync(envelope, token) ?? throw new ColituConnectException(Loc.I["err.noServers"]);
        foreach (var candidate in config.Candidates)
        {
            // The kill switch lets the known server addresses through, exactly as for a cached config's server.
            if (FmtHandler.ResolveConfig(candidate.ShareLink, out _) is { } item && IPAddress.TryParse(item.Address, out var address))
            {
                ColituNetwork.RememberServerAddress(address);
            }
        }
        return RestrictToVlessIfNeeded(config, null);
    }

    /// <summary>The set's servers penalized on this network now.</summary>
    private List<string> PenalizedRecoveryServers(ColituRecoverySet recovery)
    {
        var now = DateTimeOffset.UtcNow;
        return recovery.Configs.Select(item => item.Server?.Id ?? "").Where(id => _adaptive.IsPenalized(_networkKey, id, now)).ToList();
    }

    /// <summary>The warm spare behind a recovery server: the next server of the set that did not fail and is not penalized here.</summary>
    private ColituSpareFetch? StartRecoverySpare(ColituRecoverySet recovery, ColituConfigEnvelopeDto current, IReadOnlyCollection<string> failed, CancellationToken token)
    {
        if (!Preferences.WarmSpareEnabled)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var skip = failed
            .Append(current.Server?.Id ?? "")
            .Concat(recovery.Configs.Select(item => item.Server?.Id ?? "").Where(id => _adaptive.IsPenalized(_networkKey, id, now)))
            .ToList();
        if (recovery.NextServer(skip) is not { Server.Id.Length: > 0 } next)
        {
            return null;
        }
        return new ColituSpareFetch(next.Server.Id, SpareFromRecoveryAsync(next, next.Server.Id, token));
    }

    private async Task<ColituSpareServer?> SpareFromRecoveryAsync(ColituConfigEnvelopeDto envelope, string serverId, CancellationToken token)
    {
        try
        {
            return ToSpareServer(await _api.GetRecoveryConfigAsync(envelope, token), serverId, cached: true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LogConnection($"Warm spare settings for recovery server {serverId} not built ({ex.GetType().Name})");
            return null;
        }
    }

    // ── Speed budget of an automatic connect ───────────────────────────────
    /// <summary>One transport: core start plus traffic check.</summary>
    internal static readonly TimeSpan TransportBudget = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan PerServerBudget = TimeSpan.FromSeconds(20);
    /// <summary>How long a server with new, unconfirmed credentials is retried, and how often.</summary>
    internal static readonly TimeSpan CredentialSettleManual = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan CredentialSettleAutomatic = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan CredentialRetryInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(45);
    /// <summary>No further server is started after this (it would end past <see cref="ConnectBudget"/>).</summary>
    private static readonly TimeSpan NextServerDeadline = ConnectBudget - PerServerBudget;

    /// <summary>
    /// A spare that carried traffic is followed within the budget; past it once per connect, so the connect ends on the
    /// proven server instead of failing, and never loops.
    /// </summary>
    internal static bool ShouldFollowSpare(TimeSpan elapsed, bool lateSwapUsed) => elapsed < ConnectBudget || !lateSwapUsed;

    /// <summary>Time for the next server: at most 20 s, at least one transport, within the 45 s of the connect.</summary>
    internal static TimeSpan ServerBudget(TimeSpan elapsed)
    {
        var left = ConnectBudget - elapsed;
        return left > PerServerBudget ? PerServerBudget : left < TransportBudget ? TransportBudget : left;
    }

    /// <summary>
    /// A failure of the server on this network (no transport carried traffic, its settings did not
    /// start), not one of the panel, the account, the sudo password, or a device that is offline.
    /// </summary>
    internal static bool IsServerFailure(Exception ex) =>
        ex is not (OperationCanceledException or ColituApiException or ColituPlanRequiredException or ColituDevicePausedException or ColituSpareServerWins or ColituSudoRequiredException)
        && ex is not ColituConnectException { Offline: true };

    /// <summary>
    /// Asks the panel for fresh connection settings. When the panel cannot be
    /// reached (offline, blocked, down) the last settings received for the same
    /// choice are reused until their offline grace period ends.
    /// In <paramref name="automatic"/> mode <paramref name="server"/> is the ranked node, asked for
    /// with <c>node=</c> (the stored preference stays "best server"); without one the panel
    /// chooses and skips the servers in <paramref name="exclude"/>.
    /// </summary>
    private async Task<ColituVpnConfigResponse> FetchConfigAsync(ColituVpnServer? server, CancellationToken token, bool keepPreference = false,
        bool automatic = false, IReadOnlyCollection<string>? exclude = null)
    {
        var cacheKey = server?.Id ?? "auto";
        var watch = Stopwatch.StartNew();
        // The previous tunnel may just have stopped: never reuse a connection opened over its route.
        ResetDirectConnections();
        try
        {
            // A route is not a node: it is never stored as this device's preferred node.
            if (!keepPreference && server is not { IsMultihop: true })
            {
                await _api.SetPreferredServerAsync(automatic ? null : server?.Id, token);
            }
            if (Rotation == null && server is not { IsMultihop: true })
            {
                // Whether the exit rotates decides the transports; do not connect blind if it is quickly known.
                using var rotationBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
                rotationBudget.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await LoadRotationAsync(rotationBudget.Token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    LogConnection($"Rotation preference not loaded: {ex.GetType().Name}");
                }
            }
            var preferenceMs = watch.ElapsedMilliseconds;
            var config = await _api.GetConfigAsync(server, token,
                    node: automatic ? server?.Id : null,
                    exclude: automatic && server == null ? exclude : null)
                ?? throw new ColituConnectException(Loc.I["err.noServers"]);
            LogConnection($"Panel answered in {watch.ElapsedMilliseconds} ms (preference {preferenceMs} ms, config {watch.ElapsedMilliseconds - preferenceMs} ms)");
            ColituAuthService.Instance.SetDevicePause(null);
            _apiUnreachable = false;
            SaveCachedConfig(cacheKey, config);
            if (automatic && server != null)
            {
                // "Best server" with the panel unreachable later falls back to the last one that answered.
                SaveCachedConfig("auto", config);
            }
            return ForceWhitelistProtocol(RestrictToVlessIfNeeded(config, server), server);
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "MULTIHOP_ROUTE_NOT_FOUND")
        {
            // The route was removed or renamed: learn the current list for the next try.
            LogConnection("Multihop route no longer offered by the panel");
            _ = RefreshServerListQuietlyAsync();
            throw new ColituConnectException(Loc.I["multihop.gone"], ex);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && IsNetworkFailure(ex) && CachedFallback(cacheKey, automatic, exclude) is { } cached)
        {
            _apiUnreachable = ColituRecoverySet.IsApiUnreachable(ex);
            LogConnection($"Panel unreachable after {watch.ElapsedMilliseconds} ms ({ex.GetType().Name}); using cached connection settings for {cached.ServerId ?? cacheKey}");
            return ForceWhitelistProtocol(RestrictToVlessIfNeeded(cached, server), server);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ColituRecoverySet.IsApiUnreachable(ex))
        {
            // Nothing cached to fall back on: the recovery set may take over (see ConnectCoreAsync).
            _apiUnreachable = true;
            throw;
        }
    }

    /// <summary>The cached settings for this choice; in automatic mode also the last "best server" ones, unless that server failed during this connect.</summary>
    private ColituVpnConfigResponse? CachedFallback(string cacheKey, bool automatic, IReadOnlyCollection<string>? exclude)
    {
        if (LoadCachedConfig(cacheKey) is { } cached)
        {
            return cached;
        }
        return automatic && cacheKey != "auto" && LoadCachedConfig("auto") is { } auto
            && (exclude == null || auto.ServerId == null || !exclude.Contains(auto.ServerId, StringComparer.OrdinalIgnoreCase))
            ? auto
            : null;
    }

    /// <summary>
    /// A multihop route and a rotating exit run on VLESS only: the other transports (Hysteria2, Trojan,
    /// Shadowsocks) are dropped from the candidates, and a node without VLESS cannot be used for them.
    /// </summary>
    private ColituVpnConfigResponse RestrictToVlessIfNeeded(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        if (server is not { IsMultihop: true } && !RotationActive)
        {
            return config;
        }
        var restricted = ColituApiClient.RestrictToVless(config);
        if (restricted == null)
        {
            throw new ColituConnectException(Loc.I[server is { IsMultihop: true } ? "multihop.needsVless" : "rotation.needsVless"]);
        }
        if (restricted != config)
        {
            LogConnection($"VLESS only ({(server is { IsMultihop: true } ? "multihop route" : "rotating IP")}): {config.Candidates.Count - restricted.Candidates.Count} other transport(s) skipped");
        }
        return restricted;
    }

    /// <summary>
    /// The whitelist protocol (vless-ws) is forced for the virtual "Beyaz Liste" row and for a whitelist-mode
    /// connection that lands on a whitelist_ok node. Adaptive Connect still decides the server; this only
    /// fixes the protocol. The row has no fallback to other transports; whitelist mode keeps the
    /// normal candidates when the node offers no vless-ws.
    /// </summary>
    private ColituVpnConfigResponse ForceWhitelistProtocol(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        var row = WhitelistSelected && server is { IsMultihop: false }
            && string.Equals(server.Id, _session.SelectedServerId, StringComparison.OrdinalIgnoreCase);
        var mode = !row && _whitelistMode && server is not { IsMultihop: true }
            && FindServer(config.ServerId ?? server?.Id)?.WhitelistOk == true;
        if (!row && !mode)
        {
            // The normal order never holds a whitelist transport.
            return ColituApiClient.WithoutWhitelistProtocols(config);
        }
        // Only whitelist transports, the relay (Reality, L4) before vless-ws; no fallback to the normal ones.
        var restricted = ColituApiClient.RestrictToWhitelist(config);
        if (restricted == null)
        {
            if (row)
            {
                throw new ColituConnectException(Loc.I["err.noServers"]);
            }
            return config;
        }
        LogConnection(row ? "Beyaz Liste: connecting with the whitelist protocol only" : "Whitelist mode: the whitelist protocol is used on this node");
        return restricted;
    }

    internal const string ColituWhitelistProtocol = "vless-ws";

    private async Task RefreshServerListQuietlyAsync()
    {
        try
        {
            await GetServersAsync();
        }
        catch (Exception ex)
        {
            LogConnection($"Server list not refreshed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Keep-alive connections to the panel and the DNS resolvers die when the tunnel goes up or
    /// down (their route changes underneath them); reusing one hangs until its timeout.
    /// </summary>
    private static void ResetDirectConnections()
    {
        ColituAuthService.Instance.ResetConnections();
        ColituNetwork.ResetConnections();
    }

    public async Task DisconnectAsync()
    {
        _userDisconnected = true;
        ColituInsights.Instance.AbandonRecovery();
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            await DisconnectCoreAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task DisconnectCoreAsync()
    {
        await EnsureCoreReadyAsync();
        await StopCoreAsync();
        var proxyResult = await SysProxyHandler.UpdateSysProxy(_config, true);
        LogConnection($"Disconnect proxy restore result={proxyResult}");
        await RestoreProxyPreferenceAsync();
        await RestoreRoutingPreferenceAsync();
        ConnectedAt = null;
        ConnectedServer = null;
        await ReleaseKillSwitchAsync("disconnected by the user");
        SetStatus(ColituVpnStatus.Disconnected);
    }

    /// <summary>Moves an active connection to <paramref name="server"/> (null = best server).</summary>
    public async Task SwitchServerAsync(ColituVpnServer? server)
    {
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            SetSelection(server);
            SetStatus(ColituVpnStatus.Reconnecting);
            await StopCoreAsync();
            await ConnectCoreAsync(server);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task ReconnectAsync()
    {
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            SetStatus(ColituVpnStatus.Reconnecting);
            await StopCoreAsync();
            await ConnectCoreAsync(IsAutoSelection ? null : SelectedServer ?? FindServer(_session.SelectedServerId));
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> TryAutoConnectAsync()
    {
        if (!Preferences.AutoConnectEnabled || GetStatus() is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting
            || ColituAuthService.Instance.DevicePause != null)
        {
            return false;
        }

        var waited = Stopwatch.StartNew();
        while (!NetworkInterface.GetIsNetworkAvailable() || !ColituNetwork.HasDefaultRoute())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(45) || _userDisconnected)
            {
                LogConnection("Auto-connect skipped: no network");
                return false;
            }
            await Task.Delay(1000);
        }

        for (var round = 1; round <= 2; round++)
        {
            try
            {
                await ConnectSavedAsync();
                return Status == ColituVpnStatus.Connected;
            }
            catch (Exception ex)
            {
                LogConnection($"Auto-connect attempt {round} failed: {ex.Message}");
                if (_userDisconnected || round == 2 || ex is ColituDevicePausedException or ColituPlanRequiredException)
                {
                    return false;
                }
                await Task.Delay(TimeSpan.FromSeconds(8));
                if (_userDisconnected || Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting)
                {
                    return false;
                }
            }
        }
        return false;
    }

    public ColituVpnStatus GetStatus() => Status;

    public TimeSpan GetConnectionDuration()
    {
        return Status == ColituVpnStatus.Connected && ConnectedAt != null
            ? DateTimeOffset.Now - ConnectedAt.Value
            : TimeSpan.Zero;
    }

    public ColituVpnServer? GetSelectedServer() => SelectedServer;

    public string? GetLastError() => LastError;

    public void SelectServer(ColituVpnServer server, bool whitelist = false) => SetSelection(server, whitelist);

    public void SelectAuto() => SetSelection(null);

    /// <param name="whitelist">true / false sets the virtual-row flag; null keeps it while the same server stays selected (a switch).</param>
    private void SetSelection(ColituVpnServer? server, bool? whitelist = null)
    {
        SelectedServer = server;
        _session = _session with
        {
            SelectedServerId = server?.Id,
            SelectedWhitelist = server != null && (whitelist ?? (_session.SelectedWhitelist && string.Equals(_session.SelectedServerId, server.Id, StringComparison.OrdinalIgnoreCase))),
            SelectionMode = server == null ? ColituServerSelectionModes.Best : ColituServerSelectionModes.Manual
        };
        SaveState();
    }

    public async Task UpdatePreferencesAsync(ColituVpnPreferences preferences)
    {
        if (preferences.AdBlockEnabled != _session.Preferences.AdBlockEnabled)
        {
            // The user's switch: a pause from dead servers starts over.
            ColituAdBlock.Health.Reset();
        }
        _session = _session with { Preferences = preferences.Normalize() };
        SaveState();

        if (!_session.Preferences.KillSwitchEnabled)
        {
            await ReleaseKillSwitchAsync("kill switch turned off");
        }
        else if (Status == ColituVpnStatus.Connected)
        {
            await ApplyKillSwitchForConnectedTunnelAsync();
        }

        if (_coreReady && Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting))
        {
            await ApplyRuntimePreferencesAsync(_session.Preferences);
        }
    }

    /// <summary>Starts or stops launching Colitu when the user signs in (XDG autostart entry).</summary>
    public async Task SetLaunchAtStartupAsync(bool enabled)
    {
        _config.GuiItem.AutoRun = enabled;
        await ConfigHandler.SaveConfig(_config);
        await AutoStartupHandler.UpdateTask(_config);
    }

    public bool LaunchAtStartup => _config.GuiItem.AutoRun;

    /// <summary>
    /// A crash or forced shutdown while connected leaves the desktop pointing at the
    /// dead local proxy, which cuts the internet. Undo that before anything else.
    /// </summary>
    public async Task RecoverFromPreviousRunAsync()
    {
        // The panel's last good addresses (the kill switch drops lookups through public resolvers).
        ColituPinnedHosts.LoadSaved(Utils.GetConfigPath("colitu-pinned-hosts.json"));
        try
        {
            // Kill switch rules outlive a crash on purpose (fail closed). Take them over:
            // they keep blocking until the user reconnects (which replaces them) or turns
            // protection off (which needs the sudo password to remove them).
            if (ColituKillSwitch.HasLeftoverRules())
            {
                _killSwitch.Adopt();
                KillSwitchRecoveryPending = true;
                LogConnection(KillSwitchApplies
                    ? "Kill switch rules of the previous run are still in place (unclean exit); keeping them until the user reconnects or turns protection off"
                    : "Kill switch rules of the previous run are still in place, but the kill switch is now off; they are removed once the sudo password is entered");
            }

            await EnsureCoreReadyAsync();
            var wasActive = _statusAtLastExit is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting;
            if (!wasActive && _config.SystemProxyItem.SysProxyType != ESysProxyType.ForcedChange)
            {
                return;
            }

            LogConnection($"Recovering after unclean exit (saved status={_session.Status}, proxy={_config.SystemProxyItem.SysProxyType})");
            KillOrphanCoreProcesses();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            if (_config.SystemProxyItem.SysProxyType == ESysProxyType.ForcedChange)
            {
                _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
                await ConfigHandler.SaveConfig(_config);
            }
            await RestoreRoutingPreferenceAsync();
            ConnectedAt = null;
            SetStatus(ColituVpnStatus.Disconnected);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.RecoverFromPreviousRunAsync", ex);
        }
    }

    /// <summary>
    /// True from a start that found the kill switch rules of a crashed run until the user
    /// reconnects or turns protection off. The internet is blocked meanwhile.
    /// </summary>
    public bool KillSwitchRecoveryPending { get; private set; }

    /// <summary>
    /// The crashed run's VPN cores may still run as root (TUN mode starts them through sudo)
    /// and hold the TUN routes. Stops them; needs the sudo password. Best effort.
    /// </summary>
    public async Task StopOrphanRootCoresAsync()
    {
        var password = AppManager.Instance.LinuxSudoPwd;
        if (password.IsNullOrEmpty() || !OperatingSystem.IsLinux())
        {
            return;
        }
        try
        {
            var (code, error) = await ColituKillSwitch.RunAsRootAsync(ColituKillSwitch.BuildStopOrphanCoresScript(Utils.GetBinPath(""), Utils.GetBaseDirectory("bin")), password);
            LogConnection(code == 0 ? "Stopped VPN cores left running as root by the previous run" : $"Stopping orphan root cores failed ({code}): {error.Trim()}");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.StopOrphanRootCoresAsync", ex);
        }
    }

    /// <summary>
    /// "Turn off protection" after a crash: removes the rules the crashed run left (and its
    /// root cores). Needs the sudo password; false when the rules are still in place.
    /// </summary>
    public async Task<bool> RemoveLeftoverKillSwitchAsync()
    {
        if (Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting))
        {
            await StopOrphanRootCoresAsync();
        }
        await _connectionLock.WaitAsync();
        try
        {
            _userDisconnected = true;
            var released = await ReleaseKillSwitchAsync("turned off after an unclean exit");
            SetStatus(ColituVpnStatus.Disconnected);
            return released;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// The session is ending (SIGTERM/SIGHUP on logout or shutdown): stop the core and
    /// hand the system proxy back, otherwise the next login starts with the desktop
    /// pointing at a dead local proxy until Colitu runs again. Blocks for at most a few seconds.
    /// </summary>
    public void CleanupForSessionEnd()
    {
        try
        {
            // Without this the watchdog sees the stopped core as a dropped tunnel and starts
            // reconnecting (proxy, TUN) while the session is ending.
            _userDisconnected = true;
            _watchdog?.Dispose();
            _watchdog = null;
            _connectCts?.Cancel();
            SetStatus(ColituVpnStatus.Disconnected);
            Task.Run(async () =>
            {
                await StopCoreAsync();
                await SysProxyHandler.UpdateSysProxy(_config, true);
                await RestoreProxyPreferenceAsync();
            }).Wait(TimeSpan.FromSeconds(5));
            _killSwitch.Release();
            LogConnection("Session ending: core stopped and system proxy restored");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.CleanupForSessionEnd", ex);
        }
    }

    /// <summary>Stops the tunnel on sign-out and forgets cached connection settings.</summary>
    public async Task ForgetAccountAsync()
    {
        // Also after a failed connect (Error): the kill switch may still hold the internet closed.
        if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting || KillSwitchEngaged)
        {
            await DisconnectAsync();
        }
        try
        {
            if (File.Exists(ConfigCachePath())) File.Delete(ConfigCachePath());
        }
        catch
        {
            // Best effort.
        }
        DeleteRecoverySet();
        // The ping targets are this account's server addresses.
        AppManager.Instance.PingRouteTargets = [];
        _session = _session with { RecoveryAttemptAt = null, RecoveryAttemptUser = null, AdaptiveConnect3Remote = null, MeasureTargets = null, MeasureRuns = null };
        ColituAdaptiveConnect3.SetRemote(false);
        try
        {
            // The imported profiles hold this account's server credentials in plain text
            // (v2rayN database); the encrypted cache above is pointless if they stay.
            await ConfigHandler.RemoveServersViaSubid(_config, ColituSubId, false);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ForgetAccount profiles", ex);
        }
        AppManager.Instance.LinuxSudoPwd = "";
        _lastServers = [];
        _multihopRoutes = [];
        _pings.Clear();
        _reachability.Clear();
        Rotation = null;
        SelectedServer = null;
        ConnectedServer = null;
    }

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

    private async Task WatchdogTickAsync()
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
        if (!CoreManager.Instance.IsCoreRunning)
        {
            LogConnection("VPN core stopped unexpectedly; reconnecting");
            await OnTunnelLostAsync("core_crash");
            return;
        }
        // In TUN mode with Xray the adapter belongs to a separate root sing-box. If only that
        // one dies, the local SOCKS probe below still passes while apps bypass the tunnel.
        if (CoreManager.Instance.PreCoreExited)
        {
            LogConnection("TUN core stopped unexpectedly; reconnecting");
            await OnTunnelLostAsync("core_crash");
            return;
        }

        await WatchTrafficAsync(Environment.TickCount64);
    }

    private bool _offlineLogged;

    private bool CanWatch() => Status == ColituVpnStatus.Connected && _connectionLock.CurrentCount > 0 && !_autoReconnecting && !_userDisconnected;

    private async Task OnWatchHealthyAsync(long now)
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
        var answered = await ColituAdBlock.AnyServerAnswersAsync(ColituAdBlockDohServers, port, credentials, TimeSpan.FromSeconds(6));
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
        _ = ReconnectAsync();
    }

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
    private async Task WatchTrafficAsync(long now)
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
    private static async Task<bool> InternetReachableDirectAsync()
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

    /// <param name="dropReason">Why the tunnel was lost (a <see cref="ColituAcSpec.Reasons"/> name), for the drop event.</param>
    private async Task OnTunnelLostAsync(string dropReason = "other")
    {
        if (!_userDisconnected)
        {
            NoteDrop(dropReason);
        }
        if (KillSwitchApplies && await EngageKillSwitchAsync("tunnel lost"))
        {
            Notice?.Invoke("info.killSwitch");
        }
        await AutoReconnectAsync();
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
        if (Status != ColituVpnStatus.Connected || _autoReconnecting)
        {
            return;
        }
        var (checkPort, checkCredentials) = TunnelCheckTarget();
        var probe = await ProbeThroughLocalProxyAsync(checkPort, credentials: checkCredentials);
        if (!probe.Success)
        {
            LogConnection($"Tunnel check after resume failed: {probe.Detail}");
            await OnTunnelLostAsync(ColituAcSpec.ResumeReason);
        }
    }

    private async Task AutoReconnectAsync()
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
                    Notice?.Invoke("info.reconnected");
                    if (Status == ColituVpnStatus.Connected)
                    {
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
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 3));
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

            // With the kill switch holding the connection closed, keep retrying in
            // the background so the internet returns as soon as the VPN can. "Best server" moves
            // on each time: the servers that failed are penalized on this network and rank last
            // (the oldest penalty first), so the retries walk down the list instead of hitting
            // the same node every 20 s. A server the user picked stays the target.
            while (!_userDisconnected && _killSwitch.IsEngaged && Status == ColituVpnStatus.Error && ColituAuthService.Instance.DevicePause == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                if (_userDisconnected || !_killSwitch.IsEngaged || Status != ColituVpnStatus.Error || _connectionLock.CurrentCount == 0)
                {
                    continue;
                }
                try
                {
                    await ReconnectAsync();
                    Notice?.Invoke("info.reconnected");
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

    // ── Telemetry events (POST /client/ac-events): the counters and the events share these hooks ──
    /// <summary>The panel's node id of a server (lower-case UUID); null for a multihop route (its id is not a node).</summary>
    private static string? NodeIdOf(ColituVpnServer? server) =>
        server is { IsMultihop: false } ? ColituAcSpec.NodeId(server.Id) : null;

    /// <summary>The tunnel was lost without the user asking: one counter and one drop event per outage.</summary>
    /// <summary>
    /// The active transport died mid-session: a drop right after the connect, or a second one within
    /// 15 minutes, demotes it on this server and network for 30 minutes (see <see cref="ColituFlapGuard"/>).
    /// True when it is demoted now.
    /// </summary>
    private bool NoteFlap(string why)
    {
        var connectedFor = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.MaxValue;
        if (!_flaps.Drop(_networkKey, ConnectedServer?.Id, _activeTransport, connectedFor, DateTimeOffset.UtcNow))
        {
            return false;
        }
        LogConnection($"{_activeTransport} on {ConnectedServer?.Id} dropped {(connectedFor == TimeSpan.MaxValue ? "" : $"{(int)connectedFor.TotalSeconds} s after connecting ")}({why}): it goes last on this network for 30 minutes");
        return true;
    }

    private void NoteDrop(string reason)
    {
        _lastDropReason = reason;
        if (!ColituInsights.Instance.UnexpectedDisconnect())
        {
            return;
        }
        var minutes = ConnectedAt is { } at ? (int)Math.Max(0, (DateTimeOffset.Now - at).TotalMinutes) : 0;
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "drop",
            NodeId = NodeIdOf(ConnectedServer),
            Protocol = _activeTransport,
            Reason = reason,
            Minutes = minutes
        });
    }

    /// <summary>
    /// A recovery starts unless one is already open (that one keeps its clock and its reason). Nothing is
    /// counted here: recoveries are counted when they end (<see cref="CompleteRecovery"/>).
    /// </summary>
    private void StartRecovery(string? failureText, string? reason = null)
    {
        if (!ColituInsights.Instance.BeginRecovery())
        {
            return;
        }
        _recNode = NodeIdOf(ConnectedServer);
        _recProtocol = _activeTransport;
        _recReason = reason ?? (failureText != null ? ColituAcSpec.ReasonOfText(failureText) : _lastDropReason ?? "other");
        _recDetectMs = _lastDetectMs;
    }

    /// <summary>The recovery ended (working again, or given up): recovery counters, recovery_ms and the recovery event.</summary>
    private void CompleteRecovery(bool success, bool spare = false)
    {
        var elapsed = ColituInsights.Instance.EndRecovery(success);
        if (elapsed == null)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "recovery",
            NodeId = _recNode ?? NodeIdOf(ConnectedServer),
            Protocol = _recProtocol,
            ToProtocol = _activeTransport,
            Outcome = success ? "ok" : "fail",
            Reason = _recReason,
            Ms = ColituAcSpec.ClampMs(elapsed),
            DetectMs = _recDetectMs,
            Spare = spare
        });
        _recNode = _recProtocol = null;
        _recDetectMs = null;
    }

    /// <summary>The tunnel is back after a recovery: recovery_ms, and a protocol switch when another transport carries it now.</summary>
    private void FinishRecovery(string? transportBefore)
    {
        CompleteRecovery(true);
        if (transportBefore != null && _activeTransport != null
            && !string.Equals(transportBefore, _activeTransport, StringComparison.OrdinalIgnoreCase))
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, true);
        }
    }

    private void NoteProtocolSwitch(string? from, string? to, bool success)
    {
        var flap = ColituInsights.Instance.ProtocolSwitch(from, to, success, DateTimeOffset.UtcNow);
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "switch",
            Protocol = from,
            ToProtocol = to,
            Outcome = success ? "ok" : "fail",
            Flap = flap
        });
    }

    /// <summary>
    /// One event per connection attempt, of any mode: the manual pick of a server too.
    /// first_try: the first server of the first round carried traffic (its primary or its warm spare), no fallback.
    /// </summary>
    private void EmitConnectEvent(bool success, long ms, bool automatic, ColituVpnServer? target, Exception? failure)
    {
        var reason = failure == null ? null : ColituAcSpec.ReasonOf(failure);
        if (reason == "other" && failure is ColituConnectException { InnerException: null })
        {
            // Every transport answered nothing: the only thing known is that no traffic came back.
            reason = "timeout";
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "connect",
            NodeId = (success ? NodeIdOf(ConnectedServer) : null) ?? _attemptNodeId ?? NodeIdOf(target),
            Protocol = success ? _activeTransport : _attemptProtocol,
            Outcome = success ? "ok" : "fail",
            Reason = reason,
            Ms = ColituAcSpec.ClampMs(ms),
            FirstTry = success && !_connectFallback,
            Mode = automatic ? "auto" : "manual",
            Engine = automatic ? _attemptEngine : null,
            // Dropped by the queue unless the panel set features.fp_events.
            Fingerprint = success
                ? (_activeFingerprint is { } active && string.Equals(active.Protocol, _activeTransport, StringComparison.OrdinalIgnoreCase) ? active.Fingerprint : null)
                : _attemptFingerprint
        });
    }

    /// <summary>Automatic mode's choice against the best measured candidate (once per automatic connect).</summary>
    private void EmitChoiceEvent(IReadOnlyList<ColituVpnServer> ranked)
    {
        if (ColituAdaptiveConnect.ChoiceOf(ranked, _pings, _networkKey, DateTimeOffset.UtcNow) is not { } choice)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "choice",
            NodeId = choice.ChosenId,
            Ms = choice.ChosenMs,
            BestNodeId = choice.BestId,
            BestMs = choice.BestMs,
            Mode = "auto"
        });
    }

    /// <summary>The panel's network token (empty when none), for the events.</summary>
    internal string InsightNetworkToken => CurrentNetworkToken() ?? "";

    /// <summary>wifi, ethernet, cellular, other.</summary>
    internal string InsightNetworkType => ColituAcSpec.NetworkType(_linkKind ?? ColituNetwork.LinkKind());

    // ── Kill switch ────────────────────────────────────────────────────────
    /// <summary>True while the kill switch is blocking traffic outside the VPN.</summary>
    public bool KillSwitchEngaged => _killSwitch.IsEngaged;

    /// <summary>
    /// On Linux the switch is a set of nftables rules installed with the sudo
    /// password, which only TUN mode asks for; in TUN mode it stays on for the
    /// whole session and closes any gap if the tunnel drops.
    /// </summary>
    public bool KillSwitchApplies => Preferences is { KillSwitchEnabled: true, IsTunMode: true };

    /// <summary>A connect failed with the kill switch on: the internet stays closed until a retry connects or the user disconnects.</summary>
    private volatile bool _killSwitchHeldAfterFailure;

    /// <summary>The internet stays blocked because a connect failed (fail-closed).</summary>
    public bool KillSwitchHeldAfterFailure => _killSwitchHeldAfterFailure && _killSwitch.IsEngaged && Status == ColituVpnStatus.Error;

    /// <summary>
    /// Fail-closed: whether a failed connect releases an engaged kill switch. Only when there is
    /// nothing to reconnect to (device paused, no plan) or the kill switch does not apply (off, or
    /// proxy mode).
    /// </summary>
    internal static bool ReleaseKillSwitchAfterFailure(bool killSwitchApplies, bool devicePaused, bool planError)
        => !killSwitchApplies || devicePaused || planError;

    private async Task ApplyKillSwitchForConnectedTunnelAsync()
    {
        if (KillSwitchApplies)
        {
            await EngageKillSwitchAsync("TUN session");
        }
        else
        {
            await ReleaseKillSwitchAsync("tunnel is up");
        }
    }

    private async Task<bool> EngageKillSwitchAsync(string reason)
    {
        try
        {
            // Re-applied on every engage so a new server or a moved panel address is let through.
            // The panel is dialled by its pinned addresses (the rules drop DNS to public upstream
            // resolvers); refreshed here, the last good ones stay when the lookup fails.
            // Every API base and list URL of the signed endpoint list: failover must never hit the kill switch.
            var apiUris = ColituAuthService.Instance.PinnedUrls()
                .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null)
                .OfType<Uri>().ToList();
            var apiHosts = apiUris.Select(uri => uri.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await ColituPinnedHosts.RefreshAsync(apiHosts);
            var api = await PinnedAndResolvedAsync(apiHosts);
            // The app's DoH resolvers (ColituNetwork, pinned) and the cores' direct/bootstrap DNS
            // (EnsureCoreReadyAsync). 8.8.8.8 also serves as the foreign reference of the offline
            // check (DirectReferences), which needs TCP 443 only.
            var dohHosts = ColituNetwork.DohEndpoints.Select(url => new Uri(url).Host).ToList();
            var resolvers = await PinnedAndResolvedAsync(dohHosts);
            resolvers.AddRange(new[] { "1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4" }.Select(IPAddress.Parse));
            var allowed = new ColituKillSwitch.Allowance
            {
                // Everything else resolved so far: the VPN servers and their latency probe hosts.
                Servers = ColituNetwork.KnownAddresses(apiHosts.Concat(dohHosts)),
                Api = api,
                ApiPorts = apiUris.Select(uri => uri.Port).Distinct().ToList(),
                Resolvers = resolvers,
                // Plain DNS of the physical interface, app only: server names when DoH is blocked (China).
                AdapterResolvers = ColituNetwork.AdapterDnsServers(),
                // ColituGecko: the entries gecko-client dials (its process is the app's uid), only for a Gecko-only connection.
                Gecko = await GeckoKillSwitchEntriesAsync()
            };
            await _killSwitch.EngageAsync(allowed, ColituSplitTunnel.KillSwitchBypassNetworks(Preferences), Preferences.KillSwitchAllowLan);
            LogConnection($"Kill switch engaged ({reason}), {allowed.Servers.Count} server, {api.Distinct().Count()} API and {resolvers.Distinct().Count()} resolver and {allowed.AdapterResolvers.Count} adapter DNS addresses allowed");
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch could not be engaged: {ex.Message}");
            Notice?.Invoke("err.killSwitch");
            return false;
        }
    }

    /// <summary>The pinned addresses of <paramref name="hosts"/> plus a fresh lookup of each.</summary>
    private static async Task<List<IPAddress>> PinnedAndResolvedAsync(IEnumerable<string> hosts)
    {
        var addresses = new List<IPAddress>();
        foreach (var host in hosts)
        {
            addresses.AddRange(ColituPinnedHosts.AddressesOf(host));
            if (await ColituNetwork.ResolveServerAsync(host) is { } address)
            {
                addresses.Add(address);
            }
        }
        return addresses;
    }

    /// <summary>False when the rules are still in place (no sudo password yet, or nft failed).</summary>
    private async Task<bool> ReleaseKillSwitchAsync(string reason)
    {
        if (!_killSwitch.IsEngaged)
        {
            return true;
        }
        if (!await _killSwitch.ReleaseAsync())
        {
            LogConnection($"Kill switch could not be released ({reason}); it keeps blocking");
            return false;
        }
        KillSwitchRecoveryPending = false;
        _killSwitchHeldAfterFailure = false;
        LogConnection($"Kill switch released ({reason})");
        return true;
    }

    /// <summary>True when the kill switch blocks and removing it needs the sudo password first.</summary>
    public bool KillSwitchNeedsPasswordToRelease => _killSwitch.IsEngaged && AppManager.Instance.LinuxSudoPwd.IsNullOrEmpty();

    // ── Cached connection settings (encrypted: they carry credentials) ─────
    private void SaveCachedConfig(string key, ColituVpnConfigResponse config)
    {
        try
        {
            var cache = ReadConfigCache();
            cache[key] = config;
            var json = JsonSerializer.SerializeToUtf8Bytes(cache, _jsonOptions);
            ColituHardening.WritePrivateFile(ConfigCachePath(), ColituHardening.ProtectBytes(json));
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.SaveCachedConfig", ex);
        }
    }

    private ColituVpnConfigResponse? LoadCachedConfig(string key)
    {
        var cache = ReadConfigCache();
        return cache.TryGetValue(key, out var config)
            && config.OfflineGraceUntil is { } grace && grace > DateTimeOffset.UtcNow
            && config.Candidates.Count > 0
            ? config
            : null;
    }

    private Dictionary<string, ColituVpnConfigResponse> ReadConfigCache()
    {
        try
        {
            if (!File.Exists(ConfigCachePath())) return [];
            var bytes = ColituHardening.UnprotectBytes(File.ReadAllBytes(ConfigCachePath()));
            return JsonSerializer.Deserialize<Dictionary<string, ColituVpnConfigResponse>>(bytes, _jsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string ConfigCachePath() => ColituHardening.UserConfigPath("colitu-config-cache.bin");

    internal static bool IsPlanError(ColituApiException ex) => ex.ErrorCode is "ENTITLEMENT_INACTIVE" or "ENTITLEMENT_EXPIRED";

    internal static bool IsNetworkFailure(Exception ex)
    {
        return ex switch
        {
            HttpRequestException or TaskCanceledException or TimeoutException => true,
            ColituApiException api => (int)api.StatusCode >= 500 || api.ErrorCode is "REFRESH_FAILED",
            _ => ex.InnerException != null && IsNetworkFailure(ex.InnerException)
        };
    }

    private async Task EnsureCoreReadyAsync()
    {
        if (_coreReady) return;
        await ConfigHandler.InitBuiltinDNS(_config);
        await ConfigHandler.InitBuiltinFullConfigTemplate(_config);
        await ProfileExManager.Instance.Init();
        await CoreManager.Instance.Init(_config, UpdateCoreMessageAsync);
        // v2rayN's built-in resolvers are Chinese; use global ones for the bootstrap of the encrypted DNS.
        _config.SimpleDNSItem ??= new SimpleDNSItem();
        _config.SimpleDNSItem.DirectDNS = "1.1.1.1,8.8.8.8";
        _config.SimpleDNSItem.BootstrapDNS = "1.1.1.1,8.8.8.8";
        // No hosts overrides: they only add DNS rules that sing-box 1.14 rejects without extra evaluate steps.
        _config.SimpleDNSItem.AddCommonHosts = false;
        _config.SimpleDNSItem.UseSystemHosts = false;
        _config.SimpleDNSItem.Hosts = "";
        // Info level makes the cores print every DNS lookup and connection (the user's browsing);
        // warnings and errors still show why the tunnel failed. No access log either.
        _config.CoreBasicItem.Loglevel = "warning";
        _config.CoreBasicItem.LogEnabled = false;
        // The local proxy has no password: it stays on 127.0.0.1, whatever an old or edited
        // settings file says (v2rayN's "allow LAN" would open it to everyone on the network).
        foreach (var inbound in _config.Inbound ?? [])
        {
            inbound.AllowLANConn = false;
        }
        // Hysteria2 is not an Xray protocol; it runs on the bundled sing-box core. The ColituGecko profile
        // (a SOCKS outbound to gecko-client, TCP and UDP) runs on sing-box too.
        _config.CoreTypeItem =
        [
            new CoreTypeItem { ConfigType = EConfigType.Hysteria2, CoreType = ECoreType.sing_box },
            new CoreTypeItem { ConfigType = EConfigType.SOCKS, CoreType = ECoreType.sing_box }
        ];
        // Port hopping (mport on the panel's hysteria2:// links): a new UDP port every 30 s, so a
        // mobile network that throttles one long-lived UDP flow never sees one. Both cores ignore
        // values under 5 s; a stale value from an old settings file must not slow or break the hops.
        _config.HysteriaItem ??= new HysteriaItem();
        _config.HysteriaItem.HopInterval = Global.Hysteria2DefaultHopInt;
        _coreReady = true;
    }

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

    private async Task PrepareConnectionModeAsync(string? serverCountry)
    {
        EnsureSudoForTun();
        var preferences = _session.Preferences.Normalize();
        await ApplyRuntimePreferencesAsync(preferences);
        await EnsureColituRoutingAsync(preferences, serverCountry);

        if (!_config.TunModeItem.EnableTun && _config.SystemProxyItem.SysProxyType != ESysProxyType.ForcedChange)
        {
            _restoreSysProxyType ??= _config.SystemProxyItem.SysProxyType;
            _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedChange;
            if (_config.SystemProxyItem.SystemProxyAdvancedProtocol.IsNullOrEmpty())
            {
                _config.SystemProxyItem.SystemProxyAdvancedProtocol = string.Empty;
            }
            await ConfigHandler.SaveConfig(_config);
            LogConnection($"System proxy mode forced for Colitu connection. Previous={_restoreSysProxyType}");
        }
    }

    private async Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences)
    {
        preferences = preferences.Normalize();
        var tun = preferences.IsTunMode;
        _config.TunModeItem.EnableTun = tun;
        _config.TunModeItem.AutoRoute = tun;
        // Strict route keeps the system resolver and other traffic from leaving next to the
        // tunnel. The kill switch's nftables rules work at another layer and do not conflict.
        _config.TunModeItem.StrictRoute = tun;

        // Domain rules (split tunneling) need the name of each connection: sniff it.
        if ((preferences.DnsLeakProtectionEnabled || preferences.SplitTunnelDomains is { Count: > 0 }) && _config.Inbound.Count > 0)
        {
            _config.Inbound.First().SniffingEnabled = true;
        }

        // Proxy mode, sites that bypass the VPN: the desktop connects to them directly too.
        if (OperatingSystem.IsLinux())
        {
            _config.SystemProxyItem.SystemProxyExceptions = ColituSplitTunnel.BuildProxyExceptions(Global.SystemProxyExceptionsLinux, preferences);
        }

        // Ad blocking: lookups go to Colitu's AdGuard Home servers (DoH through the tunnel), which
        // answer 0.0.0.0 for ad and tracker domains. In TUN mode that already stops the apps; in
        // proxy mode the browser hands the domain to the core, so the core resolves it first
        // (IPIfNonMatch) and the 0.0.0.0 rule in BuildColituRoutingRules drops the connection.
        // IPIfNonMatch is also what sends a domain the Russian rules do not name out directly
        // when its address is in Russia (as on iOS and Android).
        _config.SimpleDNSItem ??= new SimpleDNSItem();
        _config.SimpleDNSItem.RemoteDNS = AdBlockActive(preferences)
            ? string.Join(",", ColituAdBlockDohServers)
            : Global.DomainRemoteDNSAddress.First();
        _config.RoutingBasicItem.DomainStrategy = Global.IPIfNonMatch;

        await ConfigHandler.SaveConfig(_config);
    }

    /// <summary>
    /// Colitu's ad-blocking DNS servers, tried in order (<see cref="ColituAdBlock"/>): the panel's
    /// list from the bootstrap, else the one embedded by the package build. None: the switch is hidden.
    /// </summary>
    internal static string[] ColituAdBlockDohServers => ColituAdBlock.Servers;

    internal static bool AdBlockAvailable => ColituAdBlock.Available;

    /// <summary>The core resolves through the ad-blocking servers: switched on, a list, and not paused because they stopped answering.</summary>
    internal static bool AdBlockActive(ColituVpnPreferences preferences) =>
        preferences.AdBlockEnabled && AdBlockAvailable && !ColituAdBlock.Health.Paused;

    /// <summary>Ad blocking is on but paused: its servers stopped answering and normal DNS is in use.</summary>
    public static bool AdBlockPaused(ColituVpnPreferences preferences) =>
        preferences.AdBlockEnabled && AdBlockAvailable && ColituAdBlock.Health.Paused;

    internal static string[] ParseAdBlockDohServers(string? value) => ColituAdBlock.Parse(value);

    /// <summary>Whether a node (by its probe host) runs one of <see cref="ColituAdBlockDohServers"/>; the server list tags it.</summary>
    internal static bool HostsAdBlockDns(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && ColituAdBlockDohServers.Any(url => string.Equals(new Uri(url).Host, host.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task EnsureColituRoutingAsync(ColituVpnPreferences preferences, string? serverCountry)
    {
        preferences = preferences.Normalize();
        await ConfigHandler.InitBuiltinRouting(_config);
        var items = await AppManager.Instance.RoutingItems() ?? [];
        var activeRouting = items.FirstOrDefault(item => item.IsActive);
        var routing = items.FirstOrDefault(item => string.Equals(item.Remarks, ColituRoutingRemarks, StringComparison.OrdinalIgnoreCase));
        var rules = BuildColituRoutingRules(preferences, serverCountry);

        routing ??= new RoutingItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Remarks = ColituRoutingRemarks,
            Url = string.Empty,
            Sort = items.Count + 1,
            Enabled = true
        };

        routing.RuleSet = JsonSerializer.Serialize(rules, _jsonOptions);
        routing.RuleNum = rules.Count;
        routing.DomainStrategy = _config.RoutingBasicItem.DomainStrategy;
        routing.DomainStrategy4Singbox = _config.RoutingBasicItem.DomainStrategy4Singbox;
        await SQLiteHelper.Instance.ReplaceAsync(routing);

        if (activeRouting != null
            && activeRouting.Id != routing.Id
            && _session.Preferences.PreviousRoutingId.IsNullOrEmpty())
        {
            _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = activeRouting.Id } };
            SaveState();
        }

        await ConfigHandler.SetDefaultRouting(_config, routing);
        LogConnection(preferences.PrivacyModeEnabled
            ? "Routing profile applied: DNS protection, privacy mode (everything but Russian sites through the VPN), Russian sites direct"
            : "Routing profile applied: DNS protection, Russian sites direct");
    }

    /// <summary>
    /// Russian destinations ALWAYS leave directly from the device, never through the tunnel (owner
    /// decision 2026-11-20): in every mode, for every server (also one in Russia), in the split-tunnel
    /// "include" mode too, whatever the settings. Privacy mode only governs the rest of the traffic.
    /// The nodes refuse Russian destinations as well.
    /// </summary>
    internal static bool RussianSitesDirect() => true;

    /// <summary>Domain matchers of the Russian direct rule: the geosite list plus the suffixes the nodes refuse too.</summary>
    internal static readonly string[] RussianDirectDomains =
    [
        "geosite:category-ru",
        "domain:ru", "domain:su", "domain:xn--p1ai", "domain:xn--d1acj3b", "domain:xn--80asehdb",
        "domain:moscow", "domain:tatar",
        "domain:vk.com", "domain:vk.me", "domain:vkontakte.com", "domain:userapi.com", "domain:vk-cdn.net",
        "domain:vkuser.net", "domain:mycdn.me",
        "domain:yandex.com", "domain:yandex.net", "domain:yastatic.net", "domain:yandex.by", "domain:yandex.kz",
        "domain:ya.cc", "domain:ok.me", "domain:odnoklassniki.com", "domain:tinkoff.com", "domain:tbank.com",
    ];

    internal static List<RulesItem> BuildColituRoutingRules(ColituVpnPreferences preferences, string? serverCountry = null)
    {
        preferences = preferences.Normalize();
        var ruDirect = RussianSitesDirect();
        var rules = new List<RulesItem>();

        rules.Add(new RulesItem
        {
            Id = "colitu-dns-protection",
            Remarks = "DNS leak protection",
            OutboundTag = Global.ProxyTag,
            Port = "53",
            Network = "tcp,udp",
            Enabled = preferences.DnsLeakProtectionEnabled
        });

        rules.Add(new RulesItem
        {
            Id = "colitu-ad-block",
            Remarks = "Ad blocking: domains Colitu DNS answers with 0.0.0.0",
            OutboundTag = Global.BlockTag,
            Ip = ["0.0.0.0/32", "::/128"],
            Enabled = AdBlockActive(preferences)
        });

        // The local network (printers, NAS, another PC, the router page) never goes to the server,
        // which cannot reach it: in TUN mode the adapter took it and the connection hung. After the
        // DNS rule, so a resolver on the LAN still gets no names. The kill switch always lets it out.
        rules.Add(new RulesItem
        {
            Id = LanDirectRuleId,
            Remarks = "Local network direct",
            OutboundTag = Global.DirectTag,
            Ip = ["geoip:private"],
            Enabled = true
        });

        // Russian destinations ALWAYS go out directly, as on iOS and Android: banks, Gosuslugi,
        // Wildberries, ... refuse connections from a foreign IP, and the nodes refuse them too. In
        // every mode, for every server, and ahead of the user's split-tunnel lists and every proxy rule.
        // Xray reads these from bin/geo*.dat (XRAY_LOCATION_ASSET), sing-box from bin/srss/*.srs
        // (shipped by scripts/package-linux.sh; GitHub, where sing-box would fetch them, is blocked in Russia).
        rules.Add(new RulesItem
        {
            Id = "colitu-ru-direct-domain",
            Remarks = "Russian sites direct",
            OutboundTag = Global.DirectTag,
            Domain = [.. RussianDirectDomains],
            Enabled = ruDirect
        });

        rules.Add(new RulesItem
        {
            Id = "colitu-ru-direct-ip",
            Remarks = "Russian IPs direct",
            OutboundTag = Global.DirectTag,
            Ip = ["geoip:ru"],
            Enabled = ruDirect
        });

        // The user's split tunneling comes after: Russian destinations are decided above.
        rules.AddRange(ColituSplitTunnel.BuildRules(preferences));

        if (ColituSplitTunnel.BuildCatchAllRule(preferences) is { } rest)
        {
            rules.Add(rest);
        }

        return rules;
    }

    /// <summary>
    /// TUN mode runs the core as root through sudo: the cores must come from a root-owned install
    /// folder (a portable copy or the user's data folder is refused), and the password must be known.
    /// </summary>
    private void EnsureSudoForTun()
    {
        if (!Preferences.IsTunMode)
        {
            return;
        }
        if (TunCoreProblem() is { } problem)
        {
            LogConnection($"TUN refused: the VPN core cannot be run as root safely ({problem})");
            throw new ColituTunUnsafeException();
        }
        if (AppManager.Instance.LinuxSudoPwd.IsNullOrEmpty())
        {
            throw new ColituSudoRequiredException();
        }
    }

    /// <summary>
    /// Why the cores TUN mode starts as root (sing-box, Xray) can't be: null when each existing one has a
    /// root-owned, not group/other-writable copy in the install folder (see <see cref="RootCoreGuard"/>).
    /// </summary>
    internal static string? TunCoreProblem()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }
        foreach (var type in new[] { ECoreType.sing_box, ECoreType.Xray })
        {
            var file = CoreInfoManager.Instance.GetCoreExecFile(CoreInfoManager.Instance.GetCoreInfo(type), out _);
            if (file.IsNullOrEmpty())
            {
                continue;
            }
            if (RootCoreGuard.ResolveForRoot(file, out var reason) == null)
            {
                return reason;
            }
        }
        // sudo starts the cores through the root-owned launcher that checks their config.
        return RootCoreGuard.ResolveLauncher(out var launcherReason) == null ? launcherReason : null;
    }

    /// <summary>True when connecting now would ask for the sudo password first (not when TUN is refused anyway).</summary>
    public bool NeedsSudoPassword => Preferences.IsTunMode && AppManager.Instance.LinuxSudoPwd.IsNullOrEmpty() && TunCoreProblem() == null;

    private async Task RestoreProxyPreferenceAsync()
    {
        if (_restoreSysProxyType == null) return;
        _config.SystemProxyItem.SysProxyType = _restoreSysProxyType.Value;
        _restoreSysProxyType = null;
        await ConfigHandler.SaveConfig(_config);
    }

    private async Task RestoreRoutingPreferenceAsync()
    {
        var previousRoutingId = _session.Preferences.PreviousRoutingId;
        if (previousRoutingId.IsNullOrEmpty()) return;

        var previous = await AppManager.Instance.GetRoutingItem(previousRoutingId);
        if (previous != null)
        {
            await ConfigHandler.SetDefaultRouting(_config, previous);
        }

        _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = null } };
        SaveState();
    }

    private async Task ReloadCoreAsync(CancellationToken token = default)
    {
        var profileItem = await ConfigHandler.GetDefaultServer(_config);
        if (profileItem == null)
        {
            throw new InvalidOperationException("No v2rayN profile is selected.");
        }

        // Send through the physical interface, never through another VPN's tunnel.
        _config.CoreBasicItem.BindInterface = ColituNetwork.PhysicalInterfaceName();
        // TUN mode: the ping rule names this exe only from a root-owned install, and the local
        // SOCKS/HTTP port asks for a per-run account (other programs and users on this computer
        // cannot use the tunnel through it). Proxy mode keeps the port open on 127.0.0.1: desktop
        // proxy settings carry no credentials.
        var tun = _config.TunModeItem.EnableTun;
        AppManager.Instance.PingRouteAppPath = tun ? TrustedAppPath.Value : null;
        AppManager.Instance.LocalInboundAuth = tun;
        if (tun)
        {
            LogConnection(AppManager.Instance.PingRouteAppPath == null
                ? "Ping route not added: the app is not in a root-owned install folder; pings rely on the interface binding"
                : $"Ping route: {AppManager.Instance.PingRouteTargets.Count} probe address(es)");
        }
        LogConnection($"Building core config for profile={profileItem.IndexId}, type={profileItem.ConfigType}, outbound interface={_config.CoreBasicItem.BindInterface ?? "auto"}");
        var allResult = await CoreConfigContextBuilder.BuildAll(_config, profileItem);
        if (!allResult.Success)
        {
            var errors = allResult.CombinedValidatorResult.Errors;
            throw new InvalidOperationException(errors.Count > 0 ? string.Join(Environment.NewLine, errors) : "Core config validation failed.");
        }

        var mainContext = allResult.MainResult.Context;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(mainContext.RunCoreType);
        var coreExe = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var coreMsg);
        var configPath = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        LogConnection($"Core config path={configPath}");
        LogConnection(coreExe.IsNotEmpty()
            ? $"Core exe path={coreExe}"
            : $"Core exe missing: {coreMsg}");

        if (coreExe.IsNullOrEmpty())
        {
            throw new InvalidOperationException(coreMsg.IsNotEmpty() ? coreMsg : "Xray/sing-box core executable was not found.");
        }

        await EnsureLocalPortsFreeAsync();
        // Set again by the warm spare when this config gets one.
        _verifyInbound = null;
        _spareVerifyInbound = null;
        _checkInbound = null;
        _checkIndexId = profileItem.IndexId;
        PrepareGeckoForCoreStart(profileItem);
        await CoreManager.Instance.LoadCore(mainContext, allResult.PreSocksResult?.Context);

        // The core needs a moment to load its geo data, longer on the first run
        // while antivirus scans the binary: wait for the local port, not a fixed delay.
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        var started = Stopwatch.StartNew();
        var listening = false;
        while (started.Elapsed < TimeSpan.FromSeconds(12))
        {
            await Task.Delay(250, token);
            if (!CoreManager.Instance.IsCoreRunning)
            {
                throw new InvalidOperationException(_lastCoreMessage.IsNotEmpty()
                    ? $"VPN core failed to start: {_lastCoreMessage}"
                    : $"VPN core failed to start. Check core executable and config path: {coreExe}, {configPath}");
            }
            if (await IsLocalPortOpenAsync(Global.Loopback, socksPort))
            {
                listening = true;
                break;
            }
        }
        LogConnection($"Core ready check: listening={listening} after {started.ElapsedMilliseconds} ms");
        if (!listening)
        {
            throw new InvalidOperationException($"VPN core started but local SOCKS port {socksPort} is not listening.");
        }

        // The Gecko-only profile: gecko-client carries everything, so it must be up (session) before the check.
        await StartGeckoAsync(_config.TunModeItem.EnableTun, token);

        if (_config.TunModeItem.EnableTun)
        {
            // TUN captures all traffic at the adapter level; the system proxy
            // must stay off or apps would double-route through the local proxy.
            await SysProxyHandler.UpdateSysProxy(_config, true);
            LogConnection($"TUN mode active, system proxy disabled. socks={Global.Loopback}:{socksPort}");
            return;
        }

        var proxyResult = await SysProxyHandler.UpdateSysProxy(_config, false);
        LogConnection($"System proxy result={proxyResult}, mode={_config.SystemProxyItem.SysProxyType}, socks={Global.Loopback}:{socksPort}, tun={_config.TunModeItem.EnableTun}");
        if (!proxyResult)
        {
            throw new InvalidOperationException("System proxy could not be applied.");
        }
    }

    /// <summary>
    /// A previous core process (crashed app, stuck switch) can keep the local
    /// inbound port bound, which makes the next start fail with
    /// "address already in use". Stop our core, kill orphans, and wait for the
    /// port to be released before starting a new core.
    /// </summary>
    private async Task EnsureLocalPortsFreeAsync()
    {
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (!await IsLocalPortOpenAsync(Global.Loopback, socksPort))
        {
            return;
        }

        LogConnection($"Local port {socksPort} is already in use; stopping previous VPN core.");
        await StopCoreAsync();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(400);
            if (!await IsLocalPortOpenAsync(Global.Loopback, socksPort))
            {
                return;
            }
            if (attempt == 3)
            {
                KillOrphanCoreProcesses();
            }
        }

        throw new InvalidOperationException(
            $"Local port {socksPort} is still in use. Close other VPN/proxy apps (or another Colitu instance) and try again.");
    }

    private void KillOrphanCoreProcesses()
    {
        var binPath = Utils.GetBinPath("");
        // Cores started through sudo belong to root and are stopped by CoreManager; these are user cores.
        foreach (var name in new[] { "xray", "sing-box", "v2ray", "mihomo" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = process.MainModule?.FileName ?? "";
                    if (path.IsNotEmpty() && path.StartsWith(binPath, StringComparison.OrdinalIgnoreCase))
                    {
                        LogConnection($"Killing orphan core process {name} (pid {process.Id})");
                        process.Kill(true);
                        process.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Best effort; the port re-check reports if the conflict persists.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    /// <param name="primaryOnly">
    /// The connect check: with a warm spare in the config, probe through the <c>colitu-verify</c>
    /// inbound, which reaches the primary outbound only. Otherwise (and for recovery checks) the
    /// <c>colitu-check</c> inbound, the tunnel as a whole; never the routing rules.
    /// </param>
    private async Task<ColituTrafficProbeResult> VerifyConnectionActiveAsync(ColituVpnServer? server, int rounds = 2, CancellationToken token = default, TimeSpan? roundTimeout = null, bool primaryOnly = false)
    {
        if (!CoreManager.Instance.IsCoreRunning)
        {
            throw new InvalidOperationException("VPN core stopped before the connection could be verified.");
        }

        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (!await IsLocalPortOpenAsync(Global.Loopback, socksPort))
        {
            throw new InvalidOperationException($"VPN local proxy port {socksPort} is not listening.");
        }

        // The probe goes through the local SOCKS port, not the adapter, so both run at once.
        var tunWatch = Stopwatch.StartNew();
        var tunReady = Task.FromResult(true);
        using var tunWaitStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (_config.TunModeItem.EnableTun)
        {
            LogConnection($"TUN mode enabled. autoRoute={_config.TunModeItem.AutoRoute}, strictRoute={_config.TunModeItem.StrictRoute}, stack={_config.TunModeItem.Stack}");
            tunReady = WaitForTunInterfaceAsync(TunWaitLimit(proxyVerified: true), tunWaitStop.Token);
        }

        var verify = primaryOnly ? _verifyInbound : null;
        if (verify != null)
        {
            LogConnection($"Checking the primary alone (warm spare in the config), loopback port {verify.Port}");
        }
        var (port, credentials) = verify != null ? (verify.Port, new NetworkCredential(verify.User, verify.Password)) : TunnelCheckTarget();
        // The server refusing our credentials will not change in a second round.
        var probe = await ProbeThroughLocalProxyAsync(port, rounds, token,
            () => _lastCoreMessage?.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) == true, roundTimeout, credentials);
        // A core that carried the check through its SOCKS port works: on a slow PC (2-core
        // Pentium, 2026-12-11 ticket 7824351c on Windows) the adapter needed up to 8 s and the protocol was
        // dropped for it. Then the adapter gets longer; after a failed check the old limit stands.
        var tunLimit = TunWaitLimit(probe.Success);
        var tunUp = await WithinAsync(tunReady, tunLimit - tunWatch.Elapsed);
        tunWaitStop.Cancel();
        if (!tunUp)
        {
            LogConnection($"TUN adapter not up within {tunLimit.TotalSeconds:0} s (check through the core: {probe.Success})");
            throw new InvalidOperationException("VPN tunnel adapter or route was not activated.");
        }
        if (_config.TunModeItem.EnableTun)
        {
            LogConnection($"TUN adapter up within {tunWatch.ElapsedMilliseconds} ms");
        }
        LogConnection($"Traffic verification result={probe.Success}, detail={probe.Detail}, latency={probe.LatencyMs} ms, serverId={server?.Id}");
        if (!probe.Success)
        {
            LogConnection("Traffic probe failed after the VPN core became ready.");
        }
        return probe;
    }

    /// <summary>Generic connectivity checks, never the Colitu API; the first 2xx answer through the tunnel counts.</summary>
    internal static readonly string[] TrafficProbeUrls =
    [
        // No Cloudflare: it is throttled in Russia.
        "https://www.apple.com/library/test/success.html",
        "https://www.gstatic.com/generate_204",
        "http://www.msftconnecttest.com/connecttest.txt"
    ];

    /// <summary>At most this much of a check answer is read.</summary>
    internal const int TrafficProbeMaxBody = 4096;

    /// <summary>
    /// A traffic check answer that proves the tunnel carries traffic: the check page's own answer,
    /// not just a status code. A server that refused us (empty user list, a Reality fallback to its
    /// cover site, a captive portal) can still answer 200 with some page.
    /// </summary>
    internal static bool IsTrafficProbeSuccess(string url, int statusCode, string body)
    {
        if (url.EndsWith("/generate_204", StringComparison.Ordinal))
        {
            return statusCode == 204 && body.Length == 0;
        }
        if (url.EndsWith("/library/test/success.html", StringComparison.Ordinal))
        {
            return statusCode == 200 && body.Contains("<TITLE>Success</TITLE>", StringComparison.OrdinalIgnoreCase);
        }
        if (url.EndsWith("/connecttest.txt", StringComparison.Ordinal))
        {
            return statusCode == 200 && body.Trim() == "Microsoft Connect Test";
        }
        // A page without a known answer never proves the tunnel.
        return false;
    }

    private static async Task<string> ReadProbeBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[TrafficProbeMaxBody];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), token);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>
    /// Fetches small "connectivity check" pages (<see cref="TrafficProbeUrls"/>) through the tunnel,
    /// all at once, and succeeds on the first 2xx answer. Two rounds of at most seven seconds (or <paramref name="roundTimeout"/>).
    /// </summary>
    internal static async Task<ColituTrafficProbeResult> ProbeThroughLocalProxyAsync(int port, int rounds = 2, CancellationToken token = default, Func<bool>? giveUp = null, TimeSpan? roundTimeout = null,
        NetworkCredential? credentials = null)
    {
        var timeout = roundTimeout ?? TimeSpan.FromSeconds(7);
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"{Global.Socks5Protocol}{Global.Loopback}:{port}") { Credentials = credentials },
            UseProxy = true,
            ConnectTimeout = timeout < TimeSpan.FromSeconds(5) ? timeout : TimeSpan.FromSeconds(5)
        };

        using var client = new HttpClient(handler) { Timeout = timeout };
        var probeUrls = TrafficProbeUrls;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();

        for (var round = 1; round <= rounds; round++)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(timeout);
            var pending = probeUrls.Select(url => ProbeOnceAsync(client, url, errors, budget.Token)).ToList();
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                if (await finished is { } success)
                {
                    budget.Cancel();
                    return success;
                }
            }

            token.ThrowIfCancellationRequested();
            if (round < rounds)
            {
                if (giveUp?.Invoke() == true)
                {
                    break;
                }
                await Task.Delay(800, token);
            }
        }

        var detail = errors.IsEmpty ? "No probe URLs were available." : string.Join(" | ", errors.TakeLast(6));
        return new(false, detail);
    }

    private static async Task<ColituTrafficProbeResult?> ProbeOnceAsync(HttpClient client, string url, System.Collections.Concurrent.ConcurrentQueue<string> errors, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.TryParseAdd($"ColituVPN/{ColituAuthService.ClientVersion}");
            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var body = await ReadProbeBodyAsync(response, token);
            if (IsTrafficProbeSuccess(url, (int)response.StatusCode, body))
            {
                return new(true, $"{url} returned {(int)response.StatusCode}", (int)watch.ElapsedMilliseconds);
            }
            errors.Enqueue($"{url}: HTTP {(int)response.StatusCode}, not the check page's answer ({body.Length} bytes)");
        }
        catch (Exception ex) when (!token.IsCancellationRequested || ex is not OperationCanceledException)
        {
            errors.Enqueue($"{url}: {ex.GetType().Name} {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            errors.Enqueue($"{url}: timed out");
        }
        return null;
    }

    private static bool HasActiveTunInterface()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                adapter.OperationalStatus == OperationalStatus.Up &&
                ColituNetwork.IsOwnTun(adapter.Name));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// How long the TUN adapter may take to come up: 8 s as before, 20 s when the core already
    /// carried the traffic check through its local SOCKS port (only the adapter is slow then).
    /// </summary>
    internal static TimeSpan TunWaitLimit(bool proxyVerified) =>
        TimeSpan.FromSeconds(proxyVerified ? 20 : 8);

    /// <summary>The result of <paramref name="task"/> if it ends within <paramref name="left"/>, else false.</summary>
    internal static async Task<bool> WithinAsync(Task<bool> task, TimeSpan left)
    {
        if (task.IsCompleted) return await task;
        if (left <= TimeSpan.Zero) return false;
        try
        {
            return await task.WaitAsync(left);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForTunInterfaceAsync(TimeSpan limit, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < limit)
        {
            if (HasActiveTunInterface()) return true;
            try
            {
                await Task.Delay(200, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return HasActiveTunInterface();
    }

    private static async Task<bool> IsLocalPortOpenAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            await client.ConnectAsync(host, port, timeout.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task UpdateCoreMessageAsync(bool notify, string message)
    {
        var line = ColituLogPrivacy.SanitizeCoreLine(message, _serverHosts);
        if (line != null)
        {
            _lastCoreMessage = line;
            if (line.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
            {
                _credentialsRefused = true;
            }
            LogConnection($"core notify={notify}: {line}");
            LastError = notify && Status == ColituVpnStatus.Error ? line : LastError;
        }
        await Task.CompletedTask;
    }

    /// <summary>Stops the core and removes its generated config files, which contain the server credentials.</summary>
    private static async Task StopCoreAsync()
    {
        // gecko-client first: without the core nothing may use it.
        ColituGecko.Instance.Stop();
        await CoreManager.Instance.CoreStop();
        foreach (var name in new[] { Global.CoreConfigFileName, Global.CorePreConfigFileName })
        {
            try
            {
                var path = Utils.GetBinConfigPath(name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Best effort; the folder is readable by its owner only.
            }
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static string FriendlyConnectionError(Exception ex)
    {
        var loc = Loc.I;
        if (ex is ColituConnectException connect) return connect.Message;
        if (ex is ColituApiException api) return IsNetworkFailure(api) ? loc["err.network"] : api.Message;
        if (IsNetworkFailure(ex)) return loc["err.network"];
        var message = ex.Message;
        if (message.Contains(RootConfigPolicy.RefusedMarker, StringComparison.Ordinal)) return loc["err.tunConfig"];
        if (message.Contains("core executable", StringComparison.OrdinalIgnoreCase)) return loc["err.core"];
        if (message.Contains("adapter or route", StringComparison.OrdinalIgnoreCase)) return loc["err.tun"];
        if (message.Contains("still in use", StringComparison.OrdinalIgnoreCase)) return loc["err.port"];
        if (message.Contains("System proxy could not", StringComparison.OrdinalIgnoreCase)) return loc["err.proxy"];
        if (message.Contains("Server config", StringComparison.OrdinalIgnoreCase) || message.Contains("transport supported", StringComparison.OrdinalIgnoreCase)) return loc["err.noServers"];
        return loc["err.generic"];
    }

    private static string? NormalizeCountryCode(string? countryCode, string? countryName, string? serverName)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
        {
            code = "GB";
        }
        if (code.Length == 2 && code.All(ch => ch is >= 'A' and <= 'Z')) return code;

        var lookup = FirstNonEmpty(countryName, serverName).Trim().ToLowerInvariant();
        if (lookup.Length == 0) return null;

        var known = new Dictionary<string, string>
        {
            ["argentina"] = "AR",
            ["australia"] = "AU",
            ["austria"] = "AT",
            ["belgium"] = "BE",
            ["brazil"] = "BR",
            ["bulgaria"] = "BG",
            ["canada"] = "CA",
            ["denmark"] = "DK",
            ["finland"] = "FI",
            ["france"] = "FR",
            ["germany"] = "DE",
            ["hong kong"] = "HK",
            ["india"] = "IN",
            ["ireland"] = "IE",
            ["italy"] = "IT",
            ["japan"] = "JP",
            ["netherlands"] = "NL",
            ["norway"] = "NO",
            ["poland"] = "PL",
            ["romania"] = "RO",
            ["singapore"] = "SG",
            ["spain"] = "ES",
            ["sweden"] = "SE",
            ["switzerland"] = "CH",
            ["turkey"] = "TR",
            ["turkiye"] = "TR",
            ["türkiye"] = "TR",
            ["united kingdom"] = "GB",
            ["uk"] = "GB",
            ["united states"] = "US",
            ["usa"] = "US"
        };

        return known.FirstOrDefault(item => lookup.Contains(item.Key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    public static string? NormalizeCountryCodeForApi(string? countryCode, string? countryName, string? serverName)
    {
        return NormalizeCountryCode(countryCode, countryName, serverName);
    }

    private void LogConnection(string message)
    {
        Logging.SaveLog($"ColituVpnService | {message}");
    }

    private void SetStatus(ColituVpnStatus status)
    {
        if (status != Status && status is ColituVpnStatus.Connected or ColituVpnStatus.Disconnected or ColituVpnStatus.Error)
        {
            ResetDirectConnections();
        }
        Status = status;
        _session = _session with { Status = status, ConnectedAt = ConnectedAt };
        SaveState();
        StatusChanged?.Invoke(status);
    }

    private const int CurrentPreferencesMigration = 1;

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath()))
            {
                // Fresh install: privacy mode (all traffic through the VPN) is the default. A saved state
                // without the property keeps the old behaviour (the record default stays false).
                _session = _session with { PreferencesMigration = CurrentPreferencesMigration, Preferences = ColituVpnPreferences.ForNewInstall() };
                return;
            }
            _session = JsonSerializer.Deserialize<ColituVpnSession>(File.ReadAllText(StatePath()), _jsonOptions) ?? new();
            // Before SaveState below, which writes the memory back (expired entries pruned).
            _adaptive.Load(_session.AdaptiveMemory, DateTimeOffset.UtcNow);
            _fpMemory.Load(_session.FingerprintMemory);
            // SaveState below writes this run's status (Disconnected) over it.
            _statusAtLastExit = _session.Status;
            if (_session.PreferencesMigration < 1)
            {
                // 1.6.5 made Kill Switch and Auto-Connect on by default; apply once to states saved by older builds.
                _session = _session with
                {
                    Preferences = _session.Preferences with { KillSwitchEnabled = true, AutoConnectEnabled = true }
                };
            }
            _session = _session with
            {
                Preferences = _session.Preferences.Normalize(),
                PreferencesMigration = CurrentPreferencesMigration
            };
            SaveState();
        }
        catch
        {
            _session = new ColituVpnSession { PreferencesMigration = CurrentPreferencesMigration };
        }
        // The panel's last Adaptive Connect 3.0 switch holds until the next server list.
        ColituAdaptiveConnect3.SetRemote(_session.AdaptiveConnect3Remote == true);
    }

    private void SaveState()
    {
        _session = _session with
        {
            Status = Status,
            SelectedServerId = SelectedServer?.Id ?? _session.SelectedServerId,
            ConnectedAt = ConnectedAt,
            SelectionMode = _session.SelectionMode,
            Preferences = _session.Preferences.Normalize(),
            AdaptiveMemory = _adaptive.Snapshot(DateTimeOffset.UtcNow),
            FingerprintMemory = _fpMemory.Snapshot()
        };
        try
        {
            File.WriteAllText(StatePath(), JsonSerializer.Serialize(_session, _jsonOptions));
        }
        catch (Exception ex)
        {
            // A locked or unwritable file must not break connecting or status updates.
            Logging.SaveLog("ColituVpnService.SaveState", ex);
        }
    }

    private static string StatePath() => Utils.GetConfigPath("colitu-vpn-state.json");

    internal sealed record ColituTrafficProbeResult(bool Success, string Detail, int? LatencyMs = null);
}

public enum ColituVpnStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Error
}

/// <summary>The account has no active plan; the UI sends the user to the plan page.</summary>
public sealed class ColituPlanRequiredException() : Exception(Loc.I["err.noPlan"]);

/// <summary>The panel paused this device (DEVICE_OVER_LIMIT); the UI shows the paused screen.</summary>
public sealed class ColituDevicePausedException(ColituDevicePause pause) : Exception(Loc.I["err.devicePaused"])
{
    public ColituDevicePause Pause { get; } = pause;
}

/// <summary>TUN mode needs the sudo password before the core can start; the UI asks for it and retries.</summary>
public sealed class ColituSudoRequiredException() : Exception(Loc.I["err.admin"]);

/// <summary>TUN mode is refused: the VPN core is not in a root-owned install folder (portable copy). Proxy mode works.</summary>
public sealed class ColituTunUnsafeException() : Exception(Loc.I["err.tunUnsafe"]);

/// <summary>A connection failure whose message is already localized for the user.</summary>
public sealed class ColituConnectException(string message, Exception? inner = null, bool offline = false) : Exception(message, inner)
{
    /// <summary>The device itself had no internet: no server or transport is to blame.</summary>
    public bool Offline { get; } = offline;

    /// <summary>Whether <paramref name="ex"/> or an exception it wraps says this computer was offline.</summary>
    public static bool IsOffline(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is ColituConnectException { Offline: true })
            {
                return true;
            }
        }
        return false;
    }
}

public sealed class ColituDashboardData
{
    public ColituAccount? Account { get; init; }
    public ColituServersResponse Servers { get; init; } = new();
    public ColituStatsResponse Stats { get; init; } = new();
    public ColituVpnServer? SelectedServer { get; init; }
    public ColituVpnStatus Status { get; init; }
}

public sealed class ColituServersResponse
{
    public bool ActiveSubscription { get; set; }
    public bool PremiumAllowed { get; set; }
    public bool Unlimited { get; set; }
    public string? Tier { get; set; }
    public ColituFreeQuota? FreeQuota { get; set; }
    public List<ColituVpnServer> Servers { get; set; } = [];
    /// <summary>Multihop (double VPN) routes; empty when the panel offers none.</summary>
    public List<ColituVpnServer> Multihop { get; set; } = [];
    public ColituVpnServer? SelectedServer { get; set; }
    /// <summary>ISO-2 country of this device's IP as the panel saw it; null when unknown (or the VPN was on).</summary>
    public string? ClientCountry { get; set; }
    /// <summary>The panel's opaque key of this device's ISP network; null when unknown.</summary>
    public string? ClientNetwork { get; set; }
    /// <summary>Opaque token of that network for protocol observations; null when unknown.</summary>
    public string? NetworkToken { get; set; }
    /// <summary>Protocols the network hints call blocked on that network (empty: none).</summary>
    public List<string> NetworkHintsBlocked { get; set; } = [];
    /// <summary>Protocols that worked for most devices on that network, best first (Adaptive Connect 3.0).</summary>
    public List<string> NetworkHintsPreferred { get; set; } = [];
    /// <summary>Servers the hints call blocked in this country (an address block): tried last in automatic mode.</summary>
    public List<string> NetworkHintsServers { get; set; } = [];
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device; null when the panel did not send one.</summary>
    public bool? AdaptiveConnect3 { get; set; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>); null when the panel did not send one.</summary>
    public bool? AcEngine4 { get; set; }
    /// <summary>AC4 whitelist check: domestic hosts per country (upper-case ISO-2); empty when none.</summary>
    public Dictionary<string, List<string>> WhitelistProbe { get; set; } = [];
    /// <summary>TLS measurement targets (<c>measure_targets</c>); null when absent or empty.</summary>
    public ColituMeasureTargets? MeasureTargets { get; set; }
    /// <summary><c>features.tls_probe_events</c>: the panel takes the TLS probe event fields (false when absent).</summary>
    public bool TlsProbeEvents { get; set; }
    /// <summary><c>fingerprint_policy</c> (FP-SPEC §2); null when the panel sent none (old panel: the endpoint's own fingerprint).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; set; }
    /// <summary><c>features.fp_events</c>: the panel takes the <c>fingerprint</c> of connect events (false when absent).</summary>
    public bool FingerprintEvents { get; set; }
    /// <summary>The panel refused the list because the account has no active plan.</summary>
    public bool PlanRequired { get; set; }
}

public sealed class ColituVpnServer
{
    public string? Id { get; set; }
    public string? LocationId { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
    public bool Premium { get; set; }
    public bool Free { get; set; }
    public bool? AllowFree { get; set; }
    public bool? AllowPremium { get; set; }
    public bool Available { get; set; } = true;
    public bool Locked { get; set; }
    /// <summary>A hidden CSL test node (alpha tester accounts): a manual choice only, automatic mode never picks it.</summary>
    public bool Alpha { get; set; }
    /// <summary>The panel recommends this server (<c>recommended</c> in /servers): first inside its country, with a badge.</summary>
    public bool Recommended { get; set; }
    /// <summary>AC4: works under mobile operators' whitelists (<c>whitelist_ok</c>); only these are candidates in whitelist mode.</summary>
    public bool WhitelistOk { get; set; }
    /// <summary>Protocols the panel lists for the server (lower case); the AC4 candidates are server x protocol.</summary>
    public List<string> Protocols { get; set; } = [];
    /// <summary>The panel's load as sent: low, medium, high; null when unknown.</summary>
    public string? LoadLevel { get; set; }
    public string? RequiredPlan { get; set; }
    public bool Hidden { get; set; }
    public bool RetainedHiddenSelection { get; set; }
    public bool Online { get; set; }
    public int? Ping { get; set; }
    public bool IsPingLoading { get; set; }
    public bool PingFailed { get; set; }
    public bool PingEstimated { get; set; }
    public double? Load { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? HealthCheckedAt { get; set; }
    public string? TestUrl { get; set; }
    /// <summary>Use-case categories from the panel (streaming, gaming, privacy, speed, torrent, ai).</summary>
    public List<string> Categories { get; set; } = [];
    /// <summary>Service tags from the panel (chatgpt, netflix, youtube_adfree...); only <c>youtube_adfree</c> is shown here, unknown keys are ignored.</summary>
    public List<string> Services { get; set; } = [];
    public bool HasAdFreeYoutube => Services.Contains("youtube_adfree");
    /// <summary>A multihop route (double VPN): <see cref="Entry"/> node, then <see cref="Exit"/> node. The list item's id is the route id.</summary>
    public bool IsMultihop { get; set; }
    public string? RouteSlug { get; set; }
    public ColituRouteEndpoint? Entry { get; set; }
    public ColituRouteEndpoint? Exit { get; set; }
    public string Quality => PingQuality(Ping);
    public string PingDisplay => IsPingLoading
        ? "Checking..."
        : Ping is > 0
            ? $"{Ping.Value} ms"
            : "— ms";
    public int PingSortValue => Ping is > 0 ? Ping.Value : 9999;
    public string PingColor => Ping is > 0
        ? Ping <= 80 ? "#00E5A0" : Ping <= 200 ? "#FFB547" : "#FF6B81"
        : "#5A6896";
    /// <summary>Locations list section header; assigned when the list is built.</summary>
    public string? GroupLabel { get; set; }
    public string PlanLabel => Locked ? "LOCKED" : Load switch
    {
        <= 40 => "LOW LOAD",
        <= 70 => "MEDIUM LOAD",
        > 70 => "HIGH LOAD",
        _ => "ONLINE"
    };
    public string Location => string.Join(", ", new[] { City, Country }.Where(item => !string.IsNullOrWhiteSpace(item)));
    public string FlagCode
    {
        get
        {
            var code = (CountryCode ?? "").Trim().ToUpperInvariant();
            if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
            {
                code = "GB";
            }
            return IsValidCountryCode(code) ? code.ToLowerInvariant() : "xx";
        }
    }
    public Uri FlagResourceUri => new($"pack://application:,,,/flags/{FlagCode}.svg", UriKind.Absolute);
    public bool HasLocalFlag => FlagCode != "xx";
    public string FlagEmoji => CountryFlag(FlagCode.ToUpperInvariant());
    public bool HasFlagImage => HasLocalFlag;
    public string FlagFallbackText => HasLocalFlag ? FlagEmoji : "--";
    public string? FlagSvgUrl => FlagResourceUri.ToString();
    public string? FlagImageUrl => null;

    public void ApplyPing(int? ping, bool measured = true)
    {
        if (ping is > 0)
        {
            Ping = ping;
            PingFailed = false;
            PingEstimated = !measured;
            return;
        }

        Ping = null;
        PingFailed = !measured;
        PingEstimated = false;
    }

    private static string PingQuality(int? ping)
    {
        if (ping is null or <= 0) return "Unknown";
        if (ping <= 80) return "Excellent";
        if (ping <= 200) return "Good";
        return "High";
    }

    private static string CountryFlag(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (!IsValidCountryCode(code)) return "??";

        var chars = code
            .SelectMany(ch => char.ConvertFromUtf32(0x1F1E6 + ch - 'A'))
            .ToArray();
        return new string(chars);
    }

    private static bool IsValidCountryCode(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        return code.Length == 2 && code.All(ch => ch is >= 'A' and <= 'Z');
    }
}

public sealed class ColituVpnConfigResponse
{
    public string? ServerId { get; set; }
    public ColituVpnServer? Server { get; set; }
    public string? ConfigType { get; set; }
    public string? ProtocolType { get; set; }
    /// <summary>Share links for every candidate transport, primary first.</summary>
    public string? RawConfig { get; set; }
    public List<ColituConfigCandidate> Candidates { get; set; } = [];
    public ulong Revision { get; set; }
    public string? ExpiresAt { get; set; }
    public DateTimeOffset? OfflineGraceUntil { get; set; }
    public bool Unlimited { get; set; }
    /// <summary>The panel's credentials_pending: the node had not confirmed this device's new credential yet.</summary>
    public bool CredentialsPending { get; set; }
}

public sealed class ColituConnectResponse
{
    public bool Ok { get; set; }
    public string? Status { get; set; }
    public ColituVpnServer? SelectedServer { get; set; }
}

public sealed class ColituStatsResponse
{
    public bool Ok { get; set; }
    public ColituSubscription? Subscription { get; set; }
    public bool Unlimited { get; set; }
    public ColituUsageStats Stats { get; set; } = new();
}

public sealed class ColituUsageStats
{
    public long TotalUsedBytes { get; set; }
    public long TotalConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
    public ColituUsageDay Today { get; set; } = new();
    public List<ColituUsageDay> Days { get; set; } = [];
}

public sealed class ColituUsageDay
{
    public string? Date { get; set; }
    public long UsedBytes { get; set; }
    public long ConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
}

public sealed class FlexibleIntJsonConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt32(out var value) ? value : 0,
            JsonTokenType.String => int.TryParse(reader.GetString(), out var value) ? value : 0,
            JsonTokenType.StartArray => CountArrayItems(ref reader),
            JsonTokenType.Null => 0,
            _ => SkipAndReturnZero(ref reader)
        };
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }

    private static int CountArrayItems(ref Utf8JsonReader reader)
    {
        var count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return count;
            }

            count += 1;
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip();
            }
        }

        return count;
    }

    private static int SkipAndReturnZero(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
        {
            reader.Skip();
        }

        return 0;
    }
}

public sealed class ColituBestServerResponse
{
    public bool Ok { get; set; }
    public ColituVpnServer? Server { get; set; }
    public int Score { get; set; }
}

public sealed class ColituPingEntry
{
    public string? ServerId { get; set; }
    public int? Ping { get; set; }
    public string? Quality { get; set; }
    public bool Online { get; set; }
    public string? MeasuredAt { get; set; }
}

public sealed class ColituPingAllResponse
{
    public bool Ok { get; set; }
    public string? RequestId { get; set; }
    public List<ColituPingEntry> Pings { get; set; } = [];
}

public sealed record ColituVpnPreferences(
    bool KillSwitchEnabled = true,
    bool DnsLeakProtectionEnabled = true,
    bool AutoConnectEnabled = true,
    bool SplitTunnelingEnabled = false,
    List<string>? SplitTunnelApps = null,
    string? PreviousRoutingId = null,
    string Language = "",
    string ConnectionMode = ColituConnectionModes.Proxy,
    bool CloseToTray = true,
    bool AdBlockEnabled = false,
    string SplitTunnelMode = ColituSplitTunnelModes.Off,
    List<string>? SplitTunnelDomains = null,
    List<string>? SplitTunnelIps = null,
    // Privacy mode: no direct-routing exceptions (Russian sites and addresses go through the tunnel too).
    // Off here so states saved before the setting existed keep their behaviour; new installs start with ForNewInstall() (on).
    bool PrivacyModeEnabled = false,
    // Warm spare: a second path inside the core takes over within seconds when the first one dies.
    bool WarmSpareEnabled = true,
    // Advanced mode shows split tunnelling, connection mode, kill switch and the other expert settings.
    // On here, so users updating from a version without the setting keep what they saw; new installs
    // start in Simple mode (ForNewInstall).
    bool AdvancedMode = true,
    // Order of the locations list (ColituLocationSort): ping, name or load.
    string LocationSort = ColituLocationSort.Name,
    // The kill switch lets the local network (printers, NAS, the router page) through; off: only
    // link-local, multicast and DHCP. On by default, as before this setting existed.
    bool KillSwitchAllowLan = true,
    // ColituGecko F-14/F-15: the highest configuration "issued" gecko-client accepted and the highest revision it held per skin;
    // given back at the next start so that an older configuration or skin descriptor is refused.
    long GeckoMinIssued = 0,
    Dictionary<string, long>? GeckoSkinRevs = null,
    // The connection method picked on the home screen: "" = automatic, "colitu-gecko" = ColituGecko (Gecko only, whatever the server).
    string PreferredTransport = "",
    // Starred servers (ids), newest first: Locations and the tray offer them (ColituServerPicks).
    List<string>? FavoriteServerIds = null,
    // The last three servers connected to (ids), newest first.
    List<string>? RecentServerIds = null)
{
    /// <summary>
    /// Preferences of a first run (no saved state yet): privacy mode on, Simple mode. The record
    /// defaults stay as they were for saved states that predate the settings.
    /// </summary>
    public static ColituVpnPreferences ForNewInstall() => new() { PrivacyModeEnabled = true, AdvancedMode = false };

    public bool IsTunMode => string.Equals(ConnectionMode, ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase);

    public ColituVpnPreferences Normalize()
    {
        var language = Loc.Normalize(Language);
        var connectionMode = string.Equals(ConnectionMode?.Trim(), ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase)
            ? ColituConnectionModes.Tun
            : ColituConnectionModes.Proxy;
        var splitMode = ColituSplitTunnelModes.Normalize(SplitTunnelMode);

        return this with
        {
            // Saved lists are validated again: they end up in core configs and root's nftables.
            SplitTunnelApps = ColituSplitTunnel.CleanApps(SplitTunnelApps),
            SplitTunnelDomains = ColituSplitTunnel.CleanDomains(SplitTunnelDomains),
            SplitTunnelIps = ColituSplitTunnel.CleanNetworks(SplitTunnelIps),
            SplitTunnelMode = splitMode,
            SplitTunnelingEnabled = splitMode != ColituSplitTunnelModes.Off,
            Language = language,
            ConnectionMode = connectionMode,
            LocationSort = ColituLocationSort.Normalize(LocationSort),
            PreferredTransport = ColituTransportChoice.Normalize(PreferredTransport),
            FavoriteServerIds = ColituServerPicks.Normalize(FavoriteServerIds, ColituServerPicks.MaxFavorites),
            RecentServerIds = ColituServerPicks.Normalize(RecentServerIds, ColituServerPicks.MaxRecent)
        };
    }

    /// <summary>Split-tunneling settings that end up in the core config (a change needs a reconnect).</summary>
    public bool SameSplitTunnel(ColituVpnPreferences other)
    {
        var a = Normalize();
        var b = other.Normalize();
        return a.SplitTunnelMode == b.SplitTunnelMode
            && a.SplitTunnelApps!.SequenceEqual(b.SplitTunnelApps!)
            && a.SplitTunnelDomains!.SequenceEqual(b.SplitTunnelDomains!)
            && a.SplitTunnelIps!.SequenceEqual(b.SplitTunnelIps!);
    }
}

/// <summary>The warm spare planned for the next core start: which primary profile it backs and with what.</summary>
/// <summary>Retry window for a server whose new credentials the node has not confirmed yet.</summary>
internal static class ColituCredentialSettle
{
    public static TimeSpan Window(bool automatic) => automatic ? ColituVpnService.CredentialSettleAutomatic : ColituVpnService.CredentialSettleManual;

    /// <summary>Another retry fits when it starts (after the retry interval) inside the window.</summary>
    public static bool ShouldRetry(TimeSpan elapsed, TimeSpan window) => elapsed + ColituVpnService.CredentialRetryInterval < window;
}

internal sealed record ColituSparePlan(string PrimaryIndexId, ProfileItem Spare, string Protocol, string? ServerId, string Reason = "", string? NextServerId = null);

/// <summary>Another server's transports for the warm spare (automatic mode).</summary>
internal sealed record ColituSpareServer(string ServerId, List<(string Protocol, ProfileItem Item)> Items, ColituVpnConfigResponse Config, bool Cached);

/// <summary>Parallel connect: only the spare on the next server carried traffic; it becomes the primary.</summary>
internal sealed class ColituSpareServerWins(ColituSpareServer spare, string protocol)
    : Exception($"the warm spare {spare.ServerId}/{protocol} carried traffic, the primary did not")
{
    public ColituSpareServer Spare { get; } = spare;
    public string Protocol { get; } = protocol;
}

/// <summary>The spare server's settings on their way.</summary>
internal sealed record ColituSpareFetch(string ServerId, Task<ColituSpareServer?> Task);

public sealed record ColituVpnSession
{
    public ColituVpnStatus Status { get; init; } = ColituVpnStatus.Disconnected;
    public string? SelectedServerId { get; init; }
    /// <summary>The selection is the virtual "Beyaz Liste" row of that server (vless-ws forced).</summary>
    public bool SelectedWhitelist { get; init; }
    public DateTimeOffset? ConnectedAt { get; init; }
    public string SelectionMode { get; init; } = ColituServerSelectionModes.Manual;
    public ColituVpnPreferences Preferences { get; init; } = new();
    /// <summary>Highest one-time preference migration applied to this saved state.</summary>
    public int PreferencesMigration { get; init; }
    /// <summary>The one-time "protect all traffic (TUN)" offer was answered (or not needed).</summary>
    public bool TunOfferAnswered { get; init; }
    /// <summary>Local date (yyyy-MM-dd) the plan-end banner was last closed.</summary>
    public string? PlanNoticeDismissedOn { get; init; }
    /// <summary>Expiry of the last Premium seen; back on the free plan, home says once that it ended. Cleared when that banner is closed.</summary>
    public string? PremiumSeenUntil { get; init; }
    /// <summary>Last non-empty <c>client_country</c> of the server list (the panel sends none through the VPN).</summary>
    public string? ClientCountry { get; init; }
    /// <summary>Last non-empty <c>client_network</c> of the server list; part of the Adaptive Connect network key.</summary>
    public string? ClientNetwork { get; init; }
    /// <summary>Adaptive Connect memory (expiring, per network).</summary>
    public List<ColituAdaptiveEntry>? AdaptiveMemory { get; init; }
    /// <summary>Learned uTLS fingerprint outcomes per network key (FP-SPEC §3; at most 8 networks × 10 names).</summary>
    public Dictionary<string, Dictionary<string, ColituFpRecord>>? FingerprintMemory { get; init; }
    /// <summary>The panel's <c>fingerprint_policy</c> of this network; null on an old panel (FP-SPEC §2).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; init; }
    /// <summary>Network hints: the last network token, the client_network it belongs to and when it came.</summary>
    public string? NetworkToken { get; init; }
    public string? NetworkTokenNetwork { get; init; }
    public DateTimeOffset? NetworkTokenAt { get; init; }
    /// <summary>The physical network (<see cref="ColituNetwork.PhysicalNetworkFingerprint"/>) the token was issued on.</summary>
    public string? NetworkTokenPlace { get; init; }
    /// <summary>Protocols blocked on <see cref="NetworkHintsNetwork"/> according to the panel.</summary>
    public List<string>? NetworkHintsBlocked { get; init; }
    /// <summary>Protocols that worked for most devices on <see cref="NetworkHintsNetwork"/>, best first (stored with the blocked ones).</summary>
    public List<string>? NetworkHintsPreferred { get; init; }
    /// <summary>Servers blocked in the country of <see cref="NetworkHintsNetwork"/> according to the panel (stored with the blocked protocols).</summary>
    public List<string>? NetworkHintsServers { get; init; }
    public string? NetworkHintsNetwork { get; init; }
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device, kept while the panel cannot be reached.</summary>
    public bool? AdaptiveConnect3Remote { get; init; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>), kept while the panel cannot be reached.</summary>
    public bool? AcEngine4Remote { get; init; }
    /// <summary>AC4 whitelist check: the panel's domestic hosts per country (<c>whitelist_probe</c>).</summary>
    public Dictionary<string, List<string>>? WhitelistProbe { get; init; }
    /// <summary>The last TLS measurement list of this account (cleared at sign-out).</summary>
    public ColituMeasureTargets? MeasureTargets { get; init; }
    /// <summary>Last TLS measurement run per network key.</summary>
    public Dictionary<string, DateTimeOffset>? MeasureRuns { get; init; }
    /// <summary>Recovery set: the last fetch attempt (at most one per 6 h) and the account it was made for.</summary>
    public DateTimeOffset? RecoveryAttemptAt { get; init; }
    public string? RecoveryAttemptUser { get; init; }
}

public static class ColituServerSelectionModes
{
    public const string Manual = "manual";
    public const string Best = "best";
}

public static class ColituConnectionModes
{
    public const string Proxy = "proxy";
    public const string Tun = "tun";
}
