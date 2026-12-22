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

public enum ColituVpnStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Error
}

/// <summary>The account has no active plan; the UI sends the user to the plan page.</summary>
public sealed class ColituPlanRequiredException() : Exception(Loc.I["err.noPlan"]);

/// <summary>The panel paused this device (DEVICE_OVER_LIMIT); the UI shows the paused screen.</summary>
public sealed class ColituDevicePausedException(ColituDevicePause pause) : Exception(Loc.I["err.devicePaused"])
{
    public ColituDevicePause Pause { get; } = pause;
}

/// <summary>TUN mode needs the sudo password before the core can start; the UI asks for it and retries.</summary>
public sealed class ColituSudoRequiredException() : Exception(Loc.I["err.admin"]);

/// <summary>TUN mode is refused: the VPN core is not in a root-owned install folder (portable copy). Proxy mode works.</summary>
public sealed class ColituTunUnsafeException() : Exception(Loc.I["err.tunUnsafe"]);

/// <summary>A connection failure whose message is already localized for the user.</summary>
public sealed class ColituConnectException(string message, Exception? inner = null, bool offline = false) : Exception(message, inner)
{
    /// <summary>The device itself had no internet: no server or transport is to blame.</summary>
    public bool Offline { get; } = offline;

    /// <summary>Whether <paramref name="ex"/> or an exception it wraps says this computer was offline.</summary>
    public static bool IsOffline(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is ColituConnectException { Offline: true })
            {
                return true;
            }
        }
        return false;
    }
}

public sealed class ColituDashboardData
{
    public ColituAccount? Account { get; init; }
    public ColituServersResponse Servers { get; init; } = new();
    public ColituStatsResponse Stats { get; init; } = new();
    public ColituVpnServer? SelectedServer { get; init; }
    public ColituVpnStatus Status { get; init; }
}

public sealed class ColituServersResponse
{
    public bool ActiveSubscription { get; set; }
    public bool PremiumAllowed { get; set; }
    public bool Unlimited { get; set; }
    public string? Tier { get; set; }
    public ColituFreeQuota? FreeQuota { get; set; }
    public List<ColituVpnServer> Servers { get; set; } = [];
    /// <summary>Multihop (double VPN) routes; empty when the panel offers none.</summary>
    public List<ColituVpnServer> Multihop { get; set; } = [];
    public ColituVpnServer? SelectedServer { get; set; }
    /// <summary>ISO-2 country of this device's IP as the panel saw it; null when unknown (or the VPN was on).</summary>
    public string? ClientCountry { get; set; }
    /// <summary>The panel's opaque key of this device's ISP network; null when unknown.</summary>
    public string? ClientNetwork { get; set; }
    /// <summary>Opaque token of that network for protocol observations; null when unknown.</summary>
    public string? NetworkToken { get; set; }
    /// <summary>Protocols the network hints call blocked on that network (empty: none).</summary>
    public List<string> NetworkHintsBlocked { get; set; } = [];
    /// <summary>Protocols that worked for most devices on that network, best first (Adaptive Connect 3.0).</summary>
    public List<string> NetworkHintsPreferred { get; set; } = [];
    /// <summary>Servers the hints call blocked in this country (an address block): tried last in automatic mode.</summary>
    public List<string> NetworkHintsServers { get; set; } = [];
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device; null when the panel did not send one.</summary>
    public bool? AdaptiveConnect3 { get; set; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>); null when the panel did not send one.</summary>
    public bool? AcEngine4 { get; set; }
    /// <summary>AC4 whitelist check: domestic hosts per country (upper-case ISO-2); empty when none.</summary>
    public Dictionary<string, List<string>> WhitelistProbe { get; set; } = [];
    /// <summary>TLS measurement targets (<c>measure_targets</c>); null when absent or empty.</summary>
    public ColituMeasureTargets? MeasureTargets { get; set; }
    /// <summary><c>features.tls_probe_events</c>: the panel takes the TLS probe event fields (false when absent).</summary>
    public bool TlsProbeEvents { get; set; }
    /// <summary><c>fingerprint_policy</c> (FP-SPEC §2); null when the panel sent none (old panel: the endpoint's own fingerprint).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; set; }
    /// <summary><c>features.fp_events</c>: the panel takes the <c>fingerprint</c> of connect events (false when absent).</summary>
    public bool FingerprintEvents { get; set; }
    /// <summary>The panel refused the list because the account has no active plan.</summary>
    public bool PlanRequired { get; set; }
}

