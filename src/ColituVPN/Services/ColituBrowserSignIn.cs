using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace v2rayN.Desktop.Services;

/// <summary>
/// Sign-in through the system browser (Google / Telegram): PKCE pair, state, URLs and the
/// loopback listener that receives <c>http://127.0.0.1:port/colitu-signin?code=…&amp;state=…</c>.
/// Pure helpers, no UI. Code, verifier and state are never logged.
/// </summary>
public static class ColituBrowserSignIn
{
    public const string AppBaseUrl = "https://app.colitu.com";
    public const string CallbackPath = "/colitu-signin";
    public const string Platform = "linux";
    public const int CodeLength = 43;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public const string ProviderGoogle = "google";
    public const string ProviderTelegram = "telegram";

    private static string RandomToken()
    {
        return Base64Url(RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>32 random bytes, base64url without padding (43 characters).</summary>
    public static string NewVerifier() => RandomToken();

    /// <summary>32 random bytes, base64url without padding (43 characters).</summary>
    public static string NewState() => RandomToken();

    /// <summary>base64url(SHA-256(ASCII verifier)) without padding.</summary>
    public static string Challenge(string verifier)
    {
        return Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    }

    public static string Base64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string RedirectUri(int port) => $"http://127.0.0.1:{port}{CallbackPath}";

    /// <summary>Path and query of the confirm page on the site (what <c>next</c> carries).</summary>
    public static string SignInPathAndQuery(string challenge, string redirectUri, string state, string lang = "")
    {
        return "/app-signin?challenge=" + Uri.EscapeDataString(challenge)
            + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
            + "&state=" + Uri.EscapeDataString(state)
            + "&platform=" + Platform + LangParam(lang);
    }

    /// <summary>"&amp;lang=xx": the site pages speak the app's language, not the browser's.</summary>
    private static string LangParam(string lang) =>
        lang.Length == 2 && lang.All(char.IsAsciiLetterLower) ? "&lang=" + lang : "";

    /// <summary>Google goes straight to Google; Telegram uses the site's sign-in page. Null for an unknown provider.</summary>
    public static string? StartUrl(string provider, string challenge, string redirectUri, string state, string lang = "")
    {
        var next = Uri.EscapeDataString(SignInPathAndQuery(challenge, redirectUri, state, lang));
        return provider switch
        {
            ProviderGoogle => AppBaseUrl + "/api/v1/web/auth/google/start?next=" + next,
            ProviderTelegram => AppBaseUrl + "/login?next=" + next + LangParam(lang),
            _ => null
        };
    }

    public enum CallbackResult
    {
        Ok,
        NotFound,
        BadRequest
    }

    /// <summary>Checks one request line (<c>GET /colitu-signin?code=…&amp;state=… HTTP/1.1</c>).</summary>
    public static CallbackResult ParseCallback(string? requestLine, string expectedState, out string? code)
    {
        code = null;
        if (string.IsNullOrEmpty(requestLine))
        {
            return CallbackResult.BadRequest;
        }
        var parts = requestLine.Split(' ');
        if (parts.Length < 2 || parts[0] != "GET")
        {
            return CallbackResult.NotFound;
        }
        var target = parts[1];
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        if (path != CallbackPath)
        {
            return CallbackResult.NotFound;
        }
        string? gotCode = null, gotState = null;
        if (q >= 0)
        {
            foreach (var pair in target[(q + 1)..].Split('&'))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                string key, value;
                try
                {
                    key = Uri.UnescapeDataString(pair[..eq]);
                    value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
                catch (UriFormatException)
                {
                    continue;
                }
                if (key == "code")
                {
                    gotCode ??= value;
                }
                else if (key == "state")
                {
                    gotState ??= value;
                }
            }
        }
        if (gotState == null || !StateEquals(gotState, expectedState))
        {
            return CallbackResult.BadRequest;
        }
        if (gotCode == null || !IsCode(gotCode))
        {
            return CallbackResult.BadRequest;
        }
        code = gotCode;
        return CallbackResult.Ok;
    }

    public static bool StateEquals(string got, string expected)
    {
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(got), Encoding.UTF8.GetBytes(expected));
    }

    public static bool IsCode(string value)
    {
        if (value.Length != CodeLength)
        {
            return false;
        }
        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// One-shot loopback HTTP listener on 127.0.0.1 (OS-chosen port). A raw <see cref="TcpListener"/>,
/// not HttpListener: http.sys needs URL ACLs. Only the right path + state + code counts; anything
/// else is answered 404/400 with an empty body and the listener keeps waiting.
/// </summary>
public sealed class ColituLoopbackListener : IDisposable
{
    private const int MaxRequestBytes = 8 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private readonly TcpListener _listener;
    private readonly string _state;
    private readonly string _successHtml;

    public int Port { get; }
    public string RedirectUri => ColituBrowserSignIn.RedirectUri(Port);

    public ColituLoopbackListener(string state, string successHtml)
    {
        _state = state;
        _successHtml = successHtml;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(8);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    /// <summary>Waits for the callback; returns the code, or null after the timeout. Throws OperationCanceledException on cancel.</summary>
    public async Task<string?> WaitForCodeAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptLoop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && !found.Task.IsCompleted)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cts.Token);
                }
                catch
                {
                    return;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var code = await HandleAsync(client, cts.Token);
                        if (code != null)
                        {
                            found.TrySetResult(code);
                        }
                    }
                    catch
                    {
                        // A broken connection never ends the wait.
                    }
                    finally
                    {
                        client.Dispose();
                    }
                });
            }
        });

        try
        {
            using var reg = cts.Token.Register(() => found.TrySetCanceled());
            return await found.Task;
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return null; // timeout
        }
        finally
        {
            cts.Cancel();
            _listener.Stop();
            await acceptLoop.ConfigureAwait(false);
        }
    }

    private async Task<string?> HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        read.CancelAfter(ReadTimeout);
        var stream = client.GetStream();
        var buffer = new byte[MaxRequestBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), read.Token);
            if (n == 0)
            {
                break;
            }
            total += n;
            if (HeadersDone(buffer, total))
            {
                break;
            }
        }
        var text = Encoding.ASCII.GetString(buffer, 0, total);
        var eol = text.IndexOf("\r\n", StringComparison.Ordinal);
        var line = eol < 0 ? (text.IndexOf('\n') is var nl and >= 0 ? text[..nl] : text) : text[..eol];
        var result = ColituBrowserSignIn.ParseCallback(line.TrimEnd('\r'), _state, out var code);
        byte[] reply;
        switch (result)
        {
            case ColituBrowserSignIn.CallbackResult.Ok:
                var body = Encoding.UTF8.GetBytes(_successHtml);
                var head = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nConnection: close\r\nCache-Control: no-store\r\n"
                    + $"Content-Length: {body.Length}\r\n\r\n";
                reply = [.. Encoding.ASCII.GetBytes(head), .. body];
                break;
            case ColituBrowserSignIn.CallbackResult.NotFound:
                reply = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                break;
            default:
                reply = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                break;
        }
        await stream.WriteAsync(reply, read.Token);
        await stream.FlushAsync(read.Token);
        return result == ColituBrowserSignIn.CallbackResult.Ok ? code : null;
    }

    private static bool HeadersDone(byte[] buffer, int length)
    {
        for (var i = 3; i < length; i++)
        {
            if (buffer[i - 3] == '\r' && buffer[i - 2] == '\n' && buffer[i - 1] == '\r' && buffer[i] == '\n')
            {
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        try
        {
            _listener.Stop();
        }
        catch
        {
            // Already stopped.
        }
    }
}
