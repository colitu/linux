using System.Diagnostics;
using Process = System.Diagnostics.Process;
using System.Net;
using System.Net.Sockets;

namespace v2rayN.Desktop.Services;

/// <summary>
/// Linux kill switch on nftables. While engaged, an output chain with a drop
/// policy lets through only loopback, Colitu's TUN interfaces, the local
/// network and DHCP, the VPN servers, the Colitu API, the public resolvers and the
/// physical interface's DNS servers (app only, UDP 53) (so
/// the tunnel can come back), each only for the user, protocol and ports that need
/// it (<see cref="Allowance"/>), and nothing else. The rules are installed with the sudo password the
/// TUN mode already asked for.
///
/// The switch fails closed: the rules stay in place when the app dies (crash,
/// kill -9, OOM). Only a deliberate release removes them: the user turning
/// protection off or quitting, a sign-out, the session ending, the
/// "--colitu-cleanup" command line, or removing the package. A root-written
/// marker in /run records that the rules are in place, so the next start knows
/// (without root) that it must re-adopt or remove them. /run and nftables rules
/// both disappear on reboot, so the marker never outlives the rules there.
/// </summary>
public sealed class ColituKillSwitch
{
    public const string Table = "colitu_killswitch";
    /// <summary>"&lt;uid&gt; &lt;pid&gt;" of the app that installed the rules; written by root, readable by everyone.</summary>
    public const string MarkerFile = "/run/colitu-killswitch.active";
    /// <summary>PID file of the auto-delete watcher used up to 1.1.2; stopped so an old one cannot remove new rules.</summary>
    private const string LegacyWatcherPidFile = "/run/colitu-killswitch.watch";
    private const string ProcessName = "ColituVPN";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Private, link-local and multicast ranges: printers, NAS, the router and DHCP keep working.</summary>
    internal static readonly string[] LocalNetworks4 = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10", "224.0.0.0/4", "255.255.255.255"];
    internal static readonly string[] LocalNetworks6 = ["fe80::/10", "fc00::/7", "ff00::/8"];
    internal static readonly string[] TunInterfaces = ["xray_tun", "singbox_tun"];

    private readonly Func<string, string, Task<(int ExitCode, string Error)>> _asRoot;

    /// <param name="asRoot">Runs a script as root with the password; the simulation tests replace it.</param>
    internal ColituKillSwitch(Func<string, string, Task<(int ExitCode, string Error)>>? asRoot = null) => _asRoot = asRoot ?? RunAsRootAsync;

    public bool IsEngaged { get; private set; }

    /// <summary>
    /// Takes over rules a previous run left in place (it crashed or was killed while
    /// they were engaged). They keep blocking until a reconnect replaces them or a
    /// release removes them.
    /// </summary>
    public void Adopt() => IsEngaged = true;

    /// <summary>
    /// Installs (or replaces) the rules. <paramref name="bypassNetworks"/> are split-tunneling
    /// addresses the user sends around the VPN; they stay reachable while it is down too.
    /// Throws when sudo refuses or nft fails.
    /// </summary>
    public async Task EngageAsync(Allowance allowed, IEnumerable<string>? bypassNetworks = null, bool allowLan = true)
    {
        var password = AppManager.Instance.LinuxSudoPwd;
        if (password.IsNullOrEmpty())
        {
            throw new InvalidOperationException("The kill switch needs the administrator password (TUN mode).");
        }
        var script = BuildEngageScript(allowed, Environment.ProcessId, bypassNetworks, allowLan, ColituHardening.CurrentUid());
        var (code, error) = await _asRoot(script, password);
        if (code != 0)
        {
            throw new InvalidOperationException($"nft exited with {code}: {error.Trim()}");
        }
        IsEngaged = true;
    }

    /// <summary>
    /// Removes the rules. False when they are still in place: without the sudo password
    /// (rules adopted from a crashed run) nothing can be removed, and a failed nft keeps
    /// the switch engaged rather than pretending the internet is open.
    /// </summary>
    public async Task<bool> ReleaseAsync()
    {
        if (!IsEngaged)
        {
            return true;
        }
        var password = AppManager.Instance.LinuxSudoPwd;
        if (password.IsNullOrEmpty())
        {
            return false;
        }
        try
        {
            var (code, error) = await _asRoot(ReleaseScript, password);
            if (code != 0)
            {
                Logging.SaveLog($"ColituKillSwitch.Release: exit {code}: {error.Trim()}");
                return false;
            }
            IsEngaged = false;
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.Release", ex);
            return false;
        }
    }

