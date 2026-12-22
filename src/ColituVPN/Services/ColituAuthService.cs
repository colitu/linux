using System.Diagnostics;
using Process = System.Diagnostics.Process;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace v2rayN.Desktop.Services;

/// <summary>
/// Account, token and device handling against the Colitu panel client API
/// (<c>https://api.colitu.com/api/v1</c>). The panel contract is documented in
/// the panel repository under <c>api/client/openapi.yaml</c>.
/// </summary>
public sealed class ColituAuthService
{
    public static ColituAuthService Instance { get; } = new();
    public const string ClientPlatform = "linux";
    /// <summary>Product version stamped by the build (package scripts pass -p:Version).</summary>
    public static readonly string ClientVersion = ReadClientVersion();
    public const string DefaultApiBaseUrl = "https://api.colitu.com/api/v1";
    public const string WebBaseUrl = "https://colitu.com";
    public const string SupportEmail = "support@colitu.com";

    /// <summary>Config formats and transports this build can run: Xray for TCP transports, sing-box for Hysteria2.</summary>
    private static readonly string[] SupportedConfigFormats = ["xray-mobile-v1"];
    private static readonly string[] SupportedProtocols = ["hysteria2", "vless-reality", "vless-xhttp", "trojan", "shadowsocks", "vless-ws", "vless-reality-relay"];

    // Direct to the panel: while the tunnel restarts the system proxy still points at the stopped core.
    private HttpClient _httpClient = CreateHttpClient();
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    // Refreshes run so far and the last one's outcome (both written under _refreshLock).
    private long _refreshAttempts;
    private ColituRefreshOutcome _lastRefreshOutcome;
    private readonly SemaphoreSlim _deviceLock = new(1, 1);
    private ColituSession _session = new();
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset? _accessTokenExpiresAt;

    /// <summary>
    /// Bumped by every sign-out. A request or token refresh that started under an older
    /// session must neither save tokens (the session would come back after sign-out) nor
    /// expire the session that replaced it (a new sign-in would be wiped).
    /// </summary>
    private long _sessionGeneration;

    /// <summary>
    /// Raised when the session can no longer be refreshed (revoked, device removed,
    /// account disabled). The UI must send the user back to the sign-in screen.
    /// </summary>
    public event Action<string?>? SessionExpired;

    /// <summary>
    /// Set when the panel answers DEVICE_OVER_LIMIT: the plan allows fewer devices and this
    /// one is paused. The app shows the paused screen and never connects by itself meanwhile.
    /// </summary>
    public ColituDevicePause? DevicePause { get; private set; }
    public event Action? DevicePauseChanged;

    internal void SetDevicePause(ColituDevicePause? pause)
    {
        var changed = (DevicePause == null) != (pause == null);
        DevicePause = pause;
        if (changed || pause != null)
        {
            DevicePauseChanged?.Invoke();
        }
    }

