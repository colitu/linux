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

    private protected virtual async Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences)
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
            lock (_sessionGate)
            {
                _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = activeRouting.Id } };
            }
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
    private protected virtual void EnsureSudoForTun()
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

        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = null } };
        }
        SaveState();
    }
}