    public bool Release()
    {
        try
        {
            var task = Task.Run(ReleaseAsync);
            return task.Wait(CommandTimeout) && task.Result;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.Release", ex);
            return false;
        }
    }

    /// <summary>Link-local, multicast and broadcast: DHCP and neighbour discovery need them even without the local network.</summary>
    internal static readonly string[] LinkLocal4 = ["169.254.0.0/16", "224.0.0.0/4", "255.255.255.255"];
    internal static readonly string[] LinkLocal6 = ["fe80::/10", "ff00::/8"];

    /// <summary>
    /// The control plane the kill switch lets through outside the tunnel, split by who needs it
    /// and how, so each group gets only its own owner, protocol and ports. Every program of the
    /// logged-in user shares the app's uid, so anything open to that uid is open to a browser too.
    /// </summary>
    public sealed class Allowance
    {
        /// <summary>
        /// VPN servers (entry nodes, latency probe hosts). The cores (root, started through
        /// colitu-core-root) dial them on any port and protocol; the app only opens TCP connections
        /// to them (latency and transport probes on the servers' own ports).
        /// </summary>
        public IReadOnlyCollection<IPAddress> Servers { get; init; } = [];

        /// <summary>The panel API, mirror and endpoint-list hosts: only the app calls them, HTTPS on <see cref="ApiPorts"/>.</summary>
        public IReadOnlyCollection<IPAddress> Api { get; init; } = [];

        /// <summary>The TCP ports of the API URLs (443 unless a URL names another).</summary>
        public IReadOnlyCollection<int> ApiPorts { get; init; } = [443];

        /// <summary>
        /// Public resolvers. The cores' own lookups (bootstrap/direct DNS, DoH, DoT) are root only
        /// on 53, 443 and 853; the app reaches them only for DNS-over-HTTPS (TCP 443).
        /// </summary>
        public IReadOnlyCollection<IPAddress> Resolvers { get; init; } = [];

        /// <summary>
        /// The physical interface's own DNS servers (<see cref="ColituNetwork.AdapterDnsServers"/>):
        /// only the app, only UDP 53, for server names when both DoH services are blocked (China).
        /// </summary>
        public IReadOnlyCollection<IPAddress> AdapterResolvers { get; init; } = [];

        /// <summary>
        /// ColituGecko alpha: the entry addresses of the panel's Gecko configuration (a CDN entry's
        /// front name resolved). gecko-client runs as the app's user, so only that uid gets them,
        /// on the entries' own ports, TCP and UDP (QUIC).
        /// </summary>
        public IReadOnlyCollection<GeckoEntry> Gecko { get; init; } = [];
    }

    /// <summary>One Gecko entry address and its port.</summary>
    public sealed record GeckoEntry(IPAddress Address, int Port);

    /// <summary>The cores' DNS ports: plain DNS, DNS-over-HTTPS, DNS-over-TLS.</summary>
    internal const string CoreResolverTcpPorts = "{ 53, 443, 853 }";

    /// <summary>Older form: every address is treated as a VPN server.</summary>
    internal static string BuildEngageScript(IEnumerable<IPAddress> servers, int appPid, IEnumerable<string>? bypassNetworks = null, bool allowLan = true, uint? appUid = null) =>
        BuildEngageScript(new Allowance { Servers = servers.ToList() }, appPid, bypassNetworks, allowLan, appUid);

