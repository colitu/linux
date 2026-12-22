using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace v2rayN.Desktop.Services;

/// <summary>
/// This device's ColituGecko key: the panel ties a configuration to <see cref="Public"/>, and only
/// gecko-client gets <see cref="Seed"/> (a secret), on its standard input.
/// </summary>
public sealed record ColituGeckoDeviceKey(string Seed, string Public)
{
    private static readonly Regex SeedShape = new("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PublicShape = new("^01[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);

    /// <summary>The JSON object <c>gecko-client -new-device-key</c> prints; null for anything else.</summary>
    public static ColituGeckoDeviceKey? Parse(string? json)
    {
        try
        {
            return JsonNode.Parse(json ?? "") is JsonObject root
                && root["seed"] is JsonValue s && s.TryGetValue<string>(out var seed) && SeedShape.IsMatch(seed)
                && root["public"] is JsonValue p && p.TryGetValue<string>(out var pub) && PublicShape.IsMatch(pub)
                ? new ColituGeckoDeviceKey(seed, pub)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal string ToJson() => new JsonObject { ["seed"] = Seed, ["public"] = Public }.ToJsonString();

    public override string ToString() => "gecko device key (redacted)";
}

/// <summary>
/// What ColituGecko keeps on disk, encrypted and readable by the owner only like the session
/// (<see cref="ColituHardening"/>): the device key (one per account on this computer, gone at sign-out)
/// and gecko-client's memory of the networks (it says nothing about an account and stays). Neither is
/// ever logged. The accepted <c>issued</c> and skin revisions are in the app's state file.
/// </summary>
internal sealed class ColituGeckoStore
{
    /// <summary>A longer memory is not kept (the last one stays).</summary>
    public const int MaxMemoryChars = 256 * 1024;
    /// <summary><c>gecko-client -new-device-key</c> gets this long.</summary>
    public static readonly TimeSpan NewKeyLimit = TimeSpan.FromSeconds(3);
    /// <summary>After a failure no new key is asked for this long; requests go without one meanwhile.</summary>
    private static readonly TimeSpan NewKeyRetry = TimeSpan.FromMinutes(5);

    public static ColituGeckoStore Instance { get; } = new(ColituHardening.UserConfigPath, () => NewDeviceKeyAsync(ColituGecko.ExecutablePath, NewKeyLimit));

    private readonly Func<string, string> _path;
    private readonly Func<Task<string?>> _newKey;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _making = new(1, 1);
    private ColituGeckoDeviceKey? _key;
    private bool _keyRead;
    private long _newKeyFailedAt;
    private int _account;

    /// <param name="path">Full path of one of the store's files.</param>
    /// <param name="newKey">Prints a new device key (tests replace gecko-client).</param>
    internal ColituGeckoStore(Func<string, string> path, Func<Task<string?>> newKey)
    {
        _path = path;
        _newKey = newKey;
    }

    private string KeyPath => _path("colitu-gecko-key.dat");
    private string MemoryPath => _path("colitu-gecko-memory.dat");

    /// <summary>Raised after <see cref="ForgetAccount"/>.</summary>
    public event Action? AccountForgotten;

    /// <summary>Goes up at every sign-out: an answer that was asked for under another number belongs to an account that is gone.</summary>
    public int Account => Volatile.Read(ref _account);

    /// <summary>The key of this account; null when there is none (yet) or it cannot be read.</summary>
    public ColituGeckoDeviceKey? DeviceKey
    {
        get
        {
            lock (_gate)
            {
                if (!_keyRead)
                {
                    _keyRead = true;
                    _key = ColituGeckoDeviceKey.Parse(Read(KeyPath));
                }
                return _key;
            }
        }
    }

    /// <summary>
    /// The key of this account, made on first use. Null when gecko-client makes none (missing, hung, an
    /// older one) or it cannot be stored: the panel is then asked without a key.
    /// </summary>
    public async Task<ColituGeckoDeviceKey?> EnsureDeviceKeyAsync()
    {
        if (DeviceKey is { } held)
        {
            return held;
        }
        await _making.WaitAsync().ConfigureAwait(false);
        try
        {
            if (DeviceKey is { } made)
            {
                return made;
            }
            if (_newKeyFailedAt != 0 && Environment.TickCount64 - _newKeyFailedAt < (long)NewKeyRetry.TotalMilliseconds)
            {
                return null;
            }
            var account = Account;
            var key = ColituGeckoDeviceKey.Parse(await _newKey().ConfigureAwait(false));
            lock (_gate)
            {
                if (key != null && account == _account)
                {
                    ColituHardening.WritePrivateText(KeyPath, ColituHardening.Protect(key.ToJson()));
                    _key = key;
                    return key;
                }
            }
            if (key == null)
            {
                _newKeyFailedAt = Environment.TickCount64;
            }
            return null;
        }
        catch (Exception ex)
        {
            // Type only: a message could quote the output.
            Logging.SaveLog($"ColituGeckoStore.EnsureDeviceKey: {ex.GetType().Name}");
            _newKeyFailedAt = Environment.TickCount64;
            return null;
        }
        finally
        {
            _making.Release();
        }
    }

    /// <summary>gecko-client's last memory event (a JSON object as text); null when there is none.</summary>
    public string? Memory
    {
        get
        {
            lock (_gate)
            {
                return Read(MemoryPath);
            }
        }
    }

    /// <summary>Keeps a memory event; false when it is empty or too large.</summary>
    public bool SaveMemory(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxMemoryChars)
        {
            return false;
        }
        try
        {
            lock (_gate)
            {
                ColituHardening.WritePrivateText(MemoryPath, ColituHardening.Protect(json));
            }
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituGeckoStore.SaveMemory: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Sign-out, or another account signs in: the device key goes, and with it everything that was asked
    /// for with it (<see cref="Account"/>). The memory of the networks stays.
    /// </summary>
    public void ForgetAccount()
    {
        lock (_gate)
        {
            _account++;
            _key = null;
            _keyRead = true;
            _newKeyFailedAt = 0;
            try
            {
                File.Delete(KeyPath);
            }
            catch (Exception ex)
            {
                // The next account's key replaces the file.
                Logging.SaveLog($"ColituGeckoStore.ForgetAccount: {ex.GetType().Name}");
            }
        }
        ColituGeckoReports.Instance.Clear();
        AccountForgotten?.Invoke();
    }

    private static string? Read(string path)
    {
        try
        {
            return File.Exists(path) ? ColituHardening.Unprotect(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituGeckoStore.Read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Runs <c>gecko-client -new-device-key</c>; its first output line, or null. Ended when it takes longer than <paramref name="limit"/>.</summary>
    internal static async Task<string?> NewDeviceKeyAsync(string clientPath, TimeSpan limit)
    {
        if (!File.Exists(clientPath))
        {
            return null;
        }
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(clientPath, ["-new-device-key"])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.Start();
        using var end = new CancellationTokenSource(limit);
        try
        {
            process.StandardInput.Close();
            _ = process.StandardError.ReadToEndAsync(end.Token);
            // WaitAsync: a read from a pipe does not always listen to its token.
            var line = await process.StandardOutput.ReadLineAsync(end.Token).AsTask().WaitAsync(end.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(end.Token).ConfigureAwait(false);
            return process.ExitCode == 0 ? line : null;
        }
        catch (OperationCanceledException)
        {
            Logging.SaveLog($"ColituGeckoStore: gecko-client made no device key within {limit.TotalSeconds:0} s");
            return null;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch
            {
                // Already gone.
            }
        }
    }
}