public sealed class ColituVpnServer
{
    public string? Id { get; set; }
    public string? LocationId { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
    public bool Premium { get; set; }
    public bool Free { get; set; }
    public bool? AllowFree { get; set; }
    public bool? AllowPremium { get; set; }
    public bool Available { get; set; } = true;
    public bool Locked { get; set; }
    /// <summary>A hidden CSL test node (alpha tester accounts): a manual choice only, automatic mode never picks it.</summary>
    public bool Alpha { get; set; }
    /// <summary>The panel recommends this server (<c>recommended</c> in /servers): first inside its country, with a badge.</summary>
    public bool Recommended { get; set; }
    /// <summary>AC4: works under mobile operators' whitelists (<c>whitelist_ok</c>); only these are candidates in whitelist mode.</summary>
    public bool WhitelistOk { get; set; }
    /// <summary>Protocols the panel lists for the server (lower case); the AC4 candidates are server x protocol.</summary>
    public List<string> Protocols { get; set; } = [];
    /// <summary>The panel's load as sent: low, medium, high; null when unknown.</summary>
    public string? LoadLevel { get; set; }
    public string? RequiredPlan { get; set; }
    public bool Hidden { get; set; }
    public bool RetainedHiddenSelection { get; set; }
    public bool Online { get; set; }
    public int? Ping { get; set; }
    public bool IsPingLoading { get; set; }
    public bool PingFailed { get; set; }
    public bool PingEstimated { get; set; }
    public double? Load { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? HealthCheckedAt { get; set; }
    public string? TestUrl { get; set; }
    /// <summary>Use-case categories from the panel (streaming, gaming, privacy, speed, torrent, ai).</summary>
    public List<string> Categories { get; set; } = [];
    /// <summary>Service tags from the panel (chatgpt, netflix, youtube_adfree...); only <c>youtube_adfree</c> is shown here, unknown keys are ignored.</summary>
    public List<string> Services { get; set; } = [];
    public bool HasAdFreeYoutube => Services.Contains("youtube_adfree");
    /// <summary>A multihop route (double VPN): <see cref="Entry"/> node, then <see cref="Exit"/> node. The list item's id is the route id.</summary>
    public bool IsMultihop { get; set; }
    public string? RouteSlug { get; set; }
    public ColituRouteEndpoint? Entry { get; set; }
    public ColituRouteEndpoint? Exit { get; set; }
    public string Quality => PingQuality(Ping);
    public string PingDisplay => IsPingLoading
        ? "Checking..."
        : Ping is > 0
            ? $"{Ping.Value} ms"
            : "— ms";
    public int PingSortValue => Ping is > 0 ? Ping.Value : 9999;
    public string PingColor => Ping is > 0
        ? Ping <= 80 ? "#00E5A0" : Ping <= 200 ? "#FFB547" : "#FF6B81"
        : "#5A6896";
    /// <summary>Locations list section header; assigned when the list is built.</summary>
    public string? GroupLabel { get; set; }
    public string PlanLabel => Locked ? "LOCKED" : Load switch
    {
        <= 40 => "LOW LOAD",
        <= 70 => "MEDIUM LOAD",
        > 70 => "HIGH LOAD",
        _ => "ONLINE"
    };
    public string Location => string.Join(", ", new[] { City, Country }.Where(item => !string.IsNullOrWhiteSpace(item)));
    public string FlagCode
    {
        get
        {
            var code = (CountryCode ?? "").Trim().ToUpperInvariant();
            if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
            {
                code = "GB";
            }
            return IsValidCountryCode(code) ? code.ToLowerInvariant() : "xx";
        }
    }
    public Uri FlagResourceUri => new($"pack://application:,,,/flags/{FlagCode}.svg", UriKind.Absolute);
    public bool HasLocalFlag => FlagCode != "xx";
    public string FlagEmoji => CountryFlag(FlagCode.ToUpperInvariant());
    public bool HasFlagImage => HasLocalFlag;
    public string FlagFallbackText => HasLocalFlag ? FlagEmoji : "--";
    public string? FlagSvgUrl => FlagResourceUri.ToString();
    public string? FlagImageUrl => null;

    public void ApplyPing(int? ping, bool measured = true)
    {
        if (ping is > 0)
        {
            Ping = ping;
            PingFailed = false;
            PingEstimated = !measured;
            return;
        }

        Ping = null;
        PingFailed = !measured;
        PingEstimated = false;
    }

    private static string PingQuality(int? ping)
    {
        if (ping is null or <= 0) return "Unknown";
        if (ping <= 80) return "Excellent";
        if (ping <= 200) return "Good";
        return "High";
    }

    private static string CountryFlag(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (!IsValidCountryCode(code)) return "??";

        var chars = code
            .SelectMany(ch => char.ConvertFromUtf32(0x1F1E6 + ch - 'A'))
            .ToArray();
        return new string(chars);
    }

    private static bool IsValidCountryCode(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        return code.Length == 2 && code.All(ch => ch is >= 'A' and <= 'Z');
    }
}

public sealed class ColituVpnConfigResponse
{
    public string? ServerId { get; set; }
    public ColituVpnServer? Server { get; set; }
    public string? ConfigType { get; set; }
    public string? ProtocolType { get; set; }
    /// <summary>Share links for every candidate transport, primary first.</summary>
    public string? RawConfig { get; set; }
    public List<ColituConfigCandidate> Candidates { get; set; } = [];
    public ulong Revision { get; set; }
    public string? ExpiresAt { get; set; }
    public DateTimeOffset? OfflineGraceUntil { get; set; }
    public bool Unlimited { get; set; }
    /// <summary>The panel's credentials_pending: the node had not confirmed this device's new credential yet.</summary>
    public bool CredentialsPending { get; set; }
}

public sealed class ColituConnectResponse
{
    public bool Ok { get; set; }
    public string? Status { get; set; }
    public ColituVpnServer? SelectedServer { get; set; }
}

public sealed class ColituStatsResponse
{
    public bool Ok { get; set; }
    public ColituSubscription? Subscription { get; set; }
    public bool Unlimited { get; set; }
    public ColituUsageStats Stats { get; set; } = new();
}

public sealed class ColituUsageStats
{
    public long TotalUsedBytes { get; set; }
    public long TotalConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
    public ColituUsageDay Today { get; set; } = new();
    public List<ColituUsageDay> Days { get; set; } = [];
}

public sealed class ColituUsageDay
{
    public string? Date { get; set; }
    public long UsedBytes { get; set; }
    public long ConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
}

public sealed class FlexibleIntJsonConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt32(out var value) ? value : 0,
            JsonTokenType.String => int.TryParse(reader.GetString(), out var value) ? value : 0,
            JsonTokenType.StartArray => CountArrayItems(ref reader),
            JsonTokenType.Null => 0,
            _ => SkipAndReturnZero(ref reader)
        };
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }

    private static int CountArrayItems(ref Utf8JsonReader reader)
    {
        var count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return count;
            }

            count += 1;
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip();
            }
        }

        return count;
    }

    private static int SkipAndReturnZero(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
        {
            reader.Skip();
        }

        return 0;
    }
}

