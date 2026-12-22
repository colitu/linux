using System.Net.Http;
using System.Text.Json;

namespace v2rayN.Desktop.Services;

/// <summary>
/// Colitu's ad-blocking DNS-over-HTTPS servers, tried in order. They are Colitu's own nodes, so they
/// are not in the public source. The panel names them in the signed-in bootstrap
/// (<c>/client/bootstrap</c>, <c>ad_block.doh</c>) and the app keeps the last answer, so they can
/// change without a release. An empty list turns ad blocking off (the switch is hidden) until the
/// panel names servers again; an answer without the field (an older panel) changes nothing. No
/// answer kept yet: the list the package build embedded. No list at all: the switch is hidden.
/// When every server stops answering, <see cref="Health"/> pauses ad blocking and normal DNS is
/// used until one answers again (ticket f342d3d8: a dead resolver took the whole internet down).
/// </summary>
public static class ColituAdBlock
{
    private const int MaxServers = 8;
    private static readonly object Gate = new();
    private static string[]? _stored;
    private static bool _loaded;

    /// <summary>The list the package build embedded (assembly metadata "ColituAdBlockDoh"): the fallback.</summary>
    internal static readonly string[] Embedded = Parse(
        typeof(ColituAdBlock).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "ColituAdBlockDoh")?.Value);

    /// <summary>The panel's last non-empty list, else the embedded list.</summary>
    public static string[] Servers
    {
        get
        {
            lock (Gate)
            {
                if (!_loaded)
                {
                    _stored = Load(StorePath());
                    _loaded = true;
                }
                return _stored ?? Embedded;
            }
        }
    }

    public static bool Available => Servers.Length > 0;

    /// <summary>Whether the servers answer (this app run): a pause survives reconnects until a recheck succeeds.</summary>
    public static ColituAdBlockHealth Health { get; } = new();

    /// <summary>
    /// Keeps <c>ad_block.doh</c> of a bootstrap answer. An empty list is kept too (ad blocking off);
    /// an answer without the field leaves the kept list as it is. True when the list changed.
    /// </summary>
    public static bool Remember(JsonElement bootstrap, string? path = null)
    {
        if (ServersOf(bootstrap) is not { } servers)
        {
            return false;
        }
        lock (Gate)
        {
            var before = _loaded ? _stored : Load(path ?? StorePath());
            _loaded = true;
            if (before != null && before.SequenceEqual(servers, StringComparer.Ordinal))
            {
                _stored = before;
                return false;
            }
            _stored = servers;
            Health.Reset();
            try
            {
                ColituHardening.WritePrivateText(path ?? StorePath(), JsonSerializer.Serialize(servers));
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"ColituAdBlock.Remember: {ex.GetType().Name}");
            }
            return true;
        }
    }

    /// <summary><c>ad_block.doh</c> of a bootstrap answer (https URLs only); null when the answer has no such field.</summary>
    internal static string[]? ServersOf(JsonElement bootstrap)
    {
        if (bootstrap.ValueKind != JsonValueKind.Object
            || !bootstrap.TryGetProperty("ad_block", out var adBlock) || adBlock.ValueKind != JsonValueKind.Object
            || !adBlock.TryGetProperty("doh", out var doh) || doh.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        return Parse(string.Join(",", doh.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())));
    }

    /// <summary>Comma-separated https URLs: absolute, a host, no user info; at most <see cref="MaxServers"/>.</summary>
    internal static string[] Parse(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && string.IsNullOrEmpty(uri.UserInfo))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxServers)
            .ToArray();

    /// <summary>Tests: forget what was loaded so the next read comes from <paramref name="path"/>' answer.</summary>
    internal static void ResetForTest(string[]? stored)
    {
        lock (Gate)
        {
            _stored = stored;
            _loaded = true;
        }
    }

    /// <summary>
    /// One DoH question (RFC 8484 GET) to each server through the tunnel's local SOCKS port, all at
    /// once: true as soon as one answers with a DNS message, false when none does within
    /// <paramref name="timeout"/>.
    /// </summary>
    internal static async Task<bool> AnyServerAnswersAsync(IReadOnlyList<string> servers, int socksPort, System.Net.NetworkCredential? credentials,
        TimeSpan timeout, CancellationToken token = default)
    {
        if (servers.Count == 0)
        {
            return false;
        }
        using var handler = new SocketsHttpHandler
        {
            Proxy = new System.Net.WebProxy($"socks5://127.0.0.1:{socksPort}") { Credentials = credentials },
            UseProxy = true,
            ConnectTimeout = timeout
        };
        using var client = new HttpClient(handler) { Timeout = timeout };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout);
        var pending = servers.Select(url => AnswersAsync(client, url, budget.Token)).ToList();
        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            if (await finished)
            {
                budget.Cancel();
                return true;
            }
        }
        return false;
    }

    /// <summary>An A question for example.com, id 0x434F ("CO"), recursion desired.</summary>
    internal static readonly byte[] ProbeQuery =
    [
        0x43, 0x4F, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x07, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
        0x03, (byte)'c', (byte)'o', (byte)'m', 0x00, 0x00, 0x01, 0x00, 0x01
    ];

    /// <summary><paramref name="server"/> with the probe question as its <c>dns</c> parameter.</summary>
    internal static Uri ProbeUri(string server)
    {
        var builder = new UriBuilder(server);
        var dns = Convert.ToBase64String(ProbeQuery).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        builder.Query = string.IsNullOrEmpty(builder.Query) || builder.Query == "?" ? $"dns={dns}" : $"{builder.Query.TrimStart('?')}&dns={dns}";
        return builder.Uri;
    }

    /// <summary>A reply to the probe: our id, the response bit, at least a header.</summary>
    internal static bool IsProbeAnswer(ReadOnlySpan<byte> body) =>
        body.Length >= 12 && body[0] == ProbeQuery[0] && body[1] == ProbeQuery[1] && (body[2] & 0x80) != 0;

    private static async Task<bool> AnswersAsync(HttpClient client, string server, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ProbeUri(server));
            request.Headers.Accept.ParseAdd("application/dns-message");
            using var response = await client.SendAsync(request, token);
            return response.IsSuccessStatusCode && IsProbeAnswer(await response.Content.ReadAsByteArrayAsync(token));
        }
        catch
        {
            return false;
        }
    }

    private static string[]? Load(string path)
    {
        try
        {
            // "[]": the panel turned ad blocking off. A file that does not parse counts as none.
            return File.Exists(path) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) is { } kept
                ? Parse(string.Join(",", kept))
                : null;
        }
        catch
        {
            return null;
        }
    }

    // The user's private config folder (owner-only file).
    private static string StorePath() => ColituHardening.UserConfigPath("colitu-adblock-doh.json");
}
