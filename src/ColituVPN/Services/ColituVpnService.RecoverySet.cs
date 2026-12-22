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
            lock (_sessionGate)
            {
                _session = _session with { RecoveryAttemptAt = now, RecoveryAttemptUser = user };
            }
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
}