    /// <summary>
    /// "Use this device instead": the panel makes this device the active one and pauses
    /// the other(s). Afterwards connection settings can be fetched again.
    /// </summary>
    public async Task ActivateThisDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(_session.RegisteredDeviceId))
        {
            await EnsureDeviceRegisteredAsync(force: true);
        }
        await ActivateDeviceAsync(_session.RegisteredDeviceId);
    }

    /// <summary>
    /// Makes a paused device the active one (the panel pauses another to stay within the
    /// plan): POST /devices/{id}/activate with the bearer token and X-Device-ID.
    /// </summary>
    public async Task ActivateDeviceAsync(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ColituApiException(HttpStatusCode.Conflict, Loc.I["err.generic"], "DEVICE_NOT_REGISTERED");
        }
        using (await SendAuthorizedRequestAsync(() => JsonRequest(HttpMethod.Post, $"/devices/{Uri.EscapeDataString(id)}/activate", new { })))
        {
        }
        if (string.Equals(id, _session.RegisteredDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            SetDevicePause(null);
        }
        try
        {
            await LoadMeAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituAuthService.ActivateThisDevice account refresh", ex);
        }
    }

    private ColituAuthService()
    {
        _apiOverride = ResolveApiBaseOverride();
    }

    /// <summary>A developer/staging base (config file or debug environment): used alone, no failover and no list refresh.</summary>
    private readonly string? _apiOverride;

    /// <summary>The API base the next request starts with (the one that last worked, from the signed list or the built-in bases).</summary>
    public string ApiBaseUrl => _apiOverride ?? ColituEndpointList.Instance.UrlBase();

    /// <summary>Hosts the app talks to: they must stay reachable under the kill switch, failover targets included.</summary>
    public IEnumerable<string> PinnedUrls()
    {
        if (_apiOverride != null)
        {
            return [_apiOverride, WebBaseUrl];
        }
        return ColituEndpointList.Instance.PinnedUrls().Append(WebBaseUrl);
    }

    private bool IsKnownSessionBase(string? baseUrl)
    {
        if (_apiOverride != null)
        {
            return string.Equals(baseUrl, _apiOverride, StringComparison.OrdinalIgnoreCase);
        }
        return baseUrl != null && ColituEndpointList.Instance.KnownBases()
            .Contains(baseUrl.TrimEnd('/'), StringComparer.OrdinalIgnoreCase);
    }
    public ColituUser? CurrentUser { get; private set; }
    public ColituSubscription? CurrentSubscription { get; private set; }

    /// <summary>Persistent installation key sent as <c>device_key</c> during registration.</summary>
    public string DeviceId => BuildStableDeviceId();

    /// <summary>Device row id issued by the panel; sent as <c>X-Device-ID</c>.</summary>
    public string? RegisteredDeviceId => _session.RegisteredDeviceId;

    public string DeviceName => BuildDeviceName();

    /// <summary>True once a stored or new session exists on this computer.</summary>
    public bool HasSession => !string.IsNullOrWhiteSpace(_refreshToken);

    /// <summary>Set when the panel rejected the session saved on this computer.</summary>
    public bool SessionWasRevoked { get; private set; }

    /// <summary>
    /// Restores the saved session. The session is only dropped when the panel
    /// definitively rejects it (revoked, reused or device removed); being offline,
    /// rate limited or hitting a server error keeps the user signed in with the
    /// last known account details until the panel is reachable again.
    /// </summary>
    public async Task<ColituStartupState> InitializeAsync()
    {
        // Signed endpoint list: refreshed in the background, never delaying startup.
        if (_apiOverride == null)
        {
            ColituEndpointList.Instance.StartBackgroundRefresh();
            ColituEndpointList.Instance.StartSelfHeal();
        }
        LoadSession();
        if (string.IsNullOrWhiteSpace(_refreshToken))
        {
            return ColituStartupState.SignedOut;
        }

        // Sessions created against the retired API cannot be refreshed by the panel.
        if (!IsKnownSessionBase(_session.ApiBaseUrl))
        {
            ClearSession();
            return ColituStartupState.SignedOut;
        }

        CurrentUser = _session.CachedUser;
        CurrentSubscription = _session.CachedSubscription;
        return await ResumeAsync();
    }

    /// <summary>Re-validates the stored session against the panel (at startup and while offline).</summary>
    public async Task<ColituStartupState> ResumeAsync()
    {
        if (string.IsNullOrWhiteSpace(_refreshToken))
        {
            return ColituStartupState.SignedOut;
        }

        var generation = Interlocked.Read(ref _sessionGeneration);
        try
        {
            if (IsAccessTokenExpiring())
            {
                var outcome = await RefreshSingleFlightAsync(_accessToken);
                if (generation != Interlocked.Read(ref _sessionGeneration))
                {
                    // Signed out (or into another account) meanwhile: nothing to resume.
                    return HasSession ? ColituStartupState.Offline : ColituStartupState.SignedOut;
                }
                if (outcome == ColituRefreshOutcome.Terminal)
                {
                    ClearSession();
                    SessionWasRevoked = true;
                    return ColituStartupState.SignedOut;
                }
                if (outcome == ColituRefreshOutcome.Transient)
                {
                    return ColituStartupState.Offline;
                }
            }

            await EnsureDeviceRegisteredAsync();
            await LoadMeAsync();
            PendingVerification = false;
            return ColituStartupState.SignedIn;
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "EMAIL_NOT_VERIFIED")
        {
            MarkVerificationPending();
            return ColituStartupState.VerificationRequired;
        }
        catch (ColituApiException ex) when (ex.ErrorCode is ColituDevicePause.ErrorCode)
        {
            // Signed in, but this device is paused: the app shows the paused screen.
            return ColituStartupState.SignedIn;
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "SIGNED_OUT" || generation != Interlocked.Read(ref _sessionGeneration))
        {
            // The session was replaced while this ran; leave the new one alone.
            return HasSession ? ColituStartupState.Offline : ColituStartupState.SignedOut;
        }
        catch (ColituApiException ex) when (ex.Terminal || ex.ErrorCode is "SESSION_EXPIRED")
        {
            ClearSession();
            SessionWasRevoked = true;
            return ColituStartupState.SignedOut;
        }
        catch (Exception ex)
        {
            // Network failures, timeouts, 5xx and rate limits keep the user signed in.
            Logging.SaveLog("ColituAuthService.ResumeAsync", ex);
            return HasSession ? ColituStartupState.Offline : ColituStartupState.SignedOut;
        }
    }

    /// <summary>
    /// Tells the panel this app can show the two-factor code step; without it an account
    /// with 2FA gets MFA_REQUIRED_UPDATE_APP instead of a challenge.
    /// </summary>
    public const string FeaturesHeader = "X-Colitu-Features";
    public const string FeaturesValue = "mfa";

    /// <summary>
    /// Signs in with e-mail and password. An account with two-factor authentication
    /// answers with a challenge (<see cref="ColituAuthResult.RequiresMfa"/>): finish
    /// with <see cref="CompleteMfaLoginAsync"/>.
    /// </summary>
    public async Task<ColituAuthResult> LoginAsync(string email, string password)
    {
        return await AuthenticateAsync("/auth/login", new { email = email.Trim(), password }, email.Trim(), sendCode: true, mfaCapable: true);
    }

    /// <summary>Where a password-free sign-in came from (the panel's sign-up screening reads it).</summary>
    public const string EmailCodeSource = "app:linux";

    /// <summary>Body of POST /auth/email-code/start.</summary>
    internal static object EmailCodeStartBody(string email, string locale) => new { email = email.Trim(), locale };

    /// <summary>Body of POST /auth/email-code/verify (no invite: this app has no invite field).</summary>
    internal static object EmailCodeVerifyBody(string email, string code, string locale) =>
        new { email = email.Trim(), code = code.Trim(), locale, source = EmailCodeSource };

    /// <summary>
    /// Password-free sign-in, step 1: e-mails a 6-digit code. The panel answers 204 whether or
    /// not the address has an account (the account is opened when the code is checked).
    /// </summary>
    public async Task RequestSignInCodeAsync(string email)
    {
        using var response = await SendClientJsonAsync(HttpMethod.Post, "/auth/email-code/start", EmailCodeStartBody(email, Loc.I.Language), mfaCapable: true);
        await EnsureSuccessAsync(response);
    }

    /// <summary>
    /// Password-free sign-in, step 2: the code from the e-mail. Answers exactly like
    /// <see cref="LoginAsync"/> (tokens, a 2FA challenge, or an error).
    /// </summary>
    public async Task<ColituAuthResult> SignInWithCodeAsync(string email, string code)
    {
        return await AuthenticateAsync("/auth/email-code/verify", EmailCodeVerifyBody(email, code, Loc.I.Language), email.Trim(), sendCode: true, mfaCapable: true);
    }

    /// <summary>
    /// Google / Telegram sign-in through the system browser: PKCE + loopback redirect, then the
    /// code is exchanged like a password login (tokens, MFA challenge, device registration).
    /// Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    public async Task<ColituAuthResult> BrowserSignInAsync(string provider, CancellationToken ct)
    {
        var verifier = ColituBrowserSignIn.NewVerifier();
        var state = ColituBrowserSignIn.NewState();
        var page = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Colitu</title></head>"
            + "<body style=\"font-family:sans-serif;text-align:center;margin-top:20vh\"><p>"
            + System.Net.WebUtility.HtmlEncode(Loc.I["signin.done"]) + "</p></body></html>";
        string code;
        string redirect;
        using (var listener = new ColituLoopbackListener(state, page))
        {
            redirect = listener.RedirectUri;
            var url = ColituBrowserSignIn.StartUrl(provider, ColituBrowserSignIn.Challenge(verifier), redirect, state, Loc.I.Language);
            if (url == null || !ColituShell.OpenUrl(url, allowMail: false))
            {
                return ColituAuthResult.Fail(Loc.I["err.generic"]);
            }
            var got = await listener.WaitForCodeAsync(ColituBrowserSignIn.Lifetime, ct);
            if (got == null)
            {
                return ColituAuthResult.Fail(Loc.I["signin.err.failed"]);
            }
            code = got;
        }
        // One exchange attempt: the code is single use and a wrong verifier burns it.
        return await AuthenticateAsync("/auth/app-signin/exchange",
            new { code, code_verifier = verifier, redirect_uri = redirect, locale = Loc.I.Language },
            "", sendCode: true, mfaCapable: true);
    }

    /// <summary>
    /// Second sign-in step: the 6-digit code from the authenticator app, or a recovery
    /// code. Success is the same as a successful <see cref="LoginAsync"/>.
    /// </summary>
    public async Task<ColituAuthResult> CompleteMfaLoginAsync(string mfaToken, string code, string email)
    {
        return await AuthenticateAsync("/auth/login/mfa", new { mfa_token = mfaToken, code = code.Trim() }, email.Trim(), sendCode: true, mfaCapable: true);
    }

    public async Task<ColituAuthResult> RegisterAsync(string name, string email, string password)
    {
        // The panel account only carries an email address; the display name stays local.
        // Registration already e-mails the first code when verification is required.
        return await AuthenticateAsync("/auth/register", new { email = email.Trim(), password, locale = Loc.I.Language }, email.Trim(), sendCode: false);
    }

    /// <summary>E-mails a six-digit password reset code. Unknown addresses get the same answer.</summary>
    public async Task RequestPasswordResetAsync(string email)
    {
        using var response = await SendClientJsonAsync(HttpMethod.Post, "/auth/password/forgot", new { email = email.Trim(), locale = Loc.I.Language });
        await EnsureSuccessAsync(response);
    }

    /// <summary>
    /// Sets a new password with the e-mailed code. The panel signs the account
    /// out everywhere else and returns tokens for this computer.
    /// </summary>
    public async Task<ColituAuthResult> ResetPasswordAsync(string email, string code, string password)
    {
        return await AuthenticateAsync("/auth/password/reset", new { email = email.Trim(), code = code.Trim(), password }, email.Trim(), sendCode: true, mfaCapable: true);
    }

    /// <summary>True while the signed-in account still has to confirm its e-mail address.</summary>
    public bool PendingVerification { get; private set; }

    /// <summary>The address the verification code was sent to.</summary>
    public string? PendingEmail => _session.PendingEmail;

    /// <summary>E-mails a new six-digit code (the panel allows one a minute).</summary>
    public async Task SendVerificationCodeAsync()
    {
        using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, "/auth/email/send", new { locale = Loc.I.Language }), includeDevice: false);
        await EnsureSuccessAsync(response);
    }

    /// <summary>
    /// Confirms the code, then finishes what sign-in could not do before:
    /// registers this computer and loads the account (the trial starts now).
    /// </summary>
    public async Task VerifyEmailAsync(string code)
    {
        using (var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, "/auth/email/verify", new { code = code.Trim() }), includeDevice: false))
        {
            await EnsureSuccessAsync(response);
        }
        PendingVerification = false;
        _session.PendingEmail = null;
        await EnsureDeviceRegisteredAsync(force: true);
        await LoadMeAsync();
    }

    /// <summary>
    /// Checks whether the address was confirmed somewhere else (the website or
    /// another device) and, if so, finishes sign-in here. False while the
    /// account is still unconfirmed.
    /// </summary>
    public async Task<bool> TryCompleteVerificationAsync()
    {
        try
        {
            await EnsureDeviceRegisteredAsync(force: true);
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "EMAIL_NOT_VERIFIED")
        {
            return false;
        }
        PendingVerification = false;
        _session.PendingEmail = null;
        PersistSession();
        await LoadMeAsync();
        return true;
    }

    private void MarkVerificationPending()
    {
        PendingVerification = true;
        PersistSession();
    }

    public async Task<ColituAccount> LoadAccountAsync()
    {
        var me = await LoadMeAsync();
        var devices = await GetAuthorizedJsonAsync<ColituDeviceListDto>("/devices") ?? new();
        var currentId = RegisteredDeviceId;
        return new ColituAccount
        {
            User = me.User,
            Subscription = me.Subscription,
            Devices = (devices.Data ?? [])
                .Where(device => device.RevokedAt == null)
                .Select(device => new ColituDevice
                {
                    Id = device.Id,
                    Name = string.IsNullOrWhiteSpace(device.Name) ? "Device" : device.Name.Trim(),
                    Platform = device.Platform,
                    Current = string.Equals(device.Id, currentId, StringComparison.OrdinalIgnoreCase),
                    LastActiveAt = device.LastSeenAt ?? device.CreatedAt,
                    Paused = device.SuspendedAt != null
                })
                .ToList()
        };
    }

    /// <summary>
    /// Every API response is buffered before it is read: a larger one fails instead of filling the memory.
    /// Room for the largest legitimate body, a 50 MB support attachment.
    /// </summary>
    internal const long MaxResponseBytes = 64L << 20;

    private static HttpClient CreateHttpClient() => new(ColituCertPins.Pin(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        // The kill switch drops DNS to public upstream resolvers: dial the API's pinned addresses.
        ConnectCallback = ColituPinnedHosts.ConnectAsync
    }))
    { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = MaxResponseBytes };

    /// <summary>
    /// The tunnel just came up or went down. Keep-alive connections opened over the old route
    /// (through the TUN adapter, or around it) are dead now, and reusing one hangs until the
    /// 20 s timeout: start the next requests on fresh connections.
    /// </summary>
    public void ResetConnections()
    {
        var old = Interlocked.Exchange(ref _httpClient, CreateHttpClient());
        // Requests already in flight keep the old client; dispose it once they are done.
        _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => old.Dispose(), TaskScheduler.Default);
    }

    /// <summary>
    /// Colitu Passport (account-based, /client/passport…): any request with the session; the status and
    /// body come back as they are (status 0 when there is no session or no answer).
    /// </summary>
    public async Task<PassportResponse> SendPassportAsync(HttpMethod method, string path, object? body, CancellationToken token = default)
    {
        if (!HasSession)
        {
            return new PassportResponse(0, "");
        }
        try
        {
            using var response = await SendAuthorizedAsync(() => body == null ? new HttpRequestMessage(method, BuildUri(path)) : JsonRequest(method, path, body), token: token);
            return new PassportResponse((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Logging.SaveLog($"ColituAuthService.SendPassport {path}: {ex.GetType().Name}");
            return new PassportResponse(0, "");
        }
    }

    public async Task<T?> GetAuthorizedJsonAsync<T>(string path, CancellationToken token = default)
    {
        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, BuildUri(path)), token: token);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<T>(response);
    }

    public async Task<T?> PostAuthorizedJsonAsync<T>(string path, object body)
    {
        using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, path, body));
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<T>(response);
    }

    public async Task<T?> PutAuthorizedJsonAsync<T>(string path, object body, CancellationToken token = default)
    {
        using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Put, path, body), token: token);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync<T>(response);
    }

    /// <summary>Sends any request with the session's token (refreshing it once on 401) and throws on failure.</summary>
    public async Task<HttpResponseMessage> SendAuthorizedRequestAsync(Func<HttpRequestMessage> requestFactory)
    {
        var response = await SendAuthorizedAsync(requestFactory);
        try
        {
            await EnsureSuccessAsync(response);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public Uri ApiUri(string path) => BuildUri(path);

    /// <summary>The app's language as the Accept-Language of an API request (tr, en or ru).</summary>
    internal static HttpRequestMessage WithAppLanguage(HttpRequestMessage request)
    {
        if (!request.Headers.Contains("Accept-Language"))
        {
            request.Headers.TryAddWithoutValidation("Accept-Language", Loc.I.Language);
        }
        return request;
    }

    /// <summary>
    /// Tells the panel the app's language changed (PUT /client/locale), so the account's e-mails
    /// and notices follow it. Best effort: a panel without the endpoint, or no network, changes nothing.
    /// </summary>
    public async Task ReportLanguageAsync()
    {
        if (!HasSession)
        {
            return;
        }
        try
        {
            using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Put, "/client/locale", new { locale = Loc.I.Language }));
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituAuthService.ReportLanguage: {ex.GetType().Name}");
        }
    }

    public async Task<T?> ReadResponseJsonAsync<T>(HttpResponseMessage response) => await ReadJsonAsync<T>(response);

    public async Task PostAuthorizedAsync(string path, object body)
    {
        using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, path, body));
        await EnsureSuccessAsync(response);
    }

    public async Task RemoveDeviceAsync(string id)
    {
        using var response = await SendAuthorizedAsync(() =>
            new HttpRequestMessage(HttpMethod.Delete, BuildUri($"/devices/{Uri.EscapeDataString(id)}")));
        await EnsureSuccessAsync(response);
        if (string.Equals(id, RegisteredDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            ExpireSession("DEVICE_REVOKED");
        }
    }

    public async Task LogoutAsync()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_refreshToken))
            {
                using var response = await SendClientJsonAsync(HttpMethod.Post, "/auth/logout", new { refresh_token = _refreshToken });
            }
        }
        catch
        {
            // Logout is best-effort; local token removal is the important part.
        }

        ClearSession();
    }

    private async Task<ColituAuthResult> AuthenticateAsync(string path, object body, string email, bool sendCode, bool mfaCapable = false)
    {
        try
        {
            using var response = await SendClientJsonAsync(HttpMethod.Post, path, body, mfaCapable: mfaCapable);
            if (mfaCapable && response.StatusCode == HttpStatusCode.Forbidden
                && ParseMfaChallenge(response.StatusCode, await response.Content.ReadAsStringAsync()) is { } challenge)
            {
                return ColituAuthResult.Mfa(email, challenge.Token, challenge.ExpiresInSeconds, challenge.Method);
            }
            await EnsureSuccessAsync(response);
            var tokens = await ReadJsonAsync<ColituTokenDto>(response);
            if (string.IsNullOrWhiteSpace(tokens?.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken))
            {
                return ColituAuthResult.Fail("Sign-in response was incomplete.");
            }

            // Requests and refreshes still running for the previous session must not touch it.
            Interlocked.Increment(ref _sessionGeneration);
            // A new sign-in always re-registers this installation for the signed-in account.
            _session = new ColituSession { PendingEmail = email };
            PendingVerification = false;
            ColituGeckoStore.Instance.ForgetAccount();
            SaveTokens(tokens.AccessToken, tokens.RefreshToken);
            try
            {
                await EnsureDeviceRegisteredAsync(force: true);
                await LoadMeAsync();
                _session.PendingEmail = null;
                PersistSession();
            }
            catch (ColituApiException ex) when (ex.ErrorCode is "EMAIL_NOT_VERIFIED")
            {
                // Keep the tokens: the verification endpoints only need the account.
                MarkVerificationPending();
                if (sendCode)
                {
                    try
                    {
                        await SendVerificationCodeAsync();
                    }
                    catch (Exception sendError)
                    {
                        // A code sent less than a minute ago is still valid, and the
                        // verification screen offers "send again" for anything else.
                        Logging.SaveLog("ColituAuthService.SendVerificationCode", sendError);
                    }
                }
                return ColituAuthResult.Verification(email);
            }
            catch (ColituApiException ex) when (ex.ErrorCode is ColituDevicePause.ErrorCode)
            {
                // The password was right but the plan's devices are taken: keep the session so
                // the paused screen can offer "Use this device instead".
                CurrentUser ??= new ColituUser { Email = email, Name = DisplayNameFromEmail(email) };
                _session.PendingEmail = null;
                PersistSession();
                return ColituAuthResult.Ok(CurrentUser);
            }
            catch
            {
                ClearSession();
                throw;
            }

            return ColituAuthResult.Ok(CurrentUser);
        }
        catch (Exception ex)
        {
            return ColituAuthResult.Fail(UserMessage(ex), (ex as ColituApiException)?.ErrorCode);
        }
    }

    /// <summary>
    /// Reads a two-factor challenge: HTTP 403 with error code MFA_REQUIRED and an
    /// mfa_token. Null for any other answer (MFA_REQUIRED_UPDATE_APP included).
    /// </summary>
    internal static ColituMfaChallenge? ParseMfaChallenge(HttpStatusCode status, string? body)
    {
        if (status != HttpStatusCode.Forbidden || string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error))
            {
                return null;
            }
            var code = error.ValueKind switch
            {
                JsonValueKind.Object when error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
                JsonValueKind.String => error.GetString(),
                _ => null
            };
            if (code != "MFA_REQUIRED"
                || !root.TryGetProperty("mfa_token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String
                || tokenElement.GetString() is not { Length: > 0 } token)
            {
                return null;
            }
            var expiresIn = root.TryGetProperty("mfa_expires_in", out var expires) && expires.TryGetInt32(out var seconds) && seconds > 0
                ? seconds
                : 300;
            var method = root.TryGetProperty("mfa_method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String
                && string.Equals(methodElement.GetString(), ColituMfaChallenge.MethodEmail, StringComparison.OrdinalIgnoreCase)
                ? ColituMfaChallenge.MethodEmail
                : ColituMfaChallenge.MethodTotp;
            return new ColituMfaChallenge(token, expiresIn, method);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Registers (or refreshes) this installation on the panel. The call is
    /// idempotent: the panel reuses the device row for the same device key.
    /// </summary>
    private async Task EnsureDeviceRegisteredAsync(bool force = false)
    {
        if (!force && !string.IsNullOrWhiteSpace(_session.RegisteredDeviceId)
            && string.Equals(_session.RegisteredAppVersion, ClientVersion, StringComparison.Ordinal))
        {
            return;
        }

        await _deviceLock.WaitAsync();
        try
        {
            var body = new
            {
                device_key = DeviceId,
                name = Truncate(DeviceName, 100),
                platform = ClientPlatform,
                app_version = ClientVersion,
                os_version = Truncate(Environment.OSVersion.VersionString, 100),
                hardware_id = HardwareId,
                capabilities = new
                {
                    config_formats = SupportedConfigFormats,
                    protocols = SupportedProtocols
                }
            };
            using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, "/devices/register", body), includeDevice: false);
            await EnsureSuccessAsync(response);
            var device = await ReadJsonAsync<ColituDeviceDto>(response);
            if (string.IsNullOrWhiteSpace(device?.Id))
            {
                throw new ColituApiException(HttpStatusCode.BadGateway, "Device registration response was incomplete.", "DEVICE_REGISTRATION_INVALID");
            }

            _session.RegisteredDeviceId = device.Id;
            _session.RegisteredAppVersion = ClientVersion;
            PersistSession();
        }
        finally
        {
            _deviceLock.Release();
        }
    }

    /// <summary>Reloads the account and plan (after a purchase, or on the periodic refresh).</summary>
    public async Task RefreshAccountAsync()
    {
        await LoadMeAsync();
    }

    private async Task<ColituMeResponse> LoadMeAsync()
    {
        var generation = Interlocked.Read(ref _sessionGeneration);
        var me = await GetAuthorizedJsonAsync<ColituMeDto>("/me")
            ?? throw new ColituApiException(HttpStatusCode.BadGateway, "Account response was empty.", "INVALID_USER_RESPONSE");

        ColituEntitlementDto? entitlement = null;
        try
        {
            entitlement = await GetAuthorizedJsonAsync<ColituEntitlementDto>("/me/entitlement");
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "ENTITLEMENT_INACTIVE" or "ENTITLEMENT_EXPIRED")
        {
            entitlement = null;
        }

        if (generation != Interlocked.Read(ref _sessionGeneration))
        {
            // Signed out while the account was loading: don't show (or save) it again.
            throw new ColituApiException(HttpStatusCode.Unauthorized, Loc.I["auth.expired"], "SIGNED_OUT");
        }
        var subscription = MapSubscription(entitlement);
        CurrentUser = new ColituUser
        {
            Id = me.Id,
            Email = me.Email,
            Name = DisplayNameFromEmail(me.Email),
            EmailVerified = true,
            DeviceLimit = subscription.DeviceLimit,
            Company = me.Company is { Name: { Length: > 0 } companyName }
                ? new ColituCompany { Name = companyName, Role = me.Company.Role }
                : null
        };
        CurrentSubscription = subscription;
        _session.CachedUser = CurrentUser;
        _session.CachedSubscription = subscription;
        PersistSession();
        return new ColituMeResponse { User = CurrentUser, Subscription = subscription };
    }

    internal static ColituSubscription MapSubscription(ColituEntitlementDto? entitlement)
    {
        var status = entitlement?.Status?.Trim().ToLowerInvariant() ?? "inactive";
        var expiresAt = DateTimeOffset.TryParse(entitlement?.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
        if (status is "active" or "trialing" && expiresAt is { } end && end <= DateTimeOffset.UtcNow)
        {
            status = "expired";
        }
        var active = status is "active" or "trialing";
        var limitBytes = entitlement?.Traffic?.LimitBytes;
        return new ColituSubscription
        {
            PlanName = entitlement?.Plan,
            ProductId = entitlement?.Plan,
            Provider = "colitu",
            Status = status,
            Active = active,
            Premium = active,
            PremiumAllowed = active,
            Unlimited = active && limitBytes == null,
            Tier = active ? "premium" : "free",
            DeviceLimit = entitlement?.DeviceLimit ?? entitlement?.Devices?.Limit ?? 1,
            ExpiresAt = entitlement?.ExpiresAt,
            TrafficLimitBytes = limitBytes,
            TrafficUsedBytes = entitlement?.Traffic?.UsedBytes ?? 0,
            TrafficRemainingBytes = entitlement?.Traffic?.RemainingBytes,
            TrafficPeriodEnd = entitlement?.Traffic?.PeriodEnd,
            EndsAt = entitlement?.Text("ends_at") ?? entitlement?.ExpiresAt,
            NextPlan = entitlement?.NextPlanName(),
            NextDeviceLimit = entitlement?.NextDeviceLimit(),
            NextTrafficLimitBytes = entitlement?.NextTrafficLimitBytes(),
            DeviceCount = entitlement?.Devices?.Registered ?? entitlement?.Int("device_count", "devices_count", "registered_devices") ?? entitlement?.Devices?.Used,
            DevicesUsed = entitlement?.Devices?.Active ?? entitlement?.Devices?.Used ?? 0
        };
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> requestFactory, bool allowRefresh = true, bool includeDevice = true, CancellationToken token = default)
    {
        // Refresh proactively just before the access token expires so that
        // parallel requests do not all hit 401 and race each other to refresh.
        if (allowRefresh && IsAccessTokenExpiring() && !string.IsNullOrWhiteSpace(_refreshToken))
        {
            await RefreshSingleFlightAsync(_accessToken);
        }

        var generation = Interlocked.Read(ref _sessionGeneration);
        if (string.IsNullOrWhiteSpace(_accessToken) && string.IsNullOrWhiteSpace(_refreshToken))
        {
            // Signed out (a poll that was already running): don't send an anonymous request
            // whose 401 would end in "session expired".
            throw new ColituApiException(HttpStatusCode.Unauthorized, Loc.I["auth.expired"], "SIGNED_OUT");
        }

        var tokenUsed = _accessToken;
        var response = await SendApiAsync(() => PrepareAuthorized(requestFactory(), tokenUsed, includeDevice), token);
        if (response.StatusCode != HttpStatusCode.Unauthorized || !allowRefresh)
        {
            return response;
        }

        response.Dispose();
        var outcome = await RefreshSingleFlightAsync(tokenUsed);
        if (generation != Interlocked.Read(ref _sessionGeneration))
        {
            throw new ColituApiException(HttpStatusCode.Unauthorized, Loc.I["auth.expired"], "SIGNED_OUT");
        }
        if (outcome == ColituRefreshOutcome.Terminal)
        {
            ExpireSession("SESSION_EXPIRED");
            throw SessionExpiredException();
        }
        if (outcome == ColituRefreshOutcome.Transient)
        {
            throw new ColituApiException(
                HttpStatusCode.Unauthorized,
                "Could not refresh the session. Please check your connection and try again.",
                "REFRESH_FAILED");
        }

        var refreshedToken = _accessToken;
        return await SendApiAsync(() => PrepareAuthorized(requestFactory(), refreshedToken, includeDevice), token);
    }

    private HttpRequestMessage PrepareAuthorized(HttpRequestMessage request, string? token, bool includeDevice)
    {
        AddClientHeaders(request, includeDevice);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new("Bearer", token);
        }
        return request;
    }

    private enum ColituRefreshOutcome
    {
        Success,
        Transient,
        Terminal
    }

    private bool IsAccessTokenExpiring()
    {
        if (string.IsNullOrWhiteSpace(_accessToken)) return true;
        return _accessTokenExpiresAt != null
            && DateTimeOffset.UtcNow >= _accessTokenExpiresAt.Value - TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// Only one refresh runs at a time. Callers that lost the race reuse the
    /// token produced by the winning refresh instead of burning the (rotating)
    /// refresh token a second time; the panel revokes the whole token family on reuse.
    /// </summary>
    private async Task<ColituRefreshOutcome> RefreshSingleFlightAsync(string? tokenUsed)
    {
        var attemptsBefore = Interlocked.Read(ref _refreshAttempts);
        await _refreshLock.WaitAsync();
        try
        {
            var refreshedByOtherCaller = !string.IsNullOrWhiteSpace(_accessToken)
                && !string.Equals(_accessToken, tokenUsed, StringComparison.Ordinal)
                && !IsAccessTokenExpiring();
            if (refreshedByOtherCaller)
            {
                return ColituRefreshOutcome.Success;
            }

            // A refresh that ran while this caller waited could not reach the panel: share that
            // answer. Retrying once per waiting caller made the queue grow for as long as an
            // outage lasted (every attempt outlasts the polls that keep joining it).
            if (Interlocked.Read(ref _refreshAttempts) != attemptsBefore && _lastRefreshOutcome == ColituRefreshOutcome.Transient)
            {
                return ColituRefreshOutcome.Transient;
            }

            _lastRefreshOutcome = await RefreshLockedAsync();
            Interlocked.Increment(ref _refreshAttempts);
            return _lastRefreshOutcome;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<ColituRefreshOutcome> RefreshLockedAsync()
    {
        if (string.IsNullOrWhiteSpace(_refreshToken)) return ColituRefreshOutcome.Terminal;
        var generation = Interlocked.Read(ref _sessionGeneration);
        try
        {
            using var response = await SendClientJsonAsync(HttpMethod.Post, "/auth/refresh", new { refresh_token = _refreshToken }, includeDevice: true);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Revoked or reused refresh tokens cannot recover.
                return ColituRefreshOutcome.Terminal;
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // A removed device or blocked account can't recover either, but a 403/404 page from a
                // proxy, CDN or captive portal (no panel error code) must not sign the user out.
                return await ErrorCodeAsync(response) != null ? ColituRefreshOutcome.Terminal : ColituRefreshOutcome.Transient;
            }
            if (!response.IsSuccessStatusCode)
            {
                // Rate limits and server hiccups are retryable; keep the session.
                return ColituRefreshOutcome.Transient;
            }
            var tokens = await ReadJsonAsync<ColituTokenDto>(response);
            if (string.IsNullOrWhiteSpace(tokens?.AccessToken)) return ColituRefreshOutcome.Transient;
            // Signed out while the refresh was in flight: don't bring the session back.
            if (generation != Interlocked.Read(ref _sessionGeneration)) return ColituRefreshOutcome.Transient;
            SaveTokens(tokens.AccessToken, tokens.RefreshToken ?? _refreshToken!);
            return ColituRefreshOutcome.Success;
        }
        catch
        {
            return ColituRefreshOutcome.Transient;
        }
    }

    /// <summary>The panel's <c>error.code</c>; null when the answer is not the panel's.</summary>
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void ExpireSession(string? reason)
    {
        ClearSession();
        SessionExpired?.Invoke(reason);
    }

    private static ColituApiException SessionExpiredException()
    {
        return new ColituApiException(
            HttpStatusCode.Unauthorized,
            Loc.I["auth.expired"],
            "SESSION_EXPIRED",
            null,
            terminal: true);
    }

    private async Task<HttpResponseMessage> SendClientJsonAsync(HttpMethod method, string path, object body, bool includeDevice = false, bool mfaCapable = false)
    {
        return await SendApiAsync(() =>
        {
            var request = JsonRequest(method, path, body);
            AddClientHeaders(request, includeDevice);
            if (mfaCapable)
            {
                request.Headers.TryAddWithoutValidation(FeaturesHeader, FeaturesValue);
            }
            return request;
        }, CancellationToken.None);
    }

    /// <summary>
    /// Sends an API request. With the signed endpoint list it goes to the base that last worked and
    /// moves to the next one only after a network-level failure; any HTTP response ends the loop.
    /// A developer override base is used alone.
    /// </summary>
    private async Task<HttpResponseMessage> SendApiAsync(Func<HttpRequestMessage> requestFactory, CancellationToken token)
    {
        var http = _httpClient;
        var create = requestFactory;
        // Every API request names the language the app runs in: the panel keeps it as the account's
        // language, so codes, notices and support e-mails arrive in it (not only the sign-up language).
        requestFactory = () => WithAppLanguage(create());
        if (_apiOverride != null)
        {
            return await http.SendAsync(requestFactory(), token);
        }
        var list = ColituEndpointList.Instance;
        var known = list.KnownBases();
        var isGet = true;
        return await ColituEndpointList.SendWithFailoverAsync(
            list.Bases(),
            baseUrl =>
            {
                var request = requestFactory();
                isGet = request.Method == HttpMethod.Get;
                if (ColituApiRelays.IsRelay(baseUrl))
                {
                    var relay = list.Relay(baseUrl)
                        ?? throw new HttpRequestException(HttpRequestError.ConnectionError, "unknown relay");
                    if (request.RequestUri != null)
                    {
                        request.RequestUri = ColituEndpointList.Rebase(request.RequestUri, known, ColituApiRelays.RelayUri(relay.Prefix).AbsoluteUri);
                    }
                    return SendViaRelayAsync(ColituApiRelays.ClientFor(relay), request, http.Timeout, token);
                }
                if (request.RequestUri != null)
                {
                    request.RequestUri = ColituEndpointList.Rebase(request.RequestUri, known, baseUrl);
                }
                return http.SendAsync(request, token);
            },
            ex => ColituEndpointList.ShouldFailover(ex, isGet),
            list.RememberWorking,
            token);
    }

    /// <summary>A request through a relay client (which has no timeout of its own) with the caller's client timeout.</summary>
    private static async Task<HttpResponseMessage> SendViaRelayAsync(HttpClient relayClient, HttpRequestMessage request, TimeSpan timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            limit.CancelAfter(timeout);
        }
        try
        {
            return await relayClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            // Same shape as an HttpClient timeout, so the failover treats it the same way.
            throw new TaskCanceledException("relay request timed out", ex);
        }
    }

    private HttpRequestMessage JsonRequest(HttpMethod method, string path, object body)
    {
        return new HttpRequestMessage(method, BuildUri(path))
        {
            Content = JsonContent.Create(body)
        };
    }

    private void AddClientHeaders(HttpRequestMessage request, bool includeDevice)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", $"ColituVPN/{ClientVersion} (Linux)");
        if (includeDevice && !string.IsNullOrWhiteSpace(_session.RegisteredDeviceId))
        {
            request.Headers.TryAddWithoutValidation("X-Device-ID", _session.RegisteredDeviceId);
        }
    }

    private async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
        {
            return default;
        }
        return await response.Content.ReadFromJsonAsync<T>(_jsonOptions);
    }

    private void SaveTokens(string accessToken, string refreshToken)
    {
        _accessToken = accessToken;
        _refreshToken = refreshToken;
        _accessTokenExpiresAt = ParseJwtExpiry(accessToken);
        _session.AccessToken = Protect(accessToken);
        _session.RefreshToken = Protect(refreshToken);
        // The stable base, not whichever mirror answered: a failover must not sign the user out.
        _session.ApiBaseUrl = _apiOverride ?? DefaultApiBaseUrl;
        PersistSession();
    }

    private void PersistSession()
    {
        if (string.IsNullOrWhiteSpace(_session.RefreshToken))
        {
            return;
        }
        _session.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            // Write-then-rename so a crash or power loss never leaves a torn session file.
            ColituHardening.WritePrivateText(SessionPath(), JsonSerializer.Serialize(ForDisk(_session), _jsonOptions));
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituAuthService.PersistSession", ex);
        }
    }

    private void LoadSession()
    {
        try
        {
            if (!File.Exists(SessionPath())) return;
            _session = JsonSerializer.Deserialize<ColituSession>(File.ReadAllText(SessionPath()), _jsonOptions) ?? new();
            _accessToken = Unprotect(_session.AccessToken);
            _refreshToken = Unprotect(_session.RefreshToken);
            _accessTokenExpiresAt = ParseJwtExpiry(_accessToken);
            // Files before 1.5.1 kept the account details (e-mail, name) in plain text: rewritten encrypted.
            var plainProfile = string.IsNullOrEmpty(_session.Profile)
                && (_session.CachedUser != null || _session.CachedSubscription != null || _session.PendingEmail != null);
            if (!string.IsNullOrEmpty(_session.Profile))
            {
                RestoreProfile(_session);
            }
            if (plainProfile)
            {
                PersistSession();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituAuthService.LoadSession", ex);
            _session = new();
            _accessToken = null;
            _refreshToken = null;
        }
    }

    private void ClearSession()
    {
        Interlocked.Increment(ref _sessionGeneration);
        _session = new();
        _accessToken = null;
        _refreshToken = null;
        _accessTokenExpiresAt = null;
        PendingVerification = false;
        CurrentUser = null;
        CurrentSubscription = null;
        SetDevicePause(null);
        // The recovery set carries this account's server credentials.
        ColituVpnService.DeleteRecoverySet();
        ColituGeckoStore.Instance.ForgetAccount();
        try
        {
            if (File.Exists(SessionPath())) File.Delete(SessionPath());
        }
        catch
        {
            // Ignore local cleanup failures.
        }
    }

    /// <summary>
    /// True only in debug builds: release builds ignore both COLITU_API_BASE_URL and
    /// colitu-api.json, so nothing local can point the password and tokens elsewhere.
    /// </summary>
    internal static bool ApiBaseOverridesEnabled =>
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>The developer/staging override of the API base, null in normal use.</summary>
    private static string? ResolveApiBaseOverride()
    {
#if DEBUG
        // Release builds ignore the variable: anything that can set an environment
        // variable could otherwise send the password and tokens to any server.
        var env = Environment.GetEnvironmentVariable("COLITU_API_BASE_URL");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim().TrimEnd('/');

        // guiConfigs belongs to the user and is not readable by others (ColituHardening).
        var configPath = Utils.GetConfigPath("colitu-api.json");
        if (File.Exists(configPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                if (doc.RootElement.TryGetProperty("apiBaseUrl", out var value))
                {
                    var configured = value.GetString();
                    if (IsAllowedApiBaseUrl(configured)) return configured!.Trim().TrimEnd('/');
                }
            }
            catch
            {
                // Fall through to the production API.
            }
        }
#endif

        return null;
    }

    /// <summary>Passwords and tokens never travel in clear text: only https (or a local mock in debug builds).</summary>
    internal static bool IsAllowedApiBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }
