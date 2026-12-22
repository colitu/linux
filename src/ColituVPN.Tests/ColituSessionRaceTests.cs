using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>The sign-in service over a fake panel: answers that come late, or not from the panel at all.</summary>
[Collection("ColituGecko sidecar")]
public sealed class ColituSessionRaceTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ColituAuthService _auth = (ColituAuthService)Activator.CreateInstance(typeof(ColituAuthService), nonPublic: true)!;
    private readonly FakePanel _panel = new();

    private sealed class FakePanel : HttpMessageHandler
    {
        /// <summary>Answers one path itself (null: the usual answer).</summary>
        public Func<string, string?, Task<HttpResponseMessage>?> Special = (_, _) => null;
        public string? LastBearer;
        public int Refreshes;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1", "");
            var bearer = LastBearer = request.Headers.Authorization?.Parameter;
            if (path == "/auth/refresh") Interlocked.Increment(ref Refreshes);
            if (Special(path, bearer) is { } answer) return answer;
            // The account is in the token: "….a" is the first one's, "….b" the second one's.
            var who = bearer?[^1..] ?? "?";
            return Task.FromResult(path switch
            {
                "/devices/register" => Json(new { id = $"device-{who}" }),
                "/me" => Json(new { id = $"user-{who}", email = $"{who}@example.test" }),
                "/me/entitlement" => Json(new { status = "active", plan = "test" }),
                _ => Json(new { })
            });
        }
    }

    public ColituSessionRaceTests()
    {
        typeof(ColituAuthService).GetField("_apiOverride", Private)!.SetValue(_auth, "https://panel.example.test/api/v1");
        typeof(ColituAuthService).GetField("_httpClient", Private)!.SetValue(_auth, new HttpClient(_panel));
    }

    public void Dispose()
    {
        typeof(ColituAuthService).GetMethod("ClearSession", Private)!.Invoke(_auth, null);
        _panel.Dispose();
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    /// <summary>A token of <paramref name="who"/> that ends now, or in an hour.</summary>
    private static string Token(string who, bool expired = false)
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(expired ? -5 : 60).ToUnixTimeSeconds();
        return $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"exp\":{exp},\"jti\":\"{Guid.NewGuid()}\"}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{who}";
    }

    private static HttpResponseMessage Tokens(string who, bool expired = false) =>
        Json(new { access_token = Token(who, expired), refresh_token = $"refresh-{who}" });

    private async Task SignInAsync(string who)
    {
        _panel.Special = (path, _) => path == "/auth/login" ? Task.FromResult(Tokens(who)) : null;
        (await _auth.LoginAsync($"{who}@example.test", "simulated")).Success.Should().BeTrue();
        _auth.CurrentUser!.Id.Should().Be($"user-{who}");
        _panel.Special = (_, _) => null;
    }

    private void ExpireAccessToken() =>
        typeof(ColituAuthService).GetField("_accessTokenExpiresAt", Private)!.SetValue(_auth, DateTimeOffset.UtcNow.AddMinutes(-1));

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ARefreshAnsweredByACaptivePortal_KeepsTheUserSignedIn(HttpStatusCode status)
    {
        await SignInAsync("a");
        ExpireAccessToken();
        _panel.Special = (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("<html>Log in to this Wi-Fi</html>") });
        (await _auth.ResumeAsync()).Should().Be(ColituStartupState.Offline);
        _auth.HasSession.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "DEVICE_REVOKED")]
    [InlineData(HttpStatusCode.NotFound, "DEVICE_NOT_FOUND")]
    [InlineData(HttpStatusCode.Forbidden, "ACCOUNT_BLOCKED")]
    [InlineData(HttpStatusCode.Unauthorized, "AUTH_REFRESH_REUSED")]
    public async Task ARefreshThePanelRefuses_SignsOut(HttpStatusCode status, string code)
    {
        await SignInAsync("a");
        ExpireAccessToken();
        _panel.Special = (_, _) => Task.FromResult(Json(new { error = new { code, message = "no" } }, status));
        (await _auth.ResumeAsync()).Should().Be(ColituStartupState.SignedOut);
        _auth.HasSession.Should().BeFalse();
    }

    [Fact]
    public async Task TwoCallersWithAnExpiredToken_RefreshOnce()
    {
        await SignInAsync("a");
        ExpireAccessToken();
        _panel.Special = (path, _) => path == "/auth/refresh" ? Late() : null;
        await Task.WhenAll(_auth.RefreshAccountAsync(), _auth.RefreshAccountAsync(), _auth.ResumeAsync());
        _panel.Refreshes.Should().Be(1, "the panel revokes the whole session when a refresh token is used twice");
        _auth.HasSession.Should().BeTrue();

        static async Task<HttpResponseMessage> Late()
        {
            await Task.Delay(30);
            return Tokens("a");
        }
    }

    [Fact]
    public async Task AccountDetailsThatArriveAfterSignOut_AreNotShown()
    {
        await SignInAsync("a");
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        _panel.Special = (path, _) => path == "/me/entitlement" ? answer.Task : null;
        var late = _auth.RefreshAccountAsync();
        await _auth.LogoutAsync();
        answer.SetResult(Json(new { status = "active", plan = "test" }));
        await Record.ExceptionAsync(() => late);
        _auth.CurrentUser.Should().BeNull();
        _auth.CurrentSubscription.Should().BeNull();
    }

    [Fact]
    public async Task AccountDetailsOfThePreviousAccount_DoNotReplaceTheNewOnes()
    {
        await SignInAsync("a");
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        _panel.Special = (path, _) => path == "/me/entitlement" ? answer.Task : null;
        var late = _auth.RefreshAccountAsync();
        await _auth.LogoutAsync();
        await SignInAsync("b");
        answer.SetResult(Json(new { status = "active", plan = "test" }));
        await Record.ExceptionAsync(() => late);
        _auth.CurrentUser!.Id.Should().Be("user-b");
    }

    [Fact]
    public async Task ARefusedRefreshOfThePreviousAccount_DoesNotSignTheNewOneOut()
    {
        await SignInAsync("a");
        ExpireAccessToken();
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        _panel.Special = (path, _) => path == "/auth/refresh" ? answer.Task : null;
        var resume = _auth.ResumeAsync();
        await _auth.LogoutAsync();
        await SignInAsync("b");
        answer.SetResult(Json(new { error = new { code = "SESSION_REVOKED", message = "no" } }, HttpStatusCode.Unauthorized));
        await resume;
        _auth.HasSession.Should().BeTrue();
        _auth.CurrentUser!.Id.Should().Be("user-b");
    }

    [Fact]
    public async Task TokensOfThePreviousAccount_DoNotReplaceTheNewOnes()
    {
        await SignInAsync("a");
        ExpireAccessToken();
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        _panel.Special = (path, _) => path == "/auth/refresh" ? answer.Task : null;
        var resume = _auth.ResumeAsync();
        // Signed in to another account without signing out first (the e-mail confirmation screen allows it).
        await SignInAsync("b");
        answer.SetResult(Tokens("a"));
        await resume;
        await _auth.RefreshAccountAsync();
        _panel.LastBearer.Should().EndWith(".b");
        _auth.CurrentUser!.Id.Should().Be("user-b");
    }
}
