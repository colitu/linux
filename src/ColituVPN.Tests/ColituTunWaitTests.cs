using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>2026-12-11 (ticket 7824351c on Windows, 2-core Pentium; same limit on Linux): a slow TUN adapter must not drop a working core.</summary>
public class ColituTunWaitTests
{
    [Fact]
    public void VerifiedCoreGivesTheAdapterLonger()
    {
        ColituVpnService.TunWaitLimit(proxyVerified: true).Should().Be(TimeSpan.FromSeconds(20));
        ColituVpnService.TunWaitLimit(proxyVerified: false).Should().Be(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task FinishedWaitKeepsItsResultEvenWithNoTimeLeft()
    {
        (await ColituVpnService.WithinAsync(Task.FromResult(true), TimeSpan.Zero)).Should().BeTrue();
        (await ColituVpnService.WithinAsync(Task.FromResult(false), TimeSpan.FromSeconds(1))).Should().BeFalse();
    }

    [Fact]
    public async Task UnfinishedWaitStopsAtTheLimit()
    {
        var never = new TaskCompletionSource<bool>().Task;
        (await ColituVpnService.WithinAsync(never, TimeSpan.Zero)).Should().BeFalse();
        (await ColituVpnService.WithinAsync(never, TimeSpan.FromMilliseconds(50))).Should().BeFalse();
    }

    [Fact]
    public async Task AdapterUpWithinTheLimitCounts()
    {
        var up = Task.Delay(30).ContinueWith(_ => true);
        (await ColituVpnService.WithinAsync(up, TimeSpan.FromSeconds(2))).Should().BeTrue();
    }
}
