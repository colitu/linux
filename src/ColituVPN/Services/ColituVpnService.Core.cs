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
}
