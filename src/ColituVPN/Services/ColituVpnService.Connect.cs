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
    /// <param name="keepPreference">
    /// An automatic transport switch to the node already in use: the device's preferred node on the
    /// panel (the user's choice, possibly "best server") is left as it is.
    /// </param>
    private async Task ConnectCoreAsync(ColituVpnServer? server, bool keepPreference = false)
    {
        try
        {
            if (server is { Available: false })
            {
                throw new ColituConnectException(Loc.I["err.unreachable"]);
            }

            EnsureSudoForTun();
            await EnsureCoreReadyAsync();
        }
        catch (Exception ex) when (Status == ColituVpnStatus.Reconnecting)
        {
            // A switch or reconnect has stopped the old tunnel already: an error the user sees, not "Reconnecting" for ever.
            LastError = FriendlyConnectionError(ex);
            LogConnection($"Connection not started: {ex.Message}");
            await SetSystemProxyAsync(true);
            await RestoreProxyPreferenceAsync();
            ConnectedServer = null;
            ConnectedAt = null;
            _killSwitchHeldAfterFailure = _killSwitch.IsEngaged;
            SetStatus(ColituVpnStatus.Error);
            throw;
        }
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
            if (_userDisconnected)
            {
                // Disconnect was pressed before this attempt could be cancelled (the old core was still stopping).
                attempt.Cancel();
            }
            token.ThrowIfCancellationRequested();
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
            await SetSystemProxyAsync(true);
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
            await SetSystemProxyAsync(true);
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
}
