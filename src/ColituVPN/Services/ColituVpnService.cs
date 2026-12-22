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
    public static ColituVpnService Instance { get; } = new(live: true);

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
    private readonly ColituKillSwitch _killSwitch;
    /// <summary>When the last traffic check of this session ran (Environment.TickCount64).</summary>
    private long _lastTrafficCheckAt;
    private int _probeFailures;
    /// <summary>The last automatic transport switch after a mid-session Hysteria2 stall.</summary>
    private DateTimeOffset? _lastTransportSwitch;
    private bool _autoReconnecting;
    private volatile bool _userDisconnected;
    /// <summary>Counts Disconnect: a connect asked for before one, and still waiting for its turn, is dropped.</summary>
    private int _disconnects;
    /// <summary>Every read-change-write of <see cref="_session"/>: the UI, the watchdog and gecko-client's output all change it.</summary>
    private readonly object _sessionGate = new();
    /// <summary>One writer of the state file at a time.</summary>
    private readonly object _stateLock = new();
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

    /// <summary>
    /// <paramref name="live"/> false: the simulation tests' service, which has no timers and hears no real
    /// process. What touches the computer or the network (<c>private protected virtual</c> members, the
    /// kill switch's root commands) is replaced there.
    /// </summary>
    private protected ColituVpnService(bool live, ColituKillSwitch? killSwitch = null)
    {
        _killSwitch = killSwitch ?? new ColituKillSwitch();
        // The API path order: RU relays earlier in Russia, the whitelist relay first in whitelist mode.
        ColituEndpointList.RouteContextProvider = () => new ColituRouteContext(_session.ClientCountry, _whitelistMode);
        // Before LoadState writes the state file: a missing statistics file next to an existing
        // state file is an update, not a new install (first_connect_* stays untouched then).
        ColituInsights.Instance.Touch();
        LoadState();
        if (!live)
        {
            return;
        }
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
        lock (_sessionGate)
        {
            _session = _session with { TunOfferAnswered = true };
        }
        SaveState();
    }

    /// <summary>The plan-end banner was closed today (it comes back the next day).</summary>
    public bool PlanNoticeDismissedToday => _session.PlanNoticeDismissedOn == DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public void DismissPlanNoticeForToday()
    {
        lock (_sessionGate)
        {
            _session = _session with { PlanNoticeDismissedOn = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { PremiumSeenUntil = until };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { LocationSort = ColituLocationSort.Normalize(mode) } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { FavoriteServerIds = favorites } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { RecentServerIds = recent } };
        }
        SaveState();
    }

    public void SetAdvancedMode(bool advanced)
    {
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { AdvancedMode = advanced } };
        }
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

    /// <summary>Connects to <paramref name="server"/>, or to the panel's recommended node when null.</summary>
    public async Task ConnectAsync(ColituVpnServer? server)
    {
        var disconnects = Volatile.Read(ref _disconnects);
        await _connectionLock.WaitAsync();
        try
        {
            if (!TakeConnectTurn(disconnects))
            {
                return;
            }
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

    /// <summary>Under the connection lock: false when the user pressed Disconnect after asking for this connect.</summary>
    private bool TakeConnectTurn(int disconnects)
    {
        if (disconnects == Volatile.Read(ref _disconnects))
        {
            _userDisconnected = false;
            // Again after the flag: a Disconnect in between counted first and may have set it before.
            if (disconnects == Volatile.Read(ref _disconnects))
            {
                return true;
            }
        }
        _userDisconnected = true;
        LogConnection("Connect dropped: the user disconnected while it waited");
        return false;
    }

    /// <summary>The user (or the session ending) wants no tunnel: ends a connect in progress and every retry.</summary>
    private void WantNoTunnel()
    {
        Interlocked.Increment(ref _disconnects);
        _userDisconnected = true;
        _connectCts?.Cancel();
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
        WantNoTunnel();
        ColituInsights.Instance.AbandonRecovery();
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
        try
        {
            await EnsureCoreReadyAsync();
            await StopCoreAsync();
            var proxyResult = await SetSystemProxyAsync(true);
            LogConnection($"Disconnect proxy restore result={proxyResult}");
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
        }
        finally
        {
            // Whatever failed above: a disconnect never leaves the internet closed.
            ConnectedAt = null;
            ConnectedServer = null;
            await ReleaseKillSwitchAsync("disconnected by the user");
            SetStatus(ColituVpnStatus.Disconnected);
        }
    }

    /// <summary>Moves an active connection to <paramref name="server"/> (null = best server).</summary>
    public async Task SwitchServerAsync(ColituVpnServer? server)
    {
        var disconnects = Volatile.Read(ref _disconnects);
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            if (!TakeConnectTurn(disconnects))
            {
                return;
            }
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
            if (_userDisconnected)
            {
                LogConnection("Reconnect dropped: the user disconnected while it waited");
                return;
            }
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
        lock (_sessionGate)
        {
            _session = _session with
            {
                SelectedServerId = server?.Id,
                SelectedWhitelist = server != null && (whitelist ?? (_session.SelectedWhitelist && string.Equals(_session.SelectedServerId, server.Id, StringComparison.OrdinalIgnoreCase))),
                SelectionMode = server == null ? ColituServerSelectionModes.Best : ColituServerSelectionModes.Manual
            };
        }
        SaveState();
    }

    public async Task UpdatePreferencesAsync(ColituVpnPreferences preferences)
    {
        if (preferences.AdBlockEnabled != _session.Preferences.AdBlockEnabled)
        {
            // The user's switch: a pause from dead servers starts over.
            ColituAdBlock.Health.Reset();
        }
        lock (_sessionGate)
        {
            // gecko-client raises these while the settings screen holds its copy: never lowered by it.
            var current = _session.Preferences;
            var floor = ColituGeckoRules.MergeFloor(new ColituGeckoFloor(current.GeckoMinIssued, current.GeckoSkinRevs), preferences.GeckoMinIssued, preferences.GeckoSkinRevs);
            _session = _session with
            {
                Preferences = (preferences with { GeckoMinIssued = floor.MinIssued, GeckoSkinRevs = floor.SkinFloor?.ToDictionary(r => r.Key, r => r.Value) }).Normalize()
            };
        }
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
            await SetSystemProxyAsync(true);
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
            WantNoTunnel();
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
            WantNoTunnel();
            _watchdog?.Dispose();
            _watchdog = null;
            SetStatus(ColituVpnStatus.Disconnected);
            Task.Run(async () =>
            {
                await StopCoreAsync();
                await SetSystemProxyAsync(true);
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
            try
            {
                await DisconnectAsync();
            }
            catch (Exception ex)
            {
                // The desktop proxy could not be restored: the account is forgotten all the same.
                Logging.SaveLog("ColituVpnService.ForgetAccount disconnect", ex);
            }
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
        lock (_sessionGate)
        {
            _session = _session with { RecoveryAttemptAt = null, RecoveryAttemptUser = null, AdaptiveConnect3Remote = null, MeasureTargets = null, MeasureRuns = null };
        }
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
    private protected virtual async Task StopCoreAsync()
    {
        // gecko-client first: its connections close while the tunnel's way out still exists.
        await ColituGecko.Instance.StopAsync();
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

    /// <summary>Points the desktop at the local proxy, or (<paramref name="off"/>) gives the previous setting back.</summary>
    private protected virtual Task<bool> SetSystemProxyAsync(bool off) => SysProxyHandler.UpdateSysProxy(_config, off);

    /// <summary>Waits of the reconnect loops.</summary>
    private protected virtual Task PauseAsync(TimeSpan time) => Task.Delay(time);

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
        lock (_sessionGate)
        {
            _session = _session with { Status = status, ConnectedAt = ConnectedAt };
        }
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
        lock (_sessionGate)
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
        }
        // The UI and the watchdog (thread pool) both save; one writer at a time, never a torn file.
        lock (_stateLock)
        {
            try
            {
                ColituHardening.WritePrivateText(StatePath(), JsonSerializer.Serialize(_session, _jsonOptions));
            }
            catch (Exception ex)
            {
                // A locked or unwritable file must not break connecting or status updates.
                Logging.SaveLog("ColituVpnService.SaveState", ex);
            }
        }
    }

    private protected virtual string StatePath() => Utils.GetConfigPath("colitu-vpn-state.json");

    internal sealed record ColituTrafficProbeResult(bool Success, string Detail, int? LatencyMs = null);
}