#if DEBUG
        if (uri.IsLoopback) return true;
#endif
        return uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static string BuildStableDeviceId()
    {
        var seed = string.Join("|", new[]
        {
            "colitu-linux-device-v1",
            ColituHardening.MachineId(),
            Environment.MachineName,
            Environment.UserName
        }.Where(value => !string.IsNullOrWhiteSpace(value)));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return $"linux-stable-{Convert.ToHexString(hash).ToLowerInvariant()[..32]}";
    }

    /// <summary>
    /// A hash of the systemd machine id, shared by every user of this computer.
    /// The panel uses it only to stop the free trial being claimed again from
    /// the same computer; the raw id never leaves the device.
    /// </summary>
    private static string HardwareId
    {
        get
        {
            var machine = ColituHardening.MachineId().Trim().ToLowerInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes("colitu-hardware-v1|" + machine));
            return "linux-" + Convert.ToHexString(hash).ToLowerInvariant();
        }
    }

    private static string BuildDeviceName()
    {
        var machine = string.IsNullOrWhiteSpace(Environment.MachineName) ? "Linux PC" : Environment.MachineName.Trim();
        var user = string.IsNullOrWhiteSpace(Environment.UserName) ? null : Environment.UserName.Trim();
        return string.IsNullOrWhiteSpace(user) ? machine : $"{machine} ({user})";
    }

    private static string DisplayNameFromEmail(string? email)
    {
        var local = (email ?? "").Split('@')[0].Trim();
        return local.Length == 0 ? "Colitu user" : local;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private Uri BuildUri(string path)
    {
        return new Uri($"{ApiBaseUrl}{path}");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync();
        string? code = null;
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object)
                {
                    code = error.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
                    message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
                }
                else if (error.ValueKind == JsonValueKind.String)
                {
                    code = error.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error bodies (proxies, gateways) fall back to the status code below.
        }

        var terminal = code is "AUTH_REFRESH_REUSED" or "DEVICE_REVOKED" or "DEVICE_TOKEN_MISMATCH";
        int? retryAfter = response.Headers.RetryAfter?.Delta is { } delta ? (int)delta.TotalSeconds : null;
        if (code == "MFA_INVALID_CODE" && AttemptsLeft(body) is int attempts)
        {
            throw new ColituApiException(response.StatusCode, Loc.I.Format("mfa.err.invalidLeft", ("n", attempts)), code, null, false);
        }
        ColituDevicePause? pause = null;
        if (code == ColituDevicePause.ErrorCode)
        {
            pause = ColituDevicePause.Parse(body);
            Instance.SetDevicePause(pause);
        }
        throw new ColituApiException(response.StatusCode, FriendlyMessage(code, message, response.StatusCode), code, retryAfter, terminal) { DevicePause = pause };
    }

    /// <summary>attempts_left of a wrong 2FA code, when the panel sends it.</summary>
    internal static int? AttemptsLeft(string? body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body ?? "");
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("attempts_left", out var value)
                && value.TryGetInt32(out var attempts) && attempts >= 0 ? attempts : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string FriendlyMessage(string? code, string? message, HttpStatusCode status)
    {
        var loc = Loc.I;
        return code switch
        {
            "AUTH_INVALID_CREDENTIALS" => loc["err.credentials"],
            "MFA_INVALID_CODE" => loc["mfa.err.invalid"],
            "MFA_TOKEN_EXPIRED" => loc["mfa.err.expired"],
            "MFA_REQUIRED" => loc["mfa.err.required"],
            "MFA_REQUIRED_UPDATE_APP" => loc["mfa.err.updateApp"],
            ColituDevicePause.ErrorCode => loc["err.devicePaused"],
            "INVALID_REGISTRATION" => loc["err.registration"],
            "DISPOSABLE_EMAIL" => loc["err.disposableEmail"],
            "PASSWORD_BREACHED" => loc["err.passwordBreached"],
            "SIGNUP_IP_LIMIT" => loc["err.signupIpLimit"],
            "ACCOUNT_UNDER_REVIEW" => loc["err.accountUnderReview"],
            "SIGNUP_BLOCKED" => loc["err.signupBlocked"],
            "ACCOUNT_BLOCKED" => loc["err.accountBlocked"],
            "RATE_LIMITED" => loc["err.rateLimited"],
            "DEVICE_LIMIT_REACHED" or "DEVICE_LIMIT_EXCEEDED" => loc["err.deviceLimit"],
            "REGION_NOT_SUPPORTED" => loc["err.region"],
            "TRIAL_ALREADY_USED" => loc["err.trialUsed"],
            "EMAIL_NOT_VERIFIED" => loc["err.notVerified"],
            "VERIFICATION_CODE_INVALID" => loc["verify.err.invalid"],
            "INVALID_EMAIL" => loc["auth.err.email"],
            "VERIFICATION_CODE_EXPIRED" => loc["verify.err.expired"],
            "VERIFICATION_RATE_LIMITED" => loc["verify.err.wait"],
            "APP_SIGNIN_INVALID" => loc["signin.err.failed"],
            "AUTH_INVALID_PASSWORD" => loc["auth.err.password"],
            "EMAIL_DELIVERY_UNAVAILABLE" => loc["verify.err.mail"],
            "SUPPORT_FILE_TOO_LARGE" or "SUPPORT_FILE_TYPE" => loc["support.err.file"],
            "SUPPORT_UNAVAILABLE" => loc["support.err.unavailable"],
            "SUPPORT_CONVERSATION_CLOSED" => loc["support.closed"],
            "SUPPORT_INVALID_INPUT" => loc["support.err.subject"],
            "ENTITLEMENT_INACTIVE" or "ENTITLEMENT_EXPIRED" => loc["err.noPlan"],
            "QUOTA_EXCEEDED" => loc["err.quota"],
            "DEVICE_REVOKED" or "DEVICE_TOKEN_MISMATCH" or "AUTH_REFRESH_REUSED" or "AUTH_TOKEN_EXPIRED" => loc["auth.expired"],
            "NO_HEALTHY_NODES" or "CONFIG_NOT_AVAILABLE" or "INVALID_PREFERENCE" => loc["err.noServers"],
            _ when (int)status >= 500 => loc["err.network"],
            _ when !string.IsNullOrWhiteSpace(message) => char.ToUpperInvariant(message[0]) + message[1..] + ".",
            _ => loc["err.generic"]
        };
    }

    private static string UserMessage(Exception ex)
    {
        return ex is ColituApiException apiException
            ? apiException.Message
            : Loc.I["err.network"];
    }

    /// <summary>
    /// What is written to disk (owner-only file): the tokens (already encrypted) and the device
    /// fields as they are, and the account details (e-mail, name, plan) as one encrypted blob
    /// instead of plain text (as on Windows).
    /// </summary>
    internal static ColituSession ForDisk(ColituSession session) => new()
    {
        AccessToken = session.AccessToken,
        RefreshToken = session.RefreshToken,
        RegisteredDeviceId = session.RegisteredDeviceId,
        RegisteredAppVersion = session.RegisteredAppVersion,
        ApiBaseUrl = session.ApiBaseUrl,
        UpdatedAt = session.UpdatedAt,
        Profile = Protect(JsonSerializer.Serialize(new ColituSessionProfile
        {
            CachedUser = session.CachedUser,
            CachedSubscription = session.CachedSubscription,
            PendingEmail = session.PendingEmail
        }, ProfileJson))
    };

    private static readonly JsonSerializerOptions ProfileJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Fills the account details from the encrypted blob; they stay empty when it cannot be read.</summary>
    internal static void RestoreProfile(ColituSession session)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<ColituSessionProfile>(Unprotect(session.Profile) ?? "", ProfileJson);
            session.CachedUser = profile?.CachedUser;
            session.CachedSubscription = profile?.CachedSubscription;
            session.PendingEmail = profile?.PendingEmail;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituAuthService.RestoreProfile: {ex.GetType().Name}");
        }
        session.Profile = null;
    }

    private static string Protect(string value) => ColituHardening.Protect(value);

    private static string? Unprotect(string? value) => ColituHardening.Unprotect(value);

    private static DateTimeOffset? ParseJwtExpiry(string? token)
    {
        try
        {
            var parts = token?.Split('.');
            if (parts is not { Length: 3 }) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SessionPath() => ColituHardening.UserConfigPath("colitu-auth-session.json");

    private static string ReadClientVersion()
    {
        var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(ColituAuthService).Assembly;
        var informational = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        var version = (informational ?? assembly.GetName().Version?.ToString(3) ?? "").Split('+')[0].Trim();
        return System.Version.TryParse(version, out var parsed) ? parsed.ToString(3) : "2.1.0";
    }

    /// <summary>major*100 + minor*10 + patch, the scheme of latest.json's latestVersionCode.</summary>
    public static int VersionCode(string version)
    {
        return System.Version.TryParse(version, out var parsed)
            ? parsed.Major * 100 + parsed.Minor * 10 + Math.Max(0, parsed.Build)
            : 0;
    }
}

public sealed class ColituAuthResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    /// <summary>The panel's error code (MFA_INVALID_CODE, RATE_LIMITED, …) when there was one.</summary>
    public string? ErrorCode { get; init; }
    /// <summary>The password was right; the account wants its second factor (<see cref="MfaToken"/>).</summary>
    public bool RequiresMfa { get; init; }
    public string? MfaToken { get; init; }
    public int MfaExpiresInSeconds { get; init; }
    /// <summary>"totp" (authenticator app) or "email" (code mailed after an unfamiliar-country sign-in).</summary>
    public string MfaMethod { get; init; } = ColituMfaChallenge.MethodTotp;
    public bool MfaByEmail => MfaMethod == ColituMfaChallenge.MethodEmail;
    public ColituUser? User { get; init; }
    public bool RequiresEmailVerification { get; init; }
    public bool? VerificationEmailSent { get; init; }
    public string? Message { get; init; }

    public static ColituAuthResult Ok(ColituUser? user, bool? verificationEmailSent = null, string? message = null) => new()
    {
        Success = true,
        User = user,
        VerificationEmailSent = verificationEmailSent,
        Message = message
    };
    public static ColituAuthResult Fail(string error, string? errorCode = null) => new() { Success = false, Error = error, ErrorCode = errorCode };
    public static ColituAuthResult Mfa(string email, string token, int expiresInSeconds, string method = ColituMfaChallenge.MethodTotp) => new() { Success = true, RequiresMfa = true, MfaToken = token, MfaExpiresInSeconds = expiresInSeconds, MfaMethod = method, Message = email };
    public static ColituAuthResult Verification(string email) => new() { Success = true, RequiresEmailVerification = true, Message = email };
}