public sealed class ColituBestServerResponse
{
    public bool Ok { get; set; }
    public ColituVpnServer? Server { get; set; }
    public int Score { get; set; }
}

public sealed class ColituPingEntry
{
    public string? ServerId { get; set; }
    public int? Ping { get; set; }
    public string? Quality { get; set; }
    public bool Online { get; set; }
    public string? MeasuredAt { get; set; }
}

public sealed class ColituPingAllResponse
{
    public bool Ok { get; set; }
    public string? RequestId { get; set; }
    public List<ColituPingEntry> Pings { get; set; } = [];
}

public sealed record ColituVpnPreferences(
    bool KillSwitchEnabled = true,
    bool DnsLeakProtectionEnabled = true,
    bool AutoConnectEnabled = true,
    bool SplitTunnelingEnabled = false,
    List<string>? SplitTunnelApps = null,
    string? PreviousRoutingId = null,
    string Language = "",
    string ConnectionMode = ColituConnectionModes.Proxy,
    bool CloseToTray = true,
    bool AdBlockEnabled = false,
    string SplitTunnelMode = ColituSplitTunnelModes.Off,
    List<string>? SplitTunnelDomains = null,
    List<string>? SplitTunnelIps = null,
    // Privacy mode: no direct-routing exceptions (Russian sites and addresses go through the tunnel too).
    // Off here so states saved before the setting existed keep their behaviour; new installs start with ForNewInstall() (on).
    bool PrivacyModeEnabled = false,
    // Warm spare: a second path inside the core takes over within seconds when the first one dies.
    bool WarmSpareEnabled = true,
    // Advanced mode shows split tunnelling, connection mode, kill switch and the other expert settings.
    // On here, so users updating from a version without the setting keep what they saw; new installs
    // start in Simple mode (ForNewInstall).
    bool AdvancedMode = true,
    // Order of the locations list (ColituLocationSort): ping, name or load.
    string LocationSort = ColituLocationSort.Name,
    // The kill switch lets the local network (printers, NAS, the router page) through; off: only
    // link-local, multicast and DHCP. On by default, as before this setting existed.
    bool KillSwitchAllowLan = true,
    // ColituGecko F-14/F-15: the highest configuration "issued" gecko-client accepted and the highest revision it held per skin;
    // given back at the next start so that an older configuration or skin descriptor is refused.
    long GeckoMinIssued = 0,
    Dictionary<string, long>? GeckoSkinRevs = null,
    // The connection method picked on the home screen: "" = automatic, "colitu-gecko" = ColituGecko (Gecko only, whatever the server).
    string PreferredTransport = "",
    // Starred servers (ids), newest first: Locations and the tray offer them (ColituServerPicks).
    List<string>? FavoriteServerIds = null,
    // The last three servers connected to (ids), newest first.
    List<string>? RecentServerIds = null)
{
    /// <summary>
    /// Preferences of a first run (no saved state yet): privacy mode on, Simple mode. The record
    /// defaults stay as they were for saved states that predate the settings.
    /// </summary>
    public static ColituVpnPreferences ForNewInstall() => new() { PrivacyModeEnabled = true, AdvancedMode = false };

    public bool IsTunMode => string.Equals(ConnectionMode, ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase);

    public ColituVpnPreferences Normalize()
    {
        var language = Loc.Normalize(Language);
        var connectionMode = string.Equals(ConnectionMode?.Trim(), ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase)
            ? ColituConnectionModes.Tun
            : ColituConnectionModes.Proxy;
        var splitMode = ColituSplitTunnelModes.Normalize(SplitTunnelMode);

        return this with
        {
            // Saved lists are validated again: they end up in core configs and root's nftables.
            SplitTunnelApps = ColituSplitTunnel.CleanApps(SplitTunnelApps),
            SplitTunnelDomains = ColituSplitTunnel.CleanDomains(SplitTunnelDomains),
            SplitTunnelIps = ColituSplitTunnel.CleanNetworks(SplitTunnelIps),
            SplitTunnelMode = splitMode,
            SplitTunnelingEnabled = splitMode != ColituSplitTunnelModes.Off,
            Language = language,
            ConnectionMode = connectionMode,
            LocationSort = ColituLocationSort.Normalize(LocationSort),
            PreferredTransport = ColituTransportChoice.Normalize(PreferredTransport),
            FavoriteServerIds = ColituServerPicks.Normalize(FavoriteServerIds, ColituServerPicks.MaxFavorites),
            RecentServerIds = ColituServerPicks.Normalize(RecentServerIds, ColituServerPicks.MaxRecent)
        };
    }

    /// <summary>Split-tunneling settings that end up in the core config (a change needs a reconnect).</summary>
    public bool SameSplitTunnel(ColituVpnPreferences other)
    {
        var a = Normalize();
        var b = other.Normalize();
        return a.SplitTunnelMode == b.SplitTunnelMode
            && a.SplitTunnelApps!.SequenceEqual(b.SplitTunnelApps!)
            && a.SplitTunnelDomains!.SequenceEqual(b.SplitTunnelDomains!)
            && a.SplitTunnelIps!.SequenceEqual(b.SplitTunnelIps!);
    }
}

