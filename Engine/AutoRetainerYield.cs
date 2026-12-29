using System;
using System.IO;
using System.Text.Json;

namespace RetainerPriceAdjuster.Engine;

/// <summary>
/// Read-only bridge to AutoRetainer. Probes its Dalamud IPC endpoints to see
/// whether it is loaded and not suppressed, and reads the venture schedule it
/// caches in its config file so our automatic runs can give it a few minutes
/// of space around when a retainer venture ends. Every lookup degrades to
/// "no AutoRetainer" on any failure, so the plugin works fine without it.
/// </summary>
public sealed class AutoRetainerYield
{
    private const string InitEntry = "AutoRetainer.Init";
    private const string SuppressedEntry = "AutoRetainer.GetSuppressed";

    // How far before/after a venture end we hold our own run.
    private static readonly TimeSpan PreBuffer = TimeSpan.FromMinutes(1);

    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<object>? _init;
    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<bool>? _suppressedProbe;

    private long _lastProbeAt;
    private bool _loaded;
    private bool _suppressed;

    private long _lastConfigReadAt;
    private bool _hasVentureEnd;
    private DateTimeOffset _latestVentureEnd;

    public AutoRetainerYield()
    {
        try { _init = Plugin.PluginInterface.GetIpcSubscriber<object>(InitEntry); }
        catch { _init = null; }

        try { _suppressedProbe = Plugin.PluginInterface.GetIpcSubscriber<bool>(SuppressedEntry); }
        catch { _suppressedProbe = null; }
    }

    /// <summary>True when the AutoRetainer IPC endpoints answer.</summary>
    public bool Loaded
    {
        get { Probe(); return _loaded; }
    }

    /// <summary>True when AutoRetainer is loaded but currently suppressed by the user.</summary>
    public bool Suppressed
    {
        get { Probe(); return _suppressed; }
    }

    /// <summary>
    /// True when AutoRetainer is loaded, not suppressed, and one of this
    /// character's retainers has a venture ending inside the yield window.
    /// <paramref name="until"/> is the earliest time we may act again.
    /// </summary>
    public bool InYieldWindow(out DateTimeOffset until)
    {
        until = default;
        Probe();
        if (!_loaded || _suppressed)
            return false;

        var minutes = Plugin.Config.AutoRetainerYieldMinutes;
        if (minutes <= 0)
            return false;

        var now = DateTimeOffset.UtcNow;
        var ventEnd = LatestVentureEnd(now);
        if (ventEnd == null)
            return false;

        var start = ventEnd.Value - PreBuffer;
        var end = ventEnd.Value + TimeSpan.FromMinutes(minutes);
        if (now < start || now > end)
            return false;

        until = end;
        return true;
    }

    /// <summary>One-line status for the settings window.</summary>
    public string StatusLine()
    {
        Probe();
        if (!_loaded)
            return "AutoRetainer: not detected.";
        if (_suppressed)
            return "AutoRetainer: detected (suppressed, no conflict expected).";
        return Plugin.Config.AutoRetainerYieldMinutes > 0
            ? $"AutoRetainer: detected - yielding {Plugin.Config.AutoRetainerYieldMinutes} min around venture ends."
            : "AutoRetainer: detected - venture-end yielding is disabled.";
    }

    private void Probe()
    {
        var now = Environment.TickCount64;
        if (now - _lastProbeAt < 30_000)
            return;
        _lastProbeAt = now;

        _loaded = false;
        _suppressed = false;
        if (_init != null)
        {
            try { _init.InvokeAction(); _loaded = true; }
            catch { _loaded = false; }
        }

        if (_loaded && _suppressedProbe != null)
        {
            try { _suppressed = _suppressedProbe.InvokeFunc(); }
            catch { _suppressed = false; }
        }
    }

    private DateTimeOffset? LatestVentureEnd(DateTimeOffset now)
    {
        var nowMs = Environment.TickCount64;
        if (!_hasVentureEnd || nowMs - _lastConfigReadAt > 60_000)
        {
            _lastConfigReadAt = nowMs;
            _hasVentureEnd = false;
            _latestVentureEnd = default;
            ReadVentureSchedule();
        }

        // Ignore stale schedule data (venture ended long ago).
        if (!_hasVentureEnd || _latestVentureEnd < now.AddMinutes(-30))
            return null;

        return _latestVentureEnd;
    }

    private void ReadVentureSchedule()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".xlcore", "pluginConfigs", "AutoRetainer", "DefaultConfig.json");
            if (!File.Exists(path))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("OfflineData", out var offline) ||
                offline.ValueKind != JsonValueKind.Array)
                return;

            var cid = (long)Plugin.PlayerState.ContentId;
            foreach (var chara in offline.EnumerateArray())
            {
                if (!chara.TryGetProperty("CID", out var cidEl) ||
                    cidEl.ValueKind != JsonValueKind.Number ||
                    cidEl.GetInt64() != cid)
                    continue;

                if (!chara.TryGetProperty("RetainerData", out var rets) ||
                    rets.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var ret in rets.EnumerateArray())
                {
                    if (ret.TryGetProperty("VentureEndsAt", out var vEl) &&
                        vEl.ValueKind == JsonValueKind.Number)
                    {
                        var secs = vEl.GetInt64();
                        if (secs <= 0)
                            continue;

                        var end = DateTimeOffset.FromUnixTimeSeconds(secs);
                        if (end > _latestVentureEnd)
                        {
                            _latestVentureEnd = end;
                            _hasVentureEnd = true;
                        }
                    }
                }
            }
        }
        catch
        {
            // AutoRetainer absent or config unreadable: behave as if not installed.
        }
    }
}