public sealed class ColituAccount
{
    public ColituUser? User { get; init; }
    public ColituSubscription? Subscription { get; init; }
    public List<ColituDevice> Devices { get; init; } = [];
}

public sealed class ColituUser
{
    public string? Id { get; set; }
    public string? Email { get; set; }
    public string? Name { get; set; }
    public string? Phone { get; set; }
    public bool EmailVerified { get; set; } = true;
    public int DeviceLimit { get; set; } = 1;
    /// <summary>The company seat of the account (GET /me "company"); null when the account has none.</summary>
    public ColituCompany? Company { get; set; }
}

public sealed class ColituCompany
{
    public string? Name { get; set; }
    /// <summary>"owner", "admin" or "member".</summary>
    public string? Role { get; set; }
}

public sealed class ColituSubscription
{
    public string? PlanName { get; set; }
    public string? ProductId { get; set; }
    public string? Provider { get; set; }
    public string? Status { get; set; }
    public bool Active { get; set; }
    public bool Premium { get; set; }
    public bool PremiumAllowed { get; set; }
    public bool Unlimited { get; set; }
    public string? Tier { get; set; }
    public ColituFreeQuota? FreeQuota { get; set; }
    public long DailyLimitBytes { get; set; }
    public int DeviceLimit { get; set; } = 1;
    public int DevicesUsed { get; set; }
    public string? ExpiresAt { get; set; }
    public long? TrafficLimitBytes { get; set; }
    public long TrafficUsedBytes { get; set; }
    public long? TrafficRemainingBytes { get; set; }
    /// <summary>End of the traffic period: the free plan's allowance comes back then.</summary>
    public string? TrafficPeriodEnd { get; set; }
    /// <summary>When the current trial or plan ends (ends_at; expires_at otherwise).</summary>
    public string? EndsAt { get; set; }
    /// <summary>The plan the account moves to afterwards ("free"), when the panel says.</summary>
    public string? NextPlan { get; set; }
    public int? NextDeviceLimit { get; set; }
    public long? NextTrafficLimitBytes { get; set; }
    /// <summary>Devices on the account, when the panel says.</summary>
    public int? DeviceCount { get; set; }
}

