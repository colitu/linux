using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>Browser sign-in (Google / Telegram): PKCE, state, URLs and the loopback listener.</summary>
public class ColituBrowserSignInTests
{
    private const string Verifier = "colitu-pkce-test-vector-0123456789abcdefghij";
    private const string Challenge = "ZrR0d9NfsN1hJCZ5IX0yoe8pG4s61drytBKEZRN_vLg";
    private static readonly string Code = new('A', 43);

    [Fact]
    public void Pkce_challenge_matches_the_spec_vector()
    {
        ColituBrowserSignIn.Challenge(Verifier).Should().Be(Challenge);
    }

    [Fact]
    public void Verifier_and_state_are_43_url_safe_chars_and_unique()
    {
        var v = ColituBrowserSignIn.NewVerifier();
        var s = ColituBrowserSignIn.NewState();
        Regex.IsMatch(v, "^[A-Za-z0-9_-]{43}$").Should().BeTrue();
        Regex.IsMatch(s, "^[A-Za-z0-9_-]{43}$").Should().BeTrue();
        v.Should().NotBe(s);
        ColituBrowserSignIn.NewState().Should().NotBe(s);
    }

    [Fact]
    public void Redirect_uri_is_loopback_ip_without_slash_or_query()
    {
        ColituBrowserSignIn.RedirectUri(54321).Should().Be("http://127.0.0.1:54321/colitu-signin");
    }

    [Fact]
    public void Start_urls_carry_the_encoded_confirm_path()
    {
        var redirect = ColituBrowserSignIn.RedirectUri(54321);
        var path = ColituBrowserSignIn.SignInPathAndQuery(Challenge, redirect, "state_1234567890ab");
        path.Should().Be("/app-signin?challenge=" + Challenge + "&redirect_uri=http%3A%2F%2F127.0.0.1%3A54321%2Fcolitu-signin&state=state_1234567890ab&platform=linux");

        var next = Uri.EscapeDataString(path);
        ColituBrowserSignIn.StartUrl("google", Challenge, redirect, "state_1234567890ab")
            .Should().Be("https://app.colitu.com/api/v1/web/auth/google/start?next=" + next);
        ColituBrowserSignIn.StartUrl("telegram", Challenge, redirect, "state_1234567890ab")
            .Should().Be("https://app.colitu.com/login?next=" + next);
        ColituBrowserSignIn.StartUrl("other", Challenge, redirect, "x").Should().BeNull();
        ColituShell.IsSafeLink(ColituBrowserSignIn.StartUrl("google", Challenge, redirect, "s"), allowMail: false).Should().BeTrue();
    }

    [Fact]
    public void ParseCallback_checks_method_path_state_and_code()
    {
        const string state = "expected-state-0123456789";
        ColituBrowserSignIn.ParseCallback($"GET /colitu-signin?code={Code}&state={state} HTTP/1.1", state, out var code)
            .Should().Be(ColituBrowserSignIn.CallbackResult.Ok);
        code.Should().Be(Code);

        ColituBrowserSignIn.ParseCallback($"GET /favicon.ico HTTP/1.1", state, out _).Should().Be(ColituBrowserSignIn.CallbackResult.NotFound);
        ColituBrowserSignIn.ParseCallback($"GET /colitu-signin/?code={Code}&state={state} HTTP/1.1", state, out _).Should().Be(ColituBrowserSignIn.CallbackResult.NotFound);
        ColituBrowserSignIn.ParseCallback($"POST /colitu-signin?code={Code}&state={state} HTTP/1.1", state, out _).Should().Be(ColituBrowserSignIn.CallbackResult.NotFound);
        ColituBrowserSignIn.ParseCallback($"GET /colitu-signin?code={Code}&state=wrong HTTP/1.1", state, out var c2).Should().Be(ColituBrowserSignIn.CallbackResult.BadRequest);
        c2.Should().BeNull();
        ColituBrowserSignIn.ParseCallback($"GET /colitu-signin?state={state} HTTP/1.1", state, out _).Should().Be(ColituBrowserSignIn.CallbackResult.BadRequest);
        ColituBrowserSignIn.ParseCallback($"GET /colitu-signin?code=short&state={state} HTTP/1.1", state, out _).Should().Be(ColituBrowserSignIn.CallbackResult.BadRequest);
    }

    [Fact]
    public async Task Listener_ignores_bad_requests_and_returns_the_code_for_the_right_one()
    {
        const string state = "expected-state-0123456789";
        using var listener = new ColituLoopbackListener(state, "<html>ok</html>");
        listener.Port.Should().BeInRange(1024, 65535);
        var wait = listener.WaitForCodeAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var baseUri = $"http://127.0.0.1:{listener.Port}";

        using (var r = await http.GetAsync(baseUri + "/favicon.ico"))
        {
            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
        using (var r = await http.GetAsync($"{baseUri}/colitu-signin?code={Code}&state=nope"))
        {
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        wait.IsCompleted.Should().BeFalse();

        using (var r = await http.GetAsync($"{baseUri}/colitu-signin?code={Code}&state={state}"))
        {
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            r.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
            r.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await r.Content.ReadAsStringAsync()).Should().Be("<html>ok</html>");
        }
        (await wait).Should().Be(Code);
    }

    [Fact]
    public async Task Listener_cancel_throws_and_timeout_returns_null()
    {
        using var cancelled = new ColituLoopbackListener("s", "x");
        using var cts = new CancellationTokenSource();
        var wait = cancelled.WaitForCodeAsync(TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel();
        await ((Func<Task>)(async () => await wait)).Should().ThrowAsync<OperationCanceledException>();

        using var timedOut = new ColituLoopbackListener("s", "x");
        (await timedOut.WaitForCodeAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None)).Should().BeNull();
    }
}
