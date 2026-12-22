using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>Password-free sign-in (POST /auth/email-code/start and /verify): the request bodies.</summary>
public class ColituEmailCodeSignInTests
{
    private static JsonElement Sent(object body)
    {
        // Serialized the way JsonRequest sends it (JsonContent.Create, web defaults).
        var json = JsonContent.Create(body).ReadAsStringAsync().GetAwaiter().GetResult();
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Fact]
    public void StartBody_IsEmailAndLocale()
    {
        var body = Sent(ColituAuthService.EmailCodeStartBody("  user@example.com ", "tr"));
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("email", "locale");
        body.GetProperty("email").GetString().Should().Be("user@example.com");
        body.GetProperty("locale").GetString().Should().Be("tr");
    }

    [Fact]
    public void VerifyBody_CarriesCodeLocaleAndTheLinuxSource()
    {
        var body = Sent(ColituAuthService.EmailCodeVerifyBody(" user@example.com", " 123456 ", "ru"));
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("email", "code", "locale", "source");
        body.GetProperty("email").GetString().Should().Be("user@example.com");
        body.GetProperty("code").GetString().Should().Be("123456");
        body.GetProperty("locale").GetString().Should().Be("ru");
        body.GetProperty("source").GetString().Should().Be("app:linux");
    }

    [Fact]
    public void BothCalls_GoToTheEmailCodeEndpoints_AsTwoFactorCapable()
    {
        var source = File.ReadAllText(Path.Combine(AppSource(), "Services", "ColituAuthService.cs"));
        source.Should().Contain("\"/auth/email-code/start\", EmailCodeStartBody(email, Loc.I.Language), mfaCapable: true");
        source.Should().Contain("\"/auth/email-code/verify\", EmailCodeVerifyBody(email, code, Loc.I.Language), email.Trim(), sendCode: true, mfaCapable: true");
    }

    private static string AppSource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "ColituVPN", "Services")))
        {
            directory = directory.Parent;
        }
        directory.Should().NotBeNull("the tests run inside the repository");
        return Path.Combine(directory!.FullName, "ColituVPN");
    }
}
