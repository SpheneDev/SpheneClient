using Microsoft.Extensions.Logging;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.SpheneConfiguration.Models;
using System.Security.Cryptography;
using System.Text;

namespace Sphene.Services;

/// <summary>
/// Session-content gate - the single boundary where account/server-scoped community state is wiped
/// and per-account storage is bound.
///
/// Boundaries:
///  - <see cref="DisconnectedMessage"/> (real disconnect, logout, account/server switch reconnect -
///    transient in-grace SignalR reconnects never reach this message)
///  - <see cref="OnSessionEstablished"/> under a different (server, UID) identity than the last bind
///  - <see cref="System.IDisposable.Dispose"/>
///
/// Wipe fan-out: <see cref="SessionContentWipedMessage"/> for mediator subscribers plus
/// <see cref="RegisterWipe"/> callbacks for stores/services without a mediator subscription.
/// Every registered target is invoked even when an earlier one throws.
///
/// Per-account persistence: <see cref="TryContentDirectory"/> hands out directories under
/// {configDir}/usercontent/{serverSlug}-{serverHash}/u-{uid}/ and <see cref="ContextData"/> exposes
/// the account's config bucket (see <see cref="AccountContextData"/>). First bind migrates the
/// legacy global fields into the bucket; legacy file stores are copied forward lazily by consumers.
/// Content-addressed caches (community-media, URL-hash image cache) intentionally stay shared.
/// </summary>
public sealed class SessionContentGate : DisposableMediatorSubscriberBase
{
    private readonly record struct SessionIdentity(string ServerKey, string AccountKey)
    {
        // default(SessionIdentity) leaves both keys null - Length would NRE on the first bind.
        public bool IsBound => ServerKey is { Length: > 0 } && AccountKey is { Length: > 0 };
    }

    private readonly record struct WipeRegistration(string Name, Action Wipe);

    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly SpheneConfigService _configService;
    private readonly string _configDirectory;
    private readonly Lock _sync = new();
    private readonly List<WipeRegistration> _registrations = [];
    private SessionIdentity _identity;
    private string? _contentRoot;
    private AccountContextData? _contextData;
    private int _generation;

    public SessionContentGate(ILogger<SessionContentGate> logger, SpheneMediator mediator,
        ServerConfigurationManager serverConfigManager, SpheneConfigService configService,
        string configDirectory) : base(logger, mediator)
    {
        _serverConfigManager = serverConfigManager;
        _configService = configService;
        _configDirectory = configDirectory;
        Mediator.Subscribe<DisconnectedMessage>(this, _ => WipeAll(SessionWipeReason.Disconnect));
    }

    /// <summary>Monotonic wipe counter - async consumers compare against their captured generation.</summary>
    public int Generation
    {
        get { lock (_sync) return _generation; }
    }

    /// <summary>The current account's config bucket; null while no session is bound.</summary>
    public AccountContextData? ContextData
    {
        get { lock (_sync) return _contextData; }
    }

    /// <summary>Register a wipe callback invoked on every session boundary. Idempotent, non-blocking.</summary>
    public void RegisterWipe(string name, Action wipe)
    {
        lock (_sync) _registrations.Add(new WipeRegistration(name, wipe));
    }

    /// <summary>
    /// Called by ApiController right before a ConnectedMessage is published. Detects server/account
    /// switches, runs a wipe for identity changes and binds the account's content root + config bucket.
    /// </summary>
    public void OnSessionEstablished(string? uid)
    {
        var server = _serverConfigManager.CurrentServer;
        var identity = new SessionIdentity(NormalizeServerKey(server?.ServerUri), uid ?? string.Empty);
        SessionWipeReason? reason = null;
        lock (_sync)
        {
            if (!identity.Equals(_identity))
            {
                var wasBound = _identity.IsBound;
                // Unbound -> bound is a session start, not a switch - there is no
                // older session content to wipe, so skip the wipe pipeline.
                reason = !wasBound ? null
                    : !string.Equals(identity.ServerKey, _identity.ServerKey, StringComparison.Ordinal)
                        ? SessionWipeReason.ServerSwitch
                        : SessionWipeReason.AccountSwitch;
                _identity = identity;
                _contentRoot = null;
                _contextData = null;
            }
        }

        if (reason.HasValue)
        {
            Logger.LogInformation("Session context changed ({reason}) - wiping session-scoped community state", reason.Value);
            WipeAll(reason.Value);
        }
        if (identity.IsBound)
            BindContext(identity);
    }