public sealed class ColituFreeQuota
{
    public long LimitBytes { get; set; }
    public long RemainingBytes { get; set; }
}

public sealed class ColituDevice
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public bool Current { get; set; }
    public string? Platform { get; set; }
    public string? LastActiveAt { get; set; }
    /// <summary>Paused by the plan's device limit (suspended_at); it can be activated instead of another.</summary>
    public bool Paused { get; set; }
}

/// <summary>Second sign-in step: the token that stands for the checked password, valid for a few minutes.</summary>
/// <summary>Method: "totp" (authenticator app, default) or "email" (6-digit code mailed after a sign-in from an unfamiliar country).</summary>
public sealed record ColituMfaChallenge(string Token, int ExpiresInSeconds, string Method = ColituMfaChallenge.MethodTotp)
{
    public const string MethodTotp = "totp";
    public const string MethodEmail = "email";
}

public sealed class ColituApiException(HttpStatusCode statusCode, string message, string? errorCode = null) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? ErrorCode { get; } = errorCode;
    public int? RetryAfterSeconds { get; }

    /// <summary>True when the API marked the failure unrecoverable (re-login required).</summary>
    public bool Terminal { get; }

    /// <summary>Details of DEVICE_OVER_LIMIT (this device is paused); null for other errors.</summary>
    public ColituDevicePause? DevicePause { get; init; }

    public ColituApiException(HttpStatusCode statusCode, string message, string? errorCode, int? retryAfterSeconds, bool terminal = false) : this(statusCode, message, errorCode)
    {
        RetryAfterSeconds = retryAfterSeconds;
        Terminal = terminal;
    }
}

