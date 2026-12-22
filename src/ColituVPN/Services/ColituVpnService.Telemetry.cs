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

public sealed partial class ColituVpnService
{
    // ── Telemetry events (POST /client/ac-events): the counters and the events share these hooks ──
    /// <summary>The panel's node id of a server (lower-case UUID); null for a multihop route (its id is not a node).</summary>
    private static string? NodeIdOf(ColituVpnServer? server) =>
        server is { IsMultihop: false } ? ColituAcSpec.NodeId(server.Id) : null;

    /// <summary>The tunnel was lost without the user asking: one counter and one drop event per outage.</summary>
    /// <summary>
    /// The active transport died mid-session: a drop right after the connect, or a second one within
    /// 15 minutes, demotes it on this server and network for 30 minutes (see <see cref="ColituFlapGuard"/>).
    /// True when it is demoted now.
    /// </summary>
    private bool NoteFlap(string why)
    {
        var connectedFor = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.MaxValue;
        if (!_flaps.Drop(_networkKey, ConnectedServer?.Id, _activeTransport, connectedFor, DateTimeOffset.UtcNow))
        {
            return false;
        }
        LogConnection($"{_activeTransport} on {ConnectedServer?.Id} dropped {(connectedFor == TimeSpan.MaxValue ? "" : $"{(int)connectedFor.TotalSeconds} s after connecting ")}({why}): it goes last on this network for 30 minutes");
        return true;
    }

    private void NoteDrop(string reason)
    {
        _lastDropReason = reason;
        if (!ColituInsights.Instance.UnexpectedDisconnect())
        {
            return;
        }
        var minutes = ConnectedAt is { } at ? (int)Math.Max(0, (DateTimeOffset.Now - at).TotalMinutes) : 0;
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "drop",
            NodeId = NodeIdOf(ConnectedServer),
            Protocol = _activeTransport,
            Reason = reason,
            Minutes = minutes
        });
    }

    /// <summary>
    /// A recovery starts unless one is already open (that one keeps its clock and its reason). Nothing is
    /// counted here: recoveries are counted when they end (<see cref="CompleteRecovery"/>).
    /// </summary>
    private void StartRecovery(string? failureText, string? reason = null)
    {
        if (!ColituInsights.Instance.BeginRecovery())
        {
            return;
        }
        _recNode = NodeIdOf(ConnectedServer);
        _recProtocol = _activeTransport;
        _recReason = reason ?? (failureText != null ? ColituAcSpec.ReasonOfText(failureText) : _lastDropReason ?? "other");
        _recDetectMs = _lastDetectMs;
    }

    /// <summary>The recovery ended (working again, or given up): recovery counters, recovery_ms and the recovery event.</summary>
    private void CompleteRecovery(bool success, bool spare = false)
    {
        var elapsed = ColituInsights.Instance.EndRecovery(success);
        if (elapsed == null)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "recovery",
            NodeId = _recNode ?? NodeIdOf(ConnectedServer),
            Protocol = _recProtocol,
            ToProtocol = _activeTransport,
            Outcome = success ? "ok" : "fail",
            Reason = _recReason,
            Ms = ColituAcSpec.ClampMs(elapsed),
            DetectMs = _recDetectMs,
            Spare = spare
        });
        _recNode = _recProtocol = null;
        _recDetectMs = null;
    }

    /// <summary>The tunnel is back after a recovery: recovery_ms, and a protocol switch when another transport carries it now.</summary>
    private void FinishRecovery(string? transportBefore)
    {
        CompleteRecovery(true);
        if (transportBefore != null && _activeTransport != null
            && !string.Equals(transportBefore, _activeTransport, StringComparison.OrdinalIgnoreCase))
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, true);
        }
    }

    private void NoteProtocolSwitch(string? from, string? to, bool success)
    {
        var flap = ColituInsights.Instance.ProtocolSwitch(from, to, success, DateTimeOffset.UtcNow);
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "switch",
            Protocol = from,
            ToProtocol = to,
            Outcome = success ? "ok" : "fail",
            Flap = flap
        });
    }

    /// <summary>
    /// One event per connection attempt, of any mode: the manual pick of a server too.
    /// first_try: the first server of the first round carried traffic (its primary or its warm spare), no fallback.
    /// </summary>
    private void EmitConnectEvent(bool success, long ms, bool automatic, ColituVpnServer? target, Exception? failure)
    {
        var reason = failure == null ? null : ColituAcSpec.ReasonOf(failure);
        if (reason == "other" && failure is ColituConnectException { InnerException: null })
        {
            // Every transport answered nothing: the only thing known is that no traffic came back.
            reason = "timeout";
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "connect",
            NodeId = (success ? NodeIdOf(ConnectedServer) : null) ?? _attemptNodeId ?? NodeIdOf(target),
            Protocol = success ? _activeTransport : _attemptProtocol,
            Outcome = success ? "ok" : "fail",
            Reason = reason,
            Ms = ColituAcSpec.ClampMs(ms),
            FirstTry = success && !_connectFallback,
            Mode = automatic ? "auto" : "manual",
            Engine = automatic ? _attemptEngine : null,
            // Dropped by the queue unless the panel set features.fp_events.
            Fingerprint = success
                ? (_activeFingerprint is { } active && string.Equals(active.Protocol, _activeTransport, StringComparison.OrdinalIgnoreCase) ? active.Fingerprint : null)
                : _attemptFingerprint
        });
    }

    /// <summary>Automatic mode's choice against the best measured candidate (once per automatic connect).</summary>
    private void EmitChoiceEvent(IReadOnlyList<ColituVpnServer> ranked)
    {
        if (ColituAdaptiveConnect.ChoiceOf(ranked, _pings, _networkKey, DateTimeOffset.UtcNow) is not { } choice)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "choice",
            NodeId = choice.ChosenId,
            Ms = choice.ChosenMs,
            BestNodeId = choice.BestId,
            BestMs = choice.BestMs,
            Mode = "auto"
        });
    }

    /// <summary>The panel's network token (empty when none), for the events.</summary>
    internal string InsightNetworkToken => CurrentNetworkToken() ?? "";

    /// <summary>wifi, ethernet, cellular, other.</summary>
    internal string InsightNetworkType => ColituAcSpec.NetworkType(_linkKind ?? ColituNetwork.LinkKind());
}