    /// <param name="allowed">The control plane: VPN servers, the panel API, the public resolvers.</param>
    /// <param name="appUid">
    /// The app's user. Root (the cores) and this uid get only what <see cref="Allowance"/> says they
    /// need; null drops the uid match for the app's share (kept for callers without a uid).
    /// </param>
    /// <param name="allowLan">The local network (printers, NAS, the router page); off keeps only link-local, multicast and DHCP.</param>
    internal static string BuildEngageScript(Allowance allowed, int appPid, IEnumerable<string>? bypassNetworks = null, bool allowLan = true, uint? appUid = null)
    {
        var resolvers = Normalize(allowed.Resolvers);
        // A server name that resolves to a public resolver (a tampered list) must not widen the resolver rules.
        var servers = Normalize(allowed.Servers).Where(address => !resolvers.Contains(address)).ToList();
        var api = Normalize(allowed.Api);
        // Plain DNS from the app: IPv4 resolvers of the physical interface only (loopback is open already).
        var adapterResolvers = Normalize(allowed.AdapterResolvers)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any))
            .ToList();
        var apiPorts = allowed.ApiPorts.Where(port => port is > 0 and <= 65535).Distinct().Order().ToList();
        if (apiPorts.Count == 0)
        {
            apiPorts.Add(443);
        }
        // Only well-formed networks reach root's nft (the list is user input); the parsed form is written.
        var bypass4 = new List<string>();
        var bypass6 = new List<string>();
        foreach (var network in bypassNetworks ?? [])
        {
            if (ColituSplitTunnel.TryNormalizeNetwork(network, out var normalized, out var family))
            {
                (family == AddressFamily.InterNetwork ? bypass4 : bypass6).Add(normalized);
            }
        }
        bypass4 = bypass4.Distinct().ToList();
        bypass6 = bypass6.Distinct().ToList();

        var rules = new StringBuilder();
        rules.Append($"table inet {Table} {{").Append('\n');
        // Whitelist check probes (AllowWhitelistProbesAsync): addresses the app resolved, each for 10 s.
        rules.Append($"  set {WhitelistProbeSet4} {{ type ipv4_addr; flags timeout; }}").Append('\n');
        rules.Append($"  set {WhitelistProbeSet6} {{ type ipv6_addr; flags timeout; }}").Append('\n');
        // TLS probes (AllowTlsProbesAsync): address and port pairs the app resolved, each for 10 s.
        rules.Append($"  set {TlsProbeSet4} {{ type ipv4_addr . inet_service; flags timeout; }}").Append('\n');
        rules.Append($"  set {TlsProbeSet6} {{ type ipv6_addr . inet_service; flags timeout; }}").Append('\n');
        rules.Append("  chain output {").Append('\n');
        rules.Append("    type filter hook output priority 0; policy drop;").Append('\n');
        rules.Append("    oifname \"lo\" accept").Append('\n');
        // Connections the TUN core deliberately sends around the tunnel (split tunneling,
        // Russian sites, the cores' own traffic) carry this mark; only root can set it.
        rules.Append($"    meta mark 0x{Global.LinuxTunDirectRoutingMark:x} accept").Append('\n');
        rules.Append($"    oifname {{ {string.Join(", ", TunInterfaces.Select(name => $"\"{name}\""))} }} accept").Append('\n');
        // DNS never leaves outside the tunnel: a resolver on the LAN or at the ISP would see the
        // names. System lookups go to the TUN's resolver (sing-tun registers it with
        // systemd-resolved, and LAN DNS is routed into the TUN and hijacked there); only a socket
        // bound to the physical interface gets here. Root keeps it for the cores' own lookups.
        // Residual risk: both DoH services are blocked in China and the system resolver can't
        // reach anything while these rules hold, so the app asks the physical interface's own DNS
        // servers for server names (ColituNetwork, only after DoH failed or stayed silent). This
        // accept comes before the drop and is limited to the app's uid, UDP 53 and those few
        // addresses (usually the router or the ISP's resolver), but every program of that user
        // shares the uid: one that sends its own plain DNS queries straight to them (not through
        // systemd-resolved) still leaks those names to the ISP outside the tunnel. TCP 53, every
        // other resolver and every other user stay blocked. The cores can't take this over: they
        // may dial only addresses the app resolved and let through here.
        if (appUid is { } dnsUid)
        {
            AppendAddressRule(rules, $"meta skuid {dnsUid} ", adapterResolvers, " udp dport 53");
        }
        rules.Append("    meta skuid != 0 udp dport 53 drop").Append('\n');
        rules.Append("    meta skuid != 0 tcp dport 53 drop").Append('\n');
        rules.Append($"    ip daddr {{ {string.Join(", ", allowLan ? LocalNetworks4 : LinkLocal4)} }} accept").Append('\n');
        rules.Append($"    ip6 daddr {{ {string.Join(", ", allowLan ? LocalNetworks6 : LinkLocal6)} }} accept").Append('\n');
        // DHCP by its client ports (only root can bind them), never "any program to port 67/547".
        rules.Append("    udp sport 68 udp dport 67 accept").Append('\n');
        rules.Append("    meta nfproto ipv6 udp sport 546 udp dport 547 accept").Append('\n');
        const string root = "meta skuid 0 ";
        var app = appUid is { } uid ? $"meta skuid {uid} " : "";
        // VPN servers: the cores on anything, the app only TCP (its probes). Without a uid the
        // older unrestricted rule stays.
        if (appUid is null)
        {
            AppendAddressRule(rules, "", servers, "");
        }
        else
        {
            AppendAddressRule(rules, root, servers, "");
            AppendAddressRule(rules, app + "meta l4proto tcp ", servers, "");
        }
        // The panel API: only the app, only HTTPS on the ports its URLs use. (An API host behind a
        // CDN shares its address with other sites on the same port; that much stays open to the user.)
        AppendAddressRule(rules, app, api, $" tcp dport {PortMatch(apiPorts)}");
        // ColituGecko alpha: gecko-client (the app's uid) dials the Gecko entries itself. In TUN mode its
        // connections also go out marked through the TUN's direct rule; these rules keep it working
        // when a mark is missing (never for any other address or port). Needs the uid.
        if (appUid is not null && allowed.Gecko.Count > 0)
        {
            var geckoAddresses = Normalize(allowed.Gecko.Where(entry => entry.Port is > 0 and <= 65535).Select(entry => entry.Address)).ToList();
            var geckoPorts = allowed.Gecko.Where(entry => entry.Port is > 0 and <= 65535).Select(entry => entry.Port).Distinct().Order().ToList();
            if (geckoAddresses.Count > 0 && geckoPorts.Count > 0)
            {
                AppendAddressRule(rules, app, geckoAddresses, $" tcp dport {PortMatch(geckoPorts)}");
                AppendAddressRule(rules, app, geckoAddresses, $" udp dport {PortMatch(geckoPorts)}");
            }
        }
        // Public resolvers: the cores' own lookups (root only), DNS / DoH / DoT.
        AppendAddressRule(rules, root, resolvers, " udp dport 53");
        AppendAddressRule(rules, root, resolvers, $" tcp dport {CoreResolverTcpPorts}");
        // Residual risk: the app resolves server and API names over DNS-over-HTTPS (ColituNetwork,
        // pinned addresses) while the tunnel is down, and the panel offers no resolver of its own to
        // go through instead. The rule is limited to the app's uid and TCP 443 on these few resolver
        // addresses, but every program of that user shares the uid: a browser's own DoH to these
        // resolvers can still leave outside the tunnel (the resolver sees the real IP and the names
        // asked). Plain DNS, DoT, QUIC and every other port and address stay blocked.
        AppendAddressRule(rules, app, resolvers, " tcp dport 443");
        // The whitelist check (TCP 443 to a few foreign and domestic sites, outside the tunnel): only
        // the app's uid, only the addresses it just resolved for one check, and only for 10 s each.
        if (appUid is { } probeUid)
        {
            rules.Append($"    meta skuid {probeUid} ip daddr @{WhitelistProbeSet4} tcp dport 443 accept").Append('\n');
            rules.Append($"    meta skuid {probeUid} ip6 daddr @{WhitelistProbeSet6} tcp dport 443 accept").Append('\n');
            // The TLS probes (ip_blocked classifier, panel measurement targets): only the app's uid, only TCP to
            // the exact address and port pairs it just resolved, for 10 s each.
            rules.Append($"    meta skuid {probeUid} ip daddr . tcp dport @{TlsProbeSet4} accept").Append('\n');
            rules.Append($"    meta skuid {probeUid} ip6 daddr . tcp dport @{TlsProbeSet6} accept").Append('\n');
        }
        // Networks the user excluded from the VPN: every program reaches them directly.
        if (bypass4.Count > 0)
        {
            rules.Append($"    ip daddr {{ {string.Join(", ", bypass4)} }} accept").Append('\n');
        }
        if (bypass6.Count > 0)
        {
            rules.Append($"    ip6 daddr {{ {string.Join(", ", bypass6)} }} accept").Append('\n');
        }
        rules.Append("  }").Append('\n');
        rules.Append("}").Append('\n');

        // An auto-delete watcher of an older version goes first (it would remove the new
        // table). Then the table is replaced in ONE nft transaction ("add" makes the delete
        // safe when there is none), so there is no moment without rules. Nothing watches
        // this app: the rules stay until a deliberate release. The marker tells the next
        // start (and the user's own account, without root) that they are in place.
        return $$"""
            set -e
            command -v nft >/dev/null 2>&1 || { echo "nft not found (install nftables)" >&2; exit 3; }
            {{StopLegacyWatcher}}
            nft -f - <<'COLITU_RULES'
            table inet {{Table}}
            delete table inet {{Table}}
            {{rules}}COLITU_RULES
            umask 022
            printf '%s %s\n' "${SUDO_UID:-0}" {{appPid}} > {{MarkerFile}}
            chmod 0644 {{MarkerFile}}
            exit 0
            """;
    }

    internal const string WhitelistProbeSet4 = "wlprobe4";
    internal const string WhitelistProbeSet6 = "wlprobe6";
    internal const int MaxWhitelistProbes = 16;
    internal const string WhitelistProbeTimeout = "10s";

    /// <summary>
    /// The whitelist check is about to probe <paramref name="addresses"/> (TCP 443) while the rules are
    /// engaged: they join the uid-scoped probe sets for 10 s. Quietly nothing when the switch is not
    /// engaged or there is no stored password (never a prompt); a failure is logged, never thrown.
    /// </summary>
    public async Task AllowWhitelistProbesAsync(IEnumerable<IPAddress> addresses)
    {
        if (!IsEngaged)
        {
            return;
        }
        var password = AppManager.Instance.LinuxSudoPwd;
        if (password.IsNullOrEmpty() || BuildWhitelistProbeScript(addresses) is not { } script)
        {
            return;
        }
        try
        {
            var (code, error) = await _asRoot(script, password);
            if (code != 0)
            {
                Logging.SaveLog($"ColituKillSwitch.AllowWhitelistProbes: exit {code}: {error.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.AllowWhitelistProbes", ex);
        }
    }

    /// <summary>Public unicast addresses only (no loopback, private, LAN, link-local, CGNAT or multicast), at most 16, IPv4-mapped as IPv4.</summary>
    internal static List<IPAddress> WhitelistProbeAddresses(IEnumerable<IPAddress> addresses) => addresses
        .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork
            ? ColituLatency.IsPublic(address)
            // IPv6: global unicast 2000::/3 only.
            : address.AddressFamily == AddressFamily.InterNetworkV6 && (address.GetAddressBytes()[0] & 0xE0) == 0x20)
        .Distinct()
        .Take(MaxWhitelistProbes)
        .ToList();

    /// <summary>Root script adding the addresses to the probe sets with a 10 s timeout; null when none is left.</summary>
    internal static string? BuildWhitelistProbeScript(IEnumerable<IPAddress> addresses)
    {
        var valid = WhitelistProbeAddresses(addresses);
        if (valid.Count == 0)
        {
            return null;
        }
        var script = new StringBuilder();
        script.Append("set -e").Append('\n');
        script.Append("command -v nft >/dev/null 2>&1 || exit 3").Append('\n');
        foreach (var (set, family) in new[] { (WhitelistProbeSet4, AddressFamily.InterNetwork), (WhitelistProbeSet6, AddressFamily.InterNetworkV6) })
        {
            var elements = valid.Where(address => address.AddressFamily == family).Select(address => $"{address} timeout {WhitelistProbeTimeout}").ToList();
            if (elements.Count > 0)
            {
                script.Append($"nft add element inet {Table} {set} {{ {string.Join(", ", elements)} }}").Append('\n');
            }
        }
        script.Append("exit 0").Append('\n');
        return script.ToString();
    }

    internal const string TlsProbeSet4 = "tlsprobe4";
    internal const string TlsProbeSet6 = "tlsprobe6";

    /// <summary>
    /// The TLS probe (TLS-PROBE-SPEC §1) is about to dial <paramref name="endpoints"/> while the rules are engaged:
    /// each address and port pair joins the uid-scoped TLS probe sets for 10 s. Quietly nothing when the switch is
    /// not engaged or there is no stored password (never a prompt); a failure is logged, never thrown.
    /// </summary>
    public async Task AllowTlsProbesAsync(IEnumerable<(IPAddress Address, int Port)> endpoints)
    {
        if (!IsEngaged)
        {
            return;
        }
        var password = AppManager.Instance.LinuxSudoPwd;
        if (password.IsNullOrEmpty() || BuildTlsProbeScript(endpoints) is not { } script)
        {
            return;
        }
        try
        {
            var (code, error) = await _asRoot(script, password);
            if (code != 0)
            {
                Logging.SaveLog($"ColituKillSwitch.AllowTlsProbes: exit {code}: {error.Trim()}");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.AllowTlsProbes", ex);
        }
    }

    /// <summary>Root script adding the pairs (public addresses only, ports 1-65535, at most 16) to the TLS probe sets for 10 s; null when none is left.</summary>
    internal static string? BuildTlsProbeScript(IEnumerable<(IPAddress Address, int Port)> endpoints)
    {
        var valid = endpoints
            .Where(item => item.Port is >= 1 and <= 65535)
            .Select(item => (Address: item.Address.IsIPv4MappedToIPv6 ? item.Address.MapToIPv4() : item.Address, item.Port))
            .Where(item => WhitelistProbeAddresses([item.Address]).Count == 1)
            .Distinct()
            .Take(MaxWhitelistProbes)
            .ToList();
        if (valid.Count == 0)
        {
            return null;
        }
        var script = new StringBuilder();
        script.Append("set -e").Append('\n');
        script.Append("command -v nft >/dev/null 2>&1 || exit 3").Append('\n');
        foreach (var (set, family) in new[] { (TlsProbeSet4, AddressFamily.InterNetwork), (TlsProbeSet6, AddressFamily.InterNetworkV6) })
        {
            var elements = valid.Where(item => item.Address.AddressFamily == family).Select(item => $"{item.Address} . {item.Port} timeout {WhitelistProbeTimeout}").ToList();
            if (elements.Count > 0)
            {
                script.Append($"nft add element inet {Table} {set} {{ {string.Join(", ", elements)} }}").Append('\n');
            }
        }
        script.Append("exit 0").Append('\n');
        return script.ToString();
    }

    /// <summary>Distinct, IPv4-mapped addresses as IPv4, IPv6 link-local left out (fe80::/10 is allowed already).</summary>
    private static List<IPAddress> Normalize(IEnumerable<IPAddress> addresses) => addresses
        .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork
            || (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal))
        .Distinct()
        .ToList();

    /// <summary>One rule per address family: "&lt;owner&gt;ip daddr { … }&lt;match&gt; accept"; nothing for an empty list.</summary>
    private static void AppendAddressRule(StringBuilder rules, string owner, IReadOnlyCollection<IPAddress> addresses, string match)
    {
        var v4 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToList();
        var v6 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).Select(a => a.ToString()).ToList();
        if (v4.Count > 0)
        {
            rules.Append($"    {owner}ip daddr {{ {string.Join(", ", v4)} }}{match} accept").Append('\n');
        }
        if (v6.Count > 0)
        {
            rules.Append($"    {owner}ip6 daddr {{ {string.Join(", ", v6)} }}{match} accept").Append('\n');
        }
    }

    private static string PortMatch(IReadOnlyList<int> ports) =>
        ports.Count == 1 ? ports[0].ToString(CultureInfo.InvariantCulture) : $"{{ {string.Join(", ", ports)} }}";

    /// <summary>Root shell script that removes the rules, the marker and an old watcher. Safe when none exist.</summary>
    internal static readonly string ReleaseScript =
        $"nft delete table inet {Table} 2>/dev/null || true\nrm -f {MarkerFile}\n{StopLegacyWatcher}\nexit 0\n";

    /// <summary>Stops the watcher of a version up to 1.1.2 (root shell snippet).</summary>
    private static string StopLegacyWatcher =>
        $"if [ -r {LegacyWatcherPidFile} ]; then pid=$(cat {LegacyWatcherPidFile}); case \"$pid\" in ''|*[!0-9]*) ;; *) kill \"$pid\" 2>/dev/null || true ;; esac; rm -f {LegacyWatcherPidFile}; fi";

    // ── Rules left by a previous run ───────────────────────────────────────
    /// <summary>
    /// True when the marker says the rules are in place and no running Colitu owns them,
    /// i.e. a previous run died while they were engaged. Rules of a Colitu that still runs
    /// (another user's session) are left alone.
    /// </summary>
    public static bool HasLeftoverRules()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }
        try
        {
            if (!File.Exists(MarkerFile))
            {
                return false;
            }
            var owner = ParseMarkerPid(File.ReadAllText(MarkerFile));
            return owner is not int pid || pid == Environment.ProcessId || !IsColituProcess(pid);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.HasLeftoverRules", ex);
            return false;
        }
    }

    /// <summary>The app PID from the marker ("uid pid"); null when unreadable.</summary>
    internal static int? ParseMarkerPid(string? text)
    {
        var parts = (text ?? "").Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid
            : null;
    }

    private static bool IsColituProcess(int pid)
    {
        try
        {
            var comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
            return string.Equals(comm, ProcessName, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Root shell script that stops VPN cores of a crashed run that still run as root
    /// (TUN mode starts them through sudo; they outlive the app and keep the TUN routes).
    /// Matches on the executable path, which must be under one of <paramref name="binPaths"/>.
    /// </summary>
    internal static string BuildStopOrphanCoresScript(params string[] binPaths)
    {
        var cases = string.Join("\n", binPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.TrimEnd('/') + "/")
            .Distinct(StringComparer.Ordinal)
            .Select(prefix => $"    {ShellQuote(prefix)}*) kill -9 \"${{p#/proc/}}\" 2>/dev/null || true ;;"));
        return $"""
            for p in /proc/[0-9]*; do
              exe=$(readlink "$p/exe" 2>/dev/null) || continue
              case "$exe" in
            {cases}
              esac
            done
            exit 0
            """;
    }

    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    // ── Command line: colitu-vpn --colitu-cleanup ──────────────────────────
    public const string CleanupArg = "--colitu-cleanup";

    /// <summary>
    /// Removes the kill switch rules (and an old watcher) from a terminal or a script, for
    /// when the app cannot start or was removed without its package scripts. As root it
    /// runs nft directly; otherwise through sudo in a terminal, or pkexec without one.
    /// Returns the process exit code.
    /// </summary>
    public static int RunCommandLineCleanup()
    {
        try
        {
            ProcessStartInfo startInfo;
            if (Environment.UserName == "root")
            {
                startInfo = new ProcessStartInfo(Global.LinuxBash);
            }
            else if (!Console.IsInputRedirected)
            {
                Console.WriteLine("Colitu VPN: removing the kill switch rules needs your administrator (sudo) password.");
                startInfo = new ProcessStartInfo(ColituShell.SystemBinary("sudo"));
                startInfo.ArgumentList.Add("--");
                startInfo.ArgumentList.Add(Global.LinuxBash);
            }
            else
            {
                startInfo = new ProcessStartInfo(ColituShell.SystemBinary("pkexec"));
                startInfo.ArgumentList.Add(Global.LinuxBash);
            }
            startInfo.UseShellExecute = false;
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(ReleaseScript);
            using var process = Process.Start(startInfo);
            if (process == null)
            {
                Console.Error.WriteLine("Colitu VPN: could not start the cleanup.");
                return 1;
            }
            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                Console.WriteLine("Colitu VPN: kill switch rules removed. The internet is no longer blocked by Colitu.");
            }
            else
            {
                Console.Error.WriteLine($"Colitu VPN: cleanup failed (exit {process.ExitCode}). Run: sudo nft delete table inet {Table}");
            }
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Colitu VPN: cleanup failed: {ex.Message}. Run: sudo nft delete table inet {Table}");
            return 1;
        }
    }

    /// <summary>Runs a bash script through sudo with the password on stdin.</summary>
    internal static async Task<(int ExitCode, string Error)> RunAsRootAsync(string script, string password)
    {
        var startInfo = new ProcessStartInfo(ColituShell.SystemBinary("sudo"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "-S", "-p", "", "--", Global.LinuxBash, "-c", script })
        {
            startInfo.ArgumentList.Add(arg);
        }
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("sudo could not be started.");
        await process.StandardInput.WriteLineAsync(password);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(CommandTimeout);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("sudo did not finish in time.");
        }
        return (process.ExitCode, await error);
    }

    /// <summary>Checks a sudo password without running anything (sudo -v).</summary>
    public static async Task<bool> VerifySudoPasswordAsync(string password)
    {
        try
        {
            var startInfo = new ProcessStartInfo(ColituShell.SystemBinary("sudo"))
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (var arg in new[] { "-S", "-k", "-p", "", "-v" })
            {
                startInfo.ArgumentList.Add(arg);
            }
            using var process = Process.Start(startInfo);
            if (process == null)
            {
                return false;
            }
            await process.StandardInput.WriteLineAsync(password);
            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(CommandTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituKillSwitch.VerifySudoPassword", ex);
            return false;
        }
    }

    /// <summary>True when sudo is installed, i.e. TUN mode (and the kill switch) can work here.</summary>
    public static bool SudoAvailable => OperatingSystem.IsLinux() && File.Exists(ColituShell.SystemBinary("sudo"));
}