/// <summary>The warm spare planned for the next core start: which primary profile it backs and with what.</summary>
/// <summary>Retry window for a server whose new credentials the node has not confirmed yet.</summary>
internal static class ColituCredentialSettle
{
    public static TimeSpan Window(bool automatic) => automatic ? ColituVpnService.CredentialSettleAutomatic : ColituVpnService.CredentialSettleManual;

    /// <summary>Another retry fits when it starts (after the retry interval) inside the window.</summary>
    public static bool ShouldRetry(TimeSpan elapsed, TimeSpan window) => elapsed + ColituVpnService.CredentialRetryInterval < window;
}

internal sealed record ColituSparePlan(string PrimaryIndexId, ProfileItem Spare, string Protocol, string? ServerId, string Reason = "", string? NextServerId = null);

/// <summary>Another server's transports for the warm spare (automatic mode).</summary>
internal sealed record ColituSpareServer(string ServerId, List<(string Protocol, ProfileItem Item)> Items, ColituVpnConfigResponse Config, bool Cached);

/// <summary>Parallel connect: only the spare on the next server carried traffic; it becomes the primary.</summary>
internal sealed class ColituSpareServerWins(ColituSpareServer spare, string protocol)
    : Exception($"the warm spare {spare.ServerId}/{protocol} carried traffic, the primary did not")
{
    public ColituSpareServer Spare { get; } = spare;
    public string Protocol { get; } = protocol;
}