    /// <summary>Runs all registered wipes then publishes <see cref="SessionContentWipedMessage"/>.</summary>
    public void WipeAll(SessionWipeReason reason)
    {
        WipeRegistration[] registrations;
        int generation;
        lock (_sync)
        {
            generation = ++_generation;
            registrations = _registrations.ToArray();
        }
        Logger.LogDebug("Session content wipe #{gen} ({reason}) - {count} registered targets", generation, reason, registrations.Length);
        foreach (var registration in registrations)
        {
            try { registration.Wipe(); }
            catch (Exception ex) { Logger.LogWarning(ex, "Session content wipe failed for {name}", registration.Name); }
        }
        Mediator.Publish(new SessionContentWipedMessage(reason, generation));
    }

    /// <summary>
    /// Per-account content directory for <paramref name="kind"/> (e.g. "profile-cache",
    /// "chat-e2ee"); created on demand. Null while unbound - callers keep legacy paths as fallback.
    /// </summary>
    public string? TryContentDirectory(string kind)
    {
        string? root;
        lock (_sync) root = _contentRoot;
        if (root == null) return null;
        var dir = Path.Combine(root, kind);
        try { Directory.CreateDirectory(dir); return dir; }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to create session content directory {dir}", dir);
            return null;
        }
    }

    private void BindContext(SessionIdentity identity)
    {
        var slug = Slugify(_serverConfigManager.CurrentServer?.ServerName);
        var serverHash = ShortHash(identity.ServerKey);
        var root = Path.Combine(_configDirectory, "usercontent", slug + "-" + serverHash, "u-" + Sanitize(identity.AccountKey));
        try { Directory.CreateDirectory(root); }
        catch (Exception ex) { Logger.LogDebug(ex, "Failed to create session content root {root}", root); }

        var cfg = _configService.Current;
        cfg.AccountContexts ??= new Dictionary<string, AccountContextData>(StringComparer.Ordinal);
        var key = serverHash + ":" + identity.AccountKey;
        AccountContextData context;
        lock (_sync)
        {
            if (!cfg.AccountContexts.TryGetValue(key, out context!))
            {
                context = MigrateLegacyInto(new AccountContextData(), cfg);
                cfg.AccountContexts[key] = context;
                _configService.Save();
            }
            _contentRoot = root;
            _contextData = context;
        }
    }

    private static AccountContextData MigrateLegacyInto(AccountContextData context, SpheneConfig cfg)
    {
        if (cfg.OwnedHousingProperties.Count > 0)
        {
            context.OwnedHousingProperties = [.. cfg.OwnedHousingProperties];
            cfg.OwnedHousingProperties.Clear();
        }
        if (cfg.VerifiedOwnedHousingProperties.Count > 0)
        {
            context.VerifiedOwnedHousingProperties = [.. cfg.VerifiedOwnedHousingProperties];
            cfg.VerifiedOwnedHousingProperties.Clear();
        }
        if (cfg.SuspendedAreaBoundLocationsByGroupAndProperty.Count > 0)
        {
            context.SuspendedAreaBoundLocationsByGroupAndProperty = new(cfg.SuspendedAreaBoundLocationsByGroupAndProperty, StringComparer.Ordinal);
            cfg.SuspendedAreaBoundLocationsByGroupAndProperty.Clear();
        }
        if (cfg.AreaBoundAutoPausedSyncshells.Count > 0)
        {
            context.AreaBoundAutoPausedSyncshells = [.. cfg.AreaBoundAutoPausedSyncshells];
            cfg.AreaBoundAutoPausedSyncshells.Clear();
        }
        if (cfg.SeenInboxNotificationIds.Count > 0)
        {
            context.SeenInboxNotificationIds = [.. cfg.SeenInboxNotificationIds];
            cfg.SeenInboxNotificationIds.Clear();
        }
        if (cfg.AutoLodestoneAvatarApplied)
        {
            context.AutoLodestoneAvatarApplied = true;
            cfg.AutoLodestoneAvatarApplied = false;
        }
        return context;
    }

    private static string NormalizeServerKey(string? uri)
        => string.IsNullOrWhiteSpace(uri) ? string.Empty : uri.Trim().TrimEnd('/').ToLowerInvariant();

    private static string ShortHash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();

    private static string Slugify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "server";
        var builder = new StringBuilder(name.Length);
        foreach (var c in name.Trim().ToLowerInvariant())
            builder.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0) return "server";
        return slug.Length <= 24 ? slug : slug[..24];
    }

    private static string Sanitize(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') chars[i] = '_';
        }
        return new string(chars);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { WipeAll(SessionWipeReason.Shutdown); }
            catch (Exception ex) { Logger.LogDebug(ex, "Session content wipe on shutdown failed"); }
        }
        base.Dispose(disposing);
    }
}