internal sealed class ColituMeResponse
{
    public ColituUser? User { get; set; }
    public ColituSubscription? Subscription { get; set; }
}

public enum ColituStartupState
{
    SignedOut,
    SignedIn,
    /// <summary>Signed in, but the panel could not be reached; cached account details are shown.</summary>
    Offline,
    /// <summary>Signed in, but the e-mail address must be confirmed before this computer can be registered.</summary>
    VerificationRequired
}

internal sealed class ColituSession
{
    public ColituUser? CachedUser { get; set; }
    public ColituSubscription? CachedSubscription { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? RegisteredDeviceId { get; set; }
    public string? RegisteredAppVersion { get; set; }
    public string? ApiBaseUrl { get; set; }
    public string? PendingEmail { get; set; }
    /// <summary>On disk only: <see cref="CachedUser"/>, <see cref="CachedSubscription"/> and <see cref="PendingEmail"/>, encrypted.</summary>
    public string? Profile { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The account details of a <see cref="ColituSession"/>, kept encrypted on disk.</summary>
internal sealed class ColituSessionProfile
{
    public ColituUser? CachedUser { get; set; }
    public ColituSubscription? CachedSubscription { get; set; }
    public string? PendingEmail { get; set; }
}

// ── Panel wire formats (snake_case) ─────────────────────────────────────────

internal sealed class ColituTokenDto
{
    [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in")] public long ExpiresIn { get; set; }
}

internal sealed class ColituMeDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("company")] public ColituCompanyDto? Company { get; set; }
}

internal sealed class ColituCompanyDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("role")] public string? Role { get; set; }
}