/// <summary>The spare server's settings on their way.</summary>
internal sealed record ColituSpareFetch(string ServerId, Task<ColituSpareServer?> Task);

public sealed record ColituVpnSession
{
    public ColituVpnStatus Status { get; init; } = ColituVpnStatus.Disconnected;
    public string? SelectedServerId { get; init; }
    /// <summary>The selection is the virtual "Beyaz Liste" row of that server (vless-ws forced).</summary>
    public bool SelectedWhitelist { get; init; }
    public DateTimeOffset? ConnectedAt { get; init; }
    public string SelectionMode { get; init; } = ColituServerSelectionModes.Manual;
    public ColituVpnPreferences Preferences { get; init; } = new();
    /// <summary>Highest one-time preference migration applied to this saved state.</summary>
    public int PreferencesMigration { get; init; }
    /// <summary>The one-time "protect all traffic (TUN)" offer was answered (or not needed).</summary>
    public bool TunOfferAnswered { get; init; }
    /// <summary>Local date (yyyy-MM-dd) the plan-end banner was last closed.</summary>
    public string? PlanNoticeDismissedOn { get; init; }
    /// <summary>Expiry of the last Premium seen; back on the free plan, home says once that it ended. Cleared when that banner is closed.</summary>
    public string? PremiumSeenUntil { get; init; }
    /// <summary>Last non-empty <c>client_country</c> of the server list (the panel sends none through the VPN).</summary>
    public string? ClientCountry { get; init; }
    /// <summary>Last non-empty <c>client_network</c> of the server list; part of the Adaptive Connect network key.</summary>
    public string? ClientNetwork { get; init; }
    /// <summary>Adaptive Connect memory (expiring, per network).</summary>
    public List<ColituAdaptiveEntry>? AdaptiveMemory { get; init; }
    /// <summary>Learned uTLS fingerprint outcomes per network key (FP-SPEC §3; at most 8 networks × 10 names).</summary>
    public Dictionary<string, Dictionary<string, ColituFpRecord>>? FingerprintMemory { get; init; }
    /// <summary>The panel's <c>fingerprint_policy</c> of this network; null on an old panel (FP-SPEC §2).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; init; }
    /// <summary>Network hints: the last network token, the client_network it belongs to and when it came.</summary>
    public string? NetworkToken { get; init; }
    public string? NetworkTokenNetwork { get; init; }
    public DateTimeOffset? NetworkTokenAt { get; init; }
    /// <summary>The physical network (<see cref="ColituNetwork.PhysicalNetworkFingerprint"/>) the token was issued on.</summary>
    public string? NetworkTokenPlace { get; init; }
    /// <summary>Protocols blocked on <see cref="NetworkHintsNetwork"/> according to the panel.</summary>
    public List<string>? NetworkHintsBlocked { get; init; }
    /// <summary>Protocols that worked for most devices on <see cref="NetworkHintsNetwork"/>, best first (stored with the blocked ones).</summary>
    public List<string>? NetworkHintsPreferred { get; init; }
    /// <summary>Servers blocked in the country of <see cref="NetworkHintsNetwork"/> according to the panel (stored with the blocked protocols).</summary>
    public List<string>? NetworkHintsServers { get; init; }
    public string? NetworkHintsNetwork { get; init; }
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device, kept while the panel cannot be reached.</summary>
    public bool? AdaptiveConnect3Remote { get; init; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>), kept while the panel cannot be reached.</summary>
    public bool? AcEngine4Remote { get; init; }
    /// <summary>AC4 whitelist check: the panel's domestic hosts per country (<c>whitelist_probe</c>).</summary>
    public Dictionary<string, List<string>>? WhitelistProbe { get; init; }
    /// <summary>The last TLS measurement list of this account (cleared at sign-out).</summary>
    public ColituMeasureTargets? MeasureTargets { get; init; }
    /// <summary>Last TLS measurement run per network key.</summary>
    public Dictionary<string, DateTimeOffset>? MeasureRuns { get; init; }
    /// <summary>Recovery set: the last fetch attempt (at most one per 6 h) and the account it was made for.</summary>
    public DateTimeOffset? RecoveryAttemptAt { get; init; }
    public string? RecoveryAttemptUser { get; init; }
}

public static class ColituServerSelectionModes
{
    public const string Manual = "manual";
    public const string Best = "best";
}

public static class ColituConnectionModes
{
    public const string Proxy = "proxy";
    public const string Tun = "tun";
}
