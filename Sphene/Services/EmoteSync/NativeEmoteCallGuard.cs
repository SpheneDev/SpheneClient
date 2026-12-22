using Dalamud.Plugin;
using Microsoft.Extensions.Logging;

namespace Sphene.Services.EmoteSync;

/// <summary>
/// Crash circuit breaker for native emote calls. PlayEmote/SetMode are native functions
/// whose access violations kill the process before any managed catch can run. Before every
/// call the attempt is persisted to a sentinel file which is deleted only when the call
/// returns - if the process dies inside the native call, the file survives and the next
/// startup permanently disables native emote correction for this client version.
/// </summary>
public sealed class NativeEmoteCallGuard
{
    private readonly ILogger<NativeEmoteCallGuard> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private volatile bool _nativeCallsDisabled;

    public NativeEmoteCallGuard(ILogger<NativeEmoteCallGuard> logger, IDalamudPluginInterface pluginInterface)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        EvaluateCrashBreadcrumb();
    }

    public bool NativeCallsDisabled => _nativeCallsDisabled;

    private string SentinelPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "emote-nativecall-inflight");
    private string DisabledPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "emote-nativecall-crashed-version");

    private void EvaluateCrashBreadcrumb()
    {
        try
        {
            var currentVersion = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)).ToString();
            if (File.Exists(SentinelPath))
            {
                var attempt = File.ReadAllText(SentinelPath);
                _logger.LogWarning("Native emote correction crashed the game process in a previous session (attempt: {attempt}) - native emote correction is DISABLED for version {version}. Report this with a support report.",
                    attempt.Trim(), currentVersion);
                File.WriteAllText(DisabledPath, currentVersion);
                try { File.Delete(SentinelPath); } catch { /* deletion is best-effort */ }
                _nativeCallsDisabled = true;
                return;
            }

            if (File.Exists(DisabledPath))
            {
                var crashedVersion = File.ReadAllText(DisabledPath).Trim();
                if (string.Equals(crashedVersion, currentVersion, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Native emote correction remains disabled: it crashed the game on this client version ({version}) before", currentVersion);
                    _nativeCallsDisabled = true;
                }
                else
                {
                    try { File.Delete(DisabledPath); } catch { /* deletion is best-effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "NativeEmoteCallGuard: crash breadcrumb evaluation failed");
        }
    }

    /// <summary>
    /// Runs a native emote call guarded by the crash sentinel. Returns false without
    /// invoking when correction is disabled or the sentinel cannot be written -
    /// an unguarded native call is never executed.
    /// </summary>
    public bool InvokeGuarded(string context, Func<bool> nativeCall)
    {
        if (_nativeCallsDisabled) return false;

        try
        {
            File.WriteAllText(SentinelPath, $"{context}:{DateTime.UtcNow:O}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NativeEmoteCallGuard: cannot write sentinel - refusing unguarded native call");
            return false;
        }

        try
        {
            return nativeCall();
        }
        finally
        {
            try { File.Delete(SentinelPath); } catch { /* deletion is best-effort */ }
        }
    }
}
