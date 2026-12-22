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
    /// <param name="primaryOnly">
    /// The connect check: with a warm spare in the config, probe through the <c>colitu-verify</c>
    /// inbound, which reaches the primary outbound only. Otherwise (and for recovery checks) the
    /// <c>colitu-check</c> inbound, the tunnel as a whole; never the routing rules.
    /// </param>
    private protected virtual async Task<ColituTrafficProbeResult> VerifyConnectionActiveAsync(ColituVpnServer? server, int rounds = 2, CancellationToken token = default, TimeSpan? roundTimeout = null, bool primaryOnly = false)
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
}
