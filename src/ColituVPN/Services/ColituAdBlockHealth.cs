namespace v2rayN.Desktop.Services;

/// <summary>What one check changed: nothing, ad blocking paused, or ad blocking back.</summary>
public enum ColituAdBlockChange
{
    None,
    Paused,
    Resumed
}

/// <summary>
/// Whether Colitu's ad-blocking DNS servers answer (ticket f342d3d8). While ad blocking is on, a
/// check every <see cref="CheckEvery"/>; <see cref="MissesToPause"/> silent checks in a row pause it,
/// so the core uses normal DNS instead of a dead resolver that takes every name lookup down. While
/// paused, a recheck every <see cref="RecheckEvery"/>; the first answer brings ad blocking back.
/// Pure: the caller asks the servers and rebuilds the core on a change.
/// </summary>
public sealed class ColituAdBlockHealth
{
    public const int MissesToPause = 3;
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(10);
    /// <summary>After a silent check the next one comes sooner, so a dead resolver is paused within about half a minute.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private int _misses;
    private long? _lastCheckMs;

    /// <summary>Ad blocking is paused: the core gets normal DNS.</summary>
    public bool Paused { get; private set; }

    /// <summary>Silent checks in a row (while not paused).</summary>
    public int Misses
    {
        get
        {
            lock (_gate)
            {
                return _misses;
            }
        }
    }

    /// <summary>Whether a check is due at <paramref name="nowMs"/> (monotonic milliseconds).</summary>
    public bool Due(long nowMs)
    {
        lock (_gate)
        {
            if (_lastCheckMs is not { } last)
            {
                return true;
            }
            var wait = Paused ? RecheckEvery : _misses > 0 ? RetryEvery : CheckEvery;
            return nowMs - last >= wait.TotalMilliseconds;
        }
    }

    /// <summary>Records one check: whether any server answered.</summary>
    public ColituAdBlockChange Record(bool answered, long nowMs)
    {
        lock (_gate)
        {
            _lastCheckMs = nowMs;
            if (answered)
            {
                _misses = 0;
                if (!Paused)
                {
                    return ColituAdBlockChange.None;
                }
                Paused = false;
                return ColituAdBlockChange.Resumed;
            }
            if (Paused || ++_misses < MissesToPause)
            {
                return ColituAdBlockChange.None;
            }
            _misses = 0;
            Paused = true;
            return ColituAdBlockChange.Paused;
        }
    }

    /// <summary>A new server list or the user's switch: start over, not paused.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _misses = 0;
            _lastCheckMs = null;
            Paused = false;
        }
    }
}
