using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>
/// Ticket f342d3d8 (2026-12-12): a dead ad-blocking resolver took every name lookup down. Three silent
/// checks pause ad blocking (normal DNS), a recheck every 10 minutes brings it back.
/// </summary>
[Collection("ColituAdBlock")]
public class ColituAdBlockHealthTests
{
    [Fact]
    public void ThreeSilentChecksPause_OneAnswerResumes()
    {
        var health = new ColituAdBlockHealth();
        health.Due(0).Should().BeTrue("never checked");

        health.Record(false, 0).Should().Be(ColituAdBlockChange.None);
        health.Due(5_000).Should().BeFalse();
        health.Due(10_000).Should().BeTrue("a silent check is retried after 10 s");
        health.Record(false, 10_000).Should().Be(ColituAdBlockChange.None);
        health.Misses.Should().Be(2);
        health.Record(false, 20_000).Should().Be(ColituAdBlockChange.Paused);
        health.Paused.Should().BeTrue();

        health.Due(20_000 + 9 * 60_000).Should().BeFalse("paused: rechecked every 10 minutes");
        health.Due(20_000 + 10 * 60_000).Should().BeTrue();
        health.Record(false, 20_000 + 10 * 60_000).Should().Be(ColituAdBlockChange.None, "still paused, nothing to rebuild");
        health.Record(true, 20_000 + 20 * 60_000).Should().Be(ColituAdBlockChange.Resumed);
        health.Paused.Should().BeFalse();
        health.Misses.Should().Be(0);
    }

    [Fact]
    public void AnAnswerClearsTheMisses_AndResetStartsOver()
    {
        var health = new ColituAdBlockHealth();
        health.Record(false, 0);
        health.Record(false, 10_000);
        health.Record(true, 20_000).Should().Be(ColituAdBlockChange.None);
        health.Misses.Should().Be(0);
        health.Due(40_000).Should().BeFalse("healthy: every 30 s");
        health.Due(50_000).Should().BeTrue();

        health.Record(false, 50_000);
        health.Record(false, 60_000);
        health.Record(false, 70_000).Should().Be(ColituAdBlockChange.Paused);
        health.Reset();
        health.Paused.Should().BeFalse();
        health.Due(70_001).Should().BeTrue();
    }

    [Fact]
    public void ActiveOnlyWhenOnListedAndNotPaused()
    {
        ColituAdBlock.ResetForTest(["https://dns-a.example.test/dns-query"]);
        ColituAdBlock.Health.Reset();
        var on = new ColituVpnPreferences() with { AdBlockEnabled = true };
        try
        {
            ColituVpnService.AdBlockActive(on).Should().BeTrue();
            ColituVpnService.AdBlockPaused(on).Should().BeFalse();
            ColituVpnService.AdBlockActive(on with { AdBlockEnabled = false }).Should().BeFalse();

            ColituAdBlock.Health.Record(false, 0);
            ColituAdBlock.Health.Record(false, 10_000);
            ColituAdBlock.Health.Record(false, 20_000).Should().Be(ColituAdBlockChange.Paused);
            ColituVpnService.AdBlockActive(on).Should().BeFalse("paused: the core gets normal DNS");
            ColituVpnService.AdBlockPaused(on).Should().BeTrue();
            ColituVpnService.AdBlockPaused(on with { AdBlockEnabled = false }).Should().BeFalse("switched off is not 'paused'");

            ColituAdBlock.ResetForTest([]);
            ColituVpnService.AdBlockActive(on).Should().BeFalse("no list: off");
        }
        finally
        {
            ColituAdBlock.Health.Reset();
            ColituAdBlock.ResetForTest(null);
        }
    }

    [Fact]
    public void ProbeQuestion_IsAnRfc8484GetAndOnlyOurAnswerCounts()
    {
        var uri = ColituAdBlock.ProbeUri("https://dns-a.example.test:3443/dns-query");
        uri.Host.Should().Be("dns-a.example.test");
        uri.Port.Should().Be(3443);
        uri.AbsolutePath.Should().Be("/dns-query");
        uri.Query.Should().StartWith("?dns=");
        uri.Query.Substring(5).Should().NotContainAny("=", "+", "/");
        ColituAdBlock.ProbeUri("https://dns-a.example.test/q?x=1").Query.Should().StartWith("?x=1&dns=");

        var answer = (byte[])ColituAdBlock.ProbeQuery.Clone();
        answer[2] |= 0x80;
        ColituAdBlock.IsProbeAnswer(answer).Should().BeTrue();
        ColituAdBlock.IsProbeAnswer(ColituAdBlock.ProbeQuery).Should().BeFalse("the question echoed back is not an answer");
        ColituAdBlock.IsProbeAnswer(new byte[] { 0x43, 0x4F, 0x81 }).Should().BeFalse("too short");
        var other = (byte[])answer.Clone();
        other[0] = 0x00;
        ColituAdBlock.IsProbeAnswer(other).Should().BeFalse("another id: an HTML page or a captive portal");
    }

    [Fact]
    public async Task NoServers_NeverAnswer()
    {
        (await ColituAdBlock.AnyServerAnswersAsync([], 1, null, TimeSpan.FromSeconds(1))).Should().BeFalse();
    }
}
