using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using v2rayN.Desktop.Services;
using Xunit;

namespace ColituVPN.Tests;

/// <summary>
/// ColituGecko protocol v2 in the app: the device key, the network memory, the new lines and events,
/// and the real sidecar class against a stand-in gecko-client (a shell script, Linux only).
/// </summary>
[Collection("ColituGecko sidecar")]
public class ColituGeckoV2Tests
{
    private const string Seed = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const string Public = "01ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100";
    private const string KeyLine = $"{{\"seed\":\"{Seed}\",\"public\":\"{Public}\"}}";
    private const string SocksPassword = "pw-secret-7";
    private static readonly string Signature = "01" + new string('a', 128);
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"v\":2,\"issued\":1780000000,\"anchors\":[{\"id\":\"00\",\"entries\":[]}]}");

    private static ColituGeckoSignedConfig Config(string? key = null) => ColituGeckoRules.Sign(Body, Signature)! with { DeviceKey = key };

    private static ColituGeckoLaunch Launch(ColituGeckoDeviceKey? key = null, string? network = null, string? memory = null) =>
        new(42000, "user", SocksPassword, DeviceKey: key, Network: network, Memory: memory);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ── Device key ─────────────────────────────────────────────────────────

    [Fact]
    public void DeviceKey_TakesOnlyTheExactShape_AndNeverShowsTheSeed()
    {
        var key = ColituGeckoDeviceKey.Parse(KeyLine)!;
        key.Seed.Should().Be(Seed);
        key.Public.Should().Be(Public);
        $"{key} {Launch(key)} {Config(Public)}".Should().NotContain(Seed).And.NotContain(SocksPassword).And.NotContain(Public);
        foreach (var bad in new[]
        {
            null, "", "x", "[]", "{}", "{\"seed\":1,\"public\":2}",
            KeyLine.Replace(Seed, Seed.ToUpperInvariant()), KeyLine.Replace(Seed, Seed[1..]), KeyLine.Replace(Seed, Seed + "\\n"),
            KeyLine.Replace(Public, "02" + Public[2..]), KeyLine.Replace(Public, Public[2..])
        })
        {
            ColituGeckoDeviceKey.Parse(bad).Should().BeNull();
        }
    }

    [Fact]
    public async Task Store_MakesOneKeyPerAccount_KeepsItEncrypted_AndForgetsItAtSignOut()
    {
        using var files = new TempFolder();
        var made = 0;
        var store = new ColituGeckoStore(files.File, async () =>
        {
            Interlocked.Increment(ref made);
            await Task.Delay(50);
            return KeyLine;
        });
        store.DeviceKey.Should().BeNull();
        var keys = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.EnsureDeviceKeyAsync()));
        keys.Should().OnlyContain(key => key!.Public == Public);
        made.Should().Be(1, "callers at the same time share one key");

        var file = Directory.GetFiles(files.Path).Should().ContainSingle().Subject;
        File.ReadAllText(file).Should().NotContain(Seed).And.NotContain(Public);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        // The next app run reads it back and makes none.
        var next = new ColituGeckoStore(files.File, () => throw new InvalidOperationException("no new key"));
        (await next.EnsureDeviceKeyAsync())!.Seed.Should().Be(Seed);

        next.SaveMemory("{\"wifi\":1}").Should().BeTrue();
        var account = next.Account;
        var told = 0;
        next.AccountForgotten += () => told++;
        next.ForgetAccount();
        next.DeviceKey.Should().BeNull();
        File.Exists(file).Should().BeFalse();
        next.Account.Should().NotBe(account);
        told.Should().Be(1);
        next.Memory.Should().Be("{\"wifi\":1}", "it says nothing about an account");
    }

    [Fact]
    public async Task Store_AKeyThatComesAfterTheSignOut_IsDropped()
    {
        using var files = new TempFolder();
        var line = new TaskCompletionSource<string?>();
        var store = new ColituGeckoStore(files.File, () => line.Task);
        var asked = store.EnsureDeviceKeyAsync();
        store.ForgetAccount();
        line.SetResult(KeyLine);
        (await asked).Should().BeNull();
        store.DeviceKey.Should().BeNull();
        Directory.GetFiles(files.Path).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("flag provided but not defined: -new-device-key")]
    public async Task Store_WithoutAKey_AsksOnceAndGoesOnWithout(string? output)
    {
        using var files = new TempFolder();
        var asked = 0;
        var store = new ColituGeckoStore(files.File, () =>
        {
            asked++;
            return Task.FromResult(output);
        });
        (await store.EnsureDeviceKeyAsync()).Should().BeNull();
        (await store.EnsureDeviceKeyAsync()).Should().BeNull();
        asked.Should().Be(1, "a gecko-client that makes no key does not cost every request its wait");
    }

    [Fact]
    public void Store_KeepsTheMemoryUpToItsLimit_AndSurvivesAFileItCannotRead()
    {
        using var files = new TempFolder();
        var store = new ColituGeckoStore(files.File, () => Task.FromResult<string?>(null));
        store.Memory.Should().BeNull();
        store.SaveMemory("{\"a\":1}").Should().BeTrue();
        store.SaveMemory(null).Should().BeFalse();
        store.SaveMemory("{\"a\":\"" + new string('x', ColituGeckoStore.MaxMemoryChars) + "\"}").Should().BeFalse();
        store.Memory.Should().Be("{\"a\":1}", "the last one that fits stays");
        File.ReadAllText(Directory.GetFiles(files.Path).Single()).Should().NotContain("\"a\"");
        File.WriteAllText(Directory.GetFiles(files.Path).Single(), "not ours");
        store.Memory.Should().BeNull();
    }

    [Fact]
    public async Task NewDeviceKey_AHungGeckoClient_IsEnded_AndOtherOutputIsNoKey()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using var files = new TempFolder();
        var good = files.Script($"[ \"$1\" = -new-device-key ] && [ $# = 1 ] && echo '{KeyLine}'");
        ColituGeckoDeviceKey.Parse(await ColituGeckoStore.NewDeviceKeyAsync(good, TimeSpan.FromSeconds(3)))!.Seed.Should().Be(Seed);

        var hung = files.Script("echo $$ > \"$0.pid\"\nexec sleep 60");
        var watch = Stopwatch.StartNew();
        (await ColituGeckoStore.NewDeviceKeyAsync(hung, TimeSpan.FromMilliseconds(500))).Should().BeNull();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        await Gone(hung);

        // The key is only good when the program says it worked.
        (await ColituGeckoStore.NewDeviceKeyAsync(files.Script($"echo '{KeyLine}'\nexit 2"), TimeSpan.FromSeconds(3))).Should().BeNull();
        (await ColituGeckoStore.NewDeviceKeyAsync(files.File("missing"), TimeSpan.FromSeconds(3))).Should().BeNull();
    }

    // ── Request and configuration ──────────────────────────────────────────

    [Fact]
    public void ConfigRequest_NamesTheKey_AndTheAnswerRemembersIt()
    {
        var uri = new Uri("https://api.example.org/gecko/config");
        ColituApiClient.GeckoConfigRequest(uri, Public).Headers.GetValues("X-Gecko-Device-Key").Should().Equal(Public);
        ColituApiClient.GeckoConfigRequest(uri, null).Headers.Should().BeEmpty();

        var held = ColituGeckoDeviceKey.Parse(KeyLine);
        var other = new ColituGeckoDeviceKey(Seed, "01" + new string('0', 64));
        var bound = ColituApiClient.GeckoResult(Body, Signature, Public).Signed!;
        bound.UsableWith(held).Should().BeTrue();
        bound.UsableWith(null).Should().BeFalse("the key it was made for is gone");
        bound.UsableWith(other).Should().BeFalse();
        var unbound = ColituApiClient.GeckoResult(Body, Signature).Signed!;
        unbound.UsableWith(null).Should().BeTrue();
        unbound.UsableWith(held).Should().BeTrue();
    }

    // ── Lines and events ───────────────────────────────────────────────────

    [Fact]
    public void FirstLine_HasTheV2Fields_OnlyWhenThereAreAny()
    {
        var plain = JsonNode.Parse(ColituGeckoRules.Secrets(Launch(), Config()))!.AsObject();
        plain.Select(p => p.Key).Should().BeEquivalentTo(["socks_user", "socks_password", "config_b64", "config_sig"]);

        var text = ColituGeckoRules.Secrets(Launch(ColituGeckoDeviceKey.Parse(KeyLine), "wifi|TR-AS1", "{\"n\":{\"wifi|TR-AS1\":[1,2]}}"), Config(Public));
        text.Should().EndWith("\n").And.NotContain(Public);
        text.TrimEnd('\n').Should().NotContain("\n");
        var full = JsonNode.Parse(text)!.AsObject();
        full["device_key"]!.GetValue<string>().Should().Be(Seed);
        full["network"]!.GetValue<string>().Should().Be("wifi|TR-AS1");
        full["memory"]!["n"]!["wifi|TR-AS1"]!.AsArray().Count.Should().Be(2);
        full.ContainsKey("second").Should().BeFalse();
        full.ContainsKey("reserve").Should().BeFalse();

        foreach (var bad in new[] { "", "[1]", "7", "{\"cut", "null" })
        {
            JsonNode.Parse(ColituGeckoRules.Secrets(Launch(memory: bad), Config()))!.AsObject().ContainsKey("memory").Should().BeFalse();
        }
        ColituGeckoRules.NetworkLine("ethernet|x").Should().Be("{\"network\":\"ethernet|x\"}\n");
    }

    [Fact]
    public void Events_MemoryAndSecondNetwork_AreRead_AndTheMemoryIsNeverDescribed()
    {
        var memory = ColituGeckoRules.ParseEvent("gecko-client: event {\"event\":\"memory\",\"memory\":{\"nets\":{\"wifi-home\":3}}}")!;
        JsonNode.Parse(memory.Memory!)!["nets"]!["wifi-home"]!.GetValue<int>().Should().Be(3);
        $"{memory} {memory.Describe()}".Should().NotContain("wifi-home");
        ColituGeckoRules.ParseEvent("gecko-client: event {\"event\":\"memory\",\"memory\":[1]}")!.Memory.Should().BeNull();
        ColituGeckoRules.ParseEvent("gecko-client: event {\"event\":\"second_network\",\"active\":true}")!.Describe().Should().Be("second network (active true)");
        ColituGeckoRules.ParseEvent("gecko-client: event {\"event\":\"second_network\"}")!.Describe().Should().Be("second network (active ?)");
    }

    // ── The sidecar against a stand-in gecko-client ────────────────────────

    private const string Listening = "echo 'gecko-client: SOCKS5 on 127.0.0.1:42000' >&2\n";
    private const string Session = "echo 'gecko-client: event {\"event\":\"session\",\"anchor\":1,\"bootstrap\":false}' >&2\n";

    [Fact]
    public async Task Sim_NormalRun_GetsNetworkAndConfigLines_AndItsLastEventsAreKeptAtStop()
    {
        await RunAsync($"read first\necho \"$first\" > \"$0.first\"\n{Listening}{Session}"
            + "while read line; do echo \"$line\" >> \"$0.lines\"; done\n"
            // End of its input: closes its sessions, then writes what it learned.
            + "sleep 0.5\necho 'gecko-client: event {\"event\":\"skin_revs\",\"revs\":{\"s9\":7}}' >&2\n"
            + "echo 'gecko-client: event {\"event\":\"memory\",\"memory\":{\"learned\":\"at-stop\"}}' >&2\necho ended > \"$0.ended\"\n",
            async (gecko, sim) =>
            {
                var revs = new List<IReadOnlyDictionary<string, long>>();
                gecko.FloorChanged += (_, r) => { if (r != null) lock (revs) revs.Add(r); };
                var key = ColituGeckoDeviceKey.Parse(KeyLine);
                var run = gecko.Start(Launch(key, "wifi|a", "{\"learned\":\"before\"}"), Config(Public), null, sim.Log);
                (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
                gecko.Launch!.Network.Should().Be("wifi|a");

                gecko.SendNetwork("wifi|a").Should().BeFalse("it knows this one");
                gecko.SendNetwork("cellular|b").Should().BeTrue();
                gecko.SendNetwork("cellular|b").Should().BeFalse();
                gecko.SendConfig(Config("01" + new string('0', 64))).Should().BeFalse("made for another device key");
                gecko.SendConfig(Config(Public)).Should().BeTrue();

                var watch = Stopwatch.StartNew();
                var stopped = gecko.StopAsync();
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(300), "a stop never holds up the caller");
                gecko.Running.Should().BeFalse();
                await stopped;
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5));
                File.Exists(sim.Path + ".ended").Should().BeTrue("it ended by itself");
                ColituGeckoStore.Instance.Memory.Should().Be("{\"learned\":\"at-stop\"}");
                lock (revs) revs.Should().ContainSingle().Which["s9"].Should().Be(7);

                JsonNode.Parse(File.ReadAllText(sim.Path + ".first"))!["memory"]!["learned"]!.GetValue<string>().Should().Be("before");
                var lines = File.ReadAllLines(sim.Path + ".lines");
                lines.Should().HaveCount(2, "both arrived before the end of the input");
                lines[0].Should().Be("{\"network\":\"cellular|b\"}");
                JsonNode.Parse(lines[1])!["config_sig"]!.GetValue<string>().Should().Be(Signature);
                sim.Exits.Should().BeEmpty("a stop is not an exit");
                sim.Text.Should().NotContain(Seed).And.NotContain(SocksPassword).And.NotContain("at-stop").And.Contain("network memory");
            });
    }

    [Fact]
    public async Task Sim_HangsAtStop_IsEndedAfterItsTime()
    {
        await RunAsync($"echo $$ > \"$0.pid\"\nread first\n{Listening}{Session}exec sleep 60\n", async (gecko, sim) =>
        {
            var run = gecko.Start(Launch(), Config(), null, sim.Log);
            (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
            var watch = Stopwatch.StartNew();
            gecko.Stop();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(300));
            // A second stop waits for the first one.
            await gecko.StopAsync();
            watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.3)).And.BeLessThan(TimeSpan.FromSeconds(3));
            await Gone(sim.Path);
        });
    }

    [Fact]
    public async Task Sim_NeverReadsItsInput_HoldsUpNobody()
    {
        await RunAsync("echo $$ > \"$0.pid\"\nexec sleep 60\n", async (gecko, sim) =>
        {
            ColituGecko.Deadline = TimeSpan.FromSeconds(1);
            // Larger than a pipe holds.
            var memory = "{\"m\":\"" + new string('x', 200_000) + "\"}";
            var watch = Stopwatch.StartNew();
            var run = await Task.Run(() => gecko.Start(Launch(memory: memory), Config(), null, sim.Log), Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            await Task.Run(() => gecko.SendNetwork("wifi|b"), Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().StartWith("no SOCKS port within");
            await gecko.StopAsync();
            gecko.Running.Should().BeFalse();
            await Gone(sim.Path);
        });
    }

    [Fact]
    public async Task Sim_ExitsBeforeItsSession_SaysSo_WithoutAnExitEvent()
    {
        await RunAsync($"read first\n{Listening}exit 3\n", async (gecko, sim) =>
        {
            var run = gecko.Start(Launch(), Config(), null, sim.Log);
            (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("gecko-client exited before its session came up (code 3)");
            gecko.Running.Should().BeFalse();
            sim.Exits.Should().BeEmpty();
        });
    }

    [Fact]
    public async Task Sim_ExitsAfterItsSession_IsReportedOnce()
    {
        await RunAsync($"read first\n{Listening}{Session}sleep 0.4\nexit 1\n", async (gecko, sim) =>
        {
            var run = gecko.Start(Launch(), Config(), null, sim.Log);
            (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
            for (var i = 0; i < 50 && sim.Exits.Count == 0; i++) await Task.Delay(50, Token);
            sim.Exits.Should().ContainSingle().Which.Should().Contain("code 1");
            gecko.Running.Should().BeFalse();
            gecko.SendNetwork("wifi|z").Should().BeFalse();
        });
    }

    [Fact]
    public async Task Sim_RefusedConfig_NeedConfig_AndGarbage_NeverLogTheirContent()
    {
        await RunAsync("read first\n"
            + "echo \"panic: $first\" >&2\necho 'gecko-client: event {\"event\":\"session\"' >&2\nhead -c 3000 /dev/urandom >&2\necho >&2\necho \"$first\"\n"
            + "echo 'gecko-client: event {\"event\":\"config_refused\",\"reason\":\"old\"}' >&2\n"
            + "echo 'gecko-client: event {\"event\":\"need_config\",\"reason\":\"half_life\"}' >&2\n"
            + "echo 'gecko-client: event {\"event\":\"memory\",\"memory\":\"no object\"}' >&2\n"
            + $"{Listening}{Session}cat > /dev/null\n", async (gecko, sim) =>
        {
            ColituGeckoStore.Instance.SaveMemory("{\"kept\":1}");
            var needs = new List<string>();
            gecko.NeedConfig += reason => { lock (needs) needs.Add(reason); };
            var run = gecko.Start(Launch(ColituGeckoDeviceKey.Parse(KeyLine)), Config(Public), null, sim.Log);
            (await run.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
            lock (needs) needs.Should().Equal("half_life");
            sim.Text.Should().Contain("configuration refused (old)").And.NotContain(Seed).And.NotContain(SocksPassword).And.NotContain(Signature);
            ColituGeckoStore.Instance.Memory.Should().Be("{\"kept\":1}");
            await gecko.StopAsync();
        });
    }

    [Fact]
    public async Task Sim_AStopThatIsLate_LeavesANewerRunAlone()
    {
        await RunAsync($"read first\n{Listening}{Session}cat > /dev/null\n", async (gecko, sim) =>
        {
            var first = gecko.Start(Launch(), Config(), null, sim.Log);
            (await first.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
            var second = gecko.Start(Launch(), Config(), null, sim.Log);
            (await second.Ready.WaitAsync(TimeSpan.FromSeconds(10), Token)).Should().Be("");
            second.ProcessId.Should().NotBe(first.ProcessId);
            gecko.Running.Should().BeTrue();
            sim.Exits.Should().BeEmpty();
            await gecko.StopAsync();
        });
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    /// <summary>Runs <paramref name="act"/> with a gecko-client that is this shell script (nothing on Windows).</summary>
    private static async Task RunAsync(string script, Func<ColituGecko, Sim, Task> act)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        using var files = new TempFolder();
        var sim = new Sim(files.Script(script));
        var gecko = new ColituGecko();
        gecko.Exited += sim.Exited;
        var deadline = ColituGecko.Deadline;
        ColituGecko.PathOverride = sim.Path;
        try
        {
            await act(gecko, sim);
        }
        finally
        {
            await gecko.StopAsync();
            ColituGecko.PathOverride = null;
            ColituGecko.Deadline = deadline;
        }
    }

    /// <summary>The script's process (its pid is in <c>.pid</c>) is gone.</summary>
    private static async Task Gone(string script)
    {
        var pid = int.Parse(File.ReadAllText(script + ".pid"));
        for (var i = 0; i < 40 && Directory.Exists($"/proc/{pid}"); i++)
        {
            await Task.Delay(50, Token);
        }
        Directory.Exists($"/proc/{pid}").Should().BeFalse();
    }

    private sealed class Sim(string path)
    {
        private readonly List<string> _log = [];
        private readonly List<string> _exits = [];

        public string Path => path;
        public string Text { get { lock (_log) return string.Join('\n', _log); } }
        public List<string> Exits { get { lock (_exits) return [.. _exits]; } }
        public void Log(string line) { lock (_log) _log.Add(line); }
        public void Exited(string reason) { lock (_exits) _exits.Add(reason); }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("colitu-gecko2-").FullName;
        private int _scripts;

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public string Script(string body)
        {
            var file = File($"gecko-client-{++_scripts}");
            System.IO.File.WriteAllText(file, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
            {
                System.IO.File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return file;
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
