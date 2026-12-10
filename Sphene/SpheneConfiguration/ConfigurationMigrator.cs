using Sphene.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.SpheneConfiguration.Configurations;
using System.Text.Json;

namespace Sphene.SpheneConfiguration;

public class ConfigurationMigrator(ILogger<ConfigurationMigrator> logger, TransientConfigService transientConfigService,
    ServerConfigService serverConfigService, PairCharacterCacheConfigService pairCharacterCacheConfigService,
    SpheneConfigService spheneConfigService) : IHostedService
{
    private readonly ILogger<ConfigurationMigrator> _logger = logger;

    public void Migrate()
    {
        MigratePairCharacterCache();
        MigrateTestServerUrl();

        if (transientConfigService.Current.Version == 0)
        {
            _logger.LogInformation("Migrating Transient Config V0 => V1");
            transientConfigService.Current.TransientConfigs.Clear();
            transientConfigService.Current.Version = 1;
            transientConfigService.Save();
        }

        if (serverConfigService.Current.Version == 1)
        {
            _logger.LogInformation("Migrating Server Config V1 => V2");
            var centralServer = serverConfigService.Current.ServerStorage.Find(f => f.ServerName.Equals("Lunae Crescere Incipientis (Central Server EU)", StringComparison.Ordinal));
            if (centralServer != null)
            {
                centralServer.ServerName = ApiController.MainServer;
            }
            serverConfigService.Current.Version = 2;
            serverConfigService.Save();
        }

        if (serverConfigService.Current.Version == 2)
        {
            _logger.LogInformation("Migrating Server Config V2 => V3");
            // Reset CurrentServer to 0 to ensure users get the correct default server after server order fix
            serverConfigService.Current.CurrentServer = 0;
            serverConfigService.Current.Version = 3;
            serverConfigService.Save();
        }

        if (serverConfigService.Current.Version == 3)
        {
            _logger.LogInformation("Migrating Server Config V3 => V4");
            CleanupDuplicateServers();
            serverConfigService.Current.Version = 4;
            serverConfigService.Save();
        }
    }

    private void MigrateTestServerUrl()
    {
        // Test server moved behind a reverse proxy: the direct-port endpoint is replaced
        // by the proxied TLS endpoint. Only rewrite the known legacy defaults, never custom URLs.
        var url = spheneConfigService.Current.TestServerApiUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        var normalized = url.TrimEnd('/');
        if (string.Equals(normalized, "ws://test.sphene.online:6000", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "http://test.sphene.online:6000", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "wss://test.sphene.online:6000", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "https://test.sphene.online:6000", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Migrating test server URL to reverse proxy endpoint (was: {oldUrl})", url);
            spheneConfigService.Current.TestServerApiUrl = "wss://test.sphene.online";
            spheneConfigService.Save();
        }
    }

    private void MigratePairCharacterCache()
    {
        if (pairCharacterCacheConfigService.Current.Version < 2)
        {
            pairCharacterCacheConfigService.Current.PairCharacterDataCache ??= [];
            pairCharacterCacheConfigService.Current.PairMinionMountDataCache ??= [];
            pairCharacterCacheConfigService.Current.Version = 2;
            pairCharacterCacheConfigService.Save();
            _logger.LogInformation("Migrated pair character cache config to V2");
        }

        if (pairCharacterCacheConfigService.Current.PairCharacterDataCache.Count > 0)
        {
            return;
        }

        if (!File.Exists(transientConfigService.ConfigurationPath))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(transientConfigService.ConfigurationPath));
            if (!document.RootElement.TryGetProperty("PairCharacterDataCache", out var cacheProperty))
            {
                return;
            }

            var migrated = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, PairCharacterCacheConfig.CachedPairCharacterData>>>(cacheProperty.GetRawText());
            if (migrated == null || migrated.Count == 0)
            {
                return;
            }

            pairCharacterCacheConfigService.Current.PairCharacterDataCache = migrated;
            pairCharacterCacheConfigService.Save();
            _logger.LogInformation("Migrated pair character cache to dedicated config");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to migrate pair character cache");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Migrate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private void CleanupDuplicateServers()
    {
        var servers = serverConfigService.Current.ServerStorage;
        var duplicateGroups = servers
            .GroupBy(s => s.ServerName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in duplicateGroups)
        {
            var duplicates = group.OrderBy(s => s.ServerUri, StringComparer.Ordinal).ToList();
            _logger.LogInformation("Found {Count} duplicate servers with name '{ServerName}'", duplicates.Count, group.Key);

            // Keep the first server (usually the original one) and remove the rest
            for (int i = 1; i < duplicates.Count; i++)
            {
                var serverToRemove = duplicates[i];
                _logger.LogInformation("Removing duplicate server: {Name} ({Uri})", serverToRemove.ServerName, serverToRemove.ServerUri);
                servers.Remove(serverToRemove);
            }
        }

        // Ensure CurrentServer index is still valid after cleanup
        if (serverConfigService.Current.CurrentServer >= servers.Count)
        {
            _logger.LogInformation("Adjusting CurrentServer index from {Index} to 0 after cleanup", serverConfigService.Current.CurrentServer);
            serverConfigService.Current.CurrentServer = 0;
        }
    }
}
