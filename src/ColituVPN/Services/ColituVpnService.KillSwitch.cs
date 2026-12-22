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

    /// <summary>Engage and release, one at a time: the last wish wins, not the slower command.</summary>
    private readonly SemaphoreSlim _killSwitchLock = new(1, 1);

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

    private protected async Task<bool> EngageKillSwitchAsync(string reason)
    {
        try
        {
            // Re-applied on every engage so a new server or a moved panel address is let through.
            var allowed = await AllowedOutsideAsync();
            await _killSwitchLock.WaitAsync();
            try
            {
                if (_userDisconnected || !KillSwitchApplies)
                {
                    // The user disconnected or turned it off during the lookups: engaging now would leave the internet closed.
                    LogConnection($"Kill switch not engaged ({reason}): no longer wanted");
                    return false;
                }
                await _killSwitch.EngageAsync(allowed, ColituSplitTunnel.KillSwitchBypassNetworks(Preferences), Preferences.KillSwitchAllowLan);
            }
            finally
            {
                _killSwitchLock.Release();
            }
            LogConnection($"Kill switch engaged ({reason}), {allowed.Servers.Count} server, {allowed.Api.Distinct().Count()} API and {allowed.Resolvers.Distinct().Count()} resolver and {allowed.AdapterResolvers.Count} adapter DNS addresses allowed");
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch could not be engaged: {ex.Message}");
            Notice?.Invoke("err.killSwitch");
            return false;
        }
    }

    /// <summary>What the rules let through outside the tunnel, looked up now.</summary>
    private protected virtual async Task<ColituKillSwitch.Allowance> AllowedOutsideAsync()
    {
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
        return new ColituKillSwitch.Allowance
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
        await _killSwitchLock.WaitAsync();
        try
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
        }
        finally
        {
            _killSwitchLock.Release();
        }
        KillSwitchRecoveryPending = false;
        _killSwitchHeldAfterFailure = false;
        LogConnection($"Kill switch released ({reason})");
        return true;
    }

    /// <summary>True when the kill switch blocks and removing it needs the sudo password first.</summary>
    public bool KillSwitchNeedsPasswordToRelease => _killSwitch.IsEngaged && AppManager.Instance.LinuxSudoPwd.IsNullOrEmpty();
}