internal sealed class ColituDeviceDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("platform")] public string? Platform { get; set; }
    [JsonPropertyName("app_version")] public string? AppVersion { get; set; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; set; }
    [JsonPropertyName("last_seen_at")] public string? LastSeenAt { get; set; }
    [JsonPropertyName("revoked_at")] public string? RevokedAt { get; set; }
    [JsonPropertyName("suspended_at")] public string? SuspendedAt { get; set; }
    [JsonPropertyName("suspended_reason")] public string? SuspendedReason { get; set; }
}

internal sealed class ColituDeviceListDto
{
    [JsonPropertyName("data")] public List<ColituDeviceDto>? Data { get; set; }
}

internal sealed class ColituEntitlementDto
{
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; set; }
    [JsonPropertyName("device_limit")] public int? DeviceLimit { get; set; }
    [JsonPropertyName("traffic")] public ColituTrafficDto? Traffic { get; set; }
    [JsonPropertyName("devices")] public ColituDeviceCountDto? Devices { get; set; }

    /// <summary>
    /// Newer fields (ends_at, next_plan, next_device_limit, device_count, …) are read from
    /// here, tolerantly: a missing or differently typed field is simply unknown.
    /// </summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    internal string? Text(params string[] names)
    {
        foreach (var name in names)
        {
            if (Extra != null && Extra.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }
        return null;
    }

    internal int? Int(params string[] names) => Number(Extra, names) is double value && value >= 0 && value <= int.MaxValue ? (int)value : null;

    /// <summary>"free", from next_plan as a string or as an object with a name.</summary>
    internal string? NextPlanName()
    {
        if (Extra == null || !Extra.TryGetValue("next_plan", out var next))
        {
            return null;
        }
        return next.ValueKind switch
        {
            JsonValueKind.String => next.GetString(),
            JsonValueKind.Object => StringIn(next, "name", "plan", "id", "code"),
            _ => null
        };
    }

    internal int? NextDeviceLimit()
    {
        var direct = Int("next_device_limit");
        if (direct != null)
        {
            return direct;
        }
        return NextPlanObject() is { } plan && Number(plan, "device_limit") is double value && value >= 0 ? (int)value : null;
    }

    internal long? NextTrafficLimitBytes()
    {
        if (Number(Extra, "next_traffic_limit_bytes", "next_limit_bytes", "next_monthly_limit_bytes") is double bytes && bytes > 0)
        {
            return (long)bytes;
        }
        if (Number(Extra, "next_traffic_limit_gb", "next_traffic_gb", "next_monthly_gb") is double gb && gb > 0)
        {
            return (long)(gb * 1_000_000_000);
        }
        if (NextPlanObject() is { } plan)
        {
            if (Number(plan, "traffic_limit_bytes", "limit_bytes", "monthly_limit_bytes") is double planBytes && planBytes > 0)
            {
                return (long)planBytes;
            }
            if (Number(plan, "traffic_limit_gb", "traffic_gb", "monthly_gb") is double planGb && planGb > 0)
            {
                return (long)(planGb * 1_000_000_000);
            }
        }
        return null;
    }

    private Dictionary<string, JsonElement>? NextPlanObject()
    {
        if (Extra == null || !Extra.TryGetValue("next_plan", out var next) || next.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return next.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static string? StringIn(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }

    private static double? Number(Dictionary<string, JsonElement>? fields, params string[] names)
    {
        if (fields == null)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (fields.TryGetValue(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                {
                    return number;
                }
                if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed;
                }
            }
        }
        return null;
    }
}

internal sealed class ColituTrafficDto
{
    [JsonPropertyName("upload_bytes")] public long UploadBytes { get; set; }
    [JsonPropertyName("download_bytes")] public long DownloadBytes { get; set; }
    [JsonPropertyName("used_bytes")] public long UsedBytes { get; set; }
    [JsonPropertyName("limit_bytes")] public long? LimitBytes { get; set; }
    [JsonPropertyName("remaining_bytes")] public long? RemainingBytes { get; set; }
    [JsonPropertyName("period_start")] public string? PeriodStart { get; set; }
    [JsonPropertyName("period_end")] public string? PeriodEnd { get; set; }
}

internal sealed class ColituDeviceCountDto
{
    [JsonPropertyName("used")] public int Used { get; set; }
    [JsonPropertyName("limit")] public int? Limit { get; set; }
    [JsonPropertyName("active")] public int? Active { get; set; }
    [JsonPropertyName("suspended")] public int? Suspended { get; set; }
    [JsonPropertyName("registered")] public int? Registered { get; set; }
}
