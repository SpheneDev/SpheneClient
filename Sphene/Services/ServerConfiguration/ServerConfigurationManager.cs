using Dalamud.Utility;
using Sphene.API.Data;
using Sphene.API.Routes;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Models;
using Sphene.Services.Mediator;
using Sphene.WebAPI;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sphene.Services.ServerConfiguration;

public class ServerConfigurationManager
{
    private readonly ServerConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SpheneConfigService _SpheneConfigService;
    private readonly HttpClient _httpClient;
    private readonly ILogger<ServerConfigurationManager> _logger;
    private readonly SpheneMediator _spheneMediator;
    private readonly NotesConfigService _notesConfig;
    private readonly ServerTagConfigService _serverTagConfig;

    public ServerConfigurationManager(ILogger<ServerConfigurationManager> logger, ServerConfigService configService,
        ServerTagConfigService serverTagConfig, NotesConfigService notesConfig, DalamudUtilService dalamudUtil,
        SpheneConfigService SpheneConfigService, HttpClient httpClient, SpheneMediator spheneMediator)
    {
        _logger = logger;
        _configService = configService;
        _serverTagConfig = serverTagConfig;
        _notesConfig = notesConfig;
        _dalamudUtil = dalamudUtil;
        _SpheneConfigService = SpheneConfigService;
        _httpClient = httpClient;
        _spheneMediator = spheneMediator;
        EnsureMainExists();
    }

    public string CurrentApiUrl => CurrentServer.ServerUri;
    public ServerStorage CurrentServer => _configService.Current.ServerStorage[CurrentServerIndex];
    public bool SendCensusData
    {
        get
        {
            return _configService.Current.SendCensusData;
        }
        set
        {
            _configService.Current.SendCensusData = value;
            _configService.Save();
        }
    }

    public bool ShownCensusPopup
    {
        get
        {
            return _configService.Current.ShownCensusPopup;
        }
        set
        {
            _configService.Current.ShownCensusPopup = value;
            _configService.Save();
        }
    }

    public int CurrentServerIndex
    {
        set
        {
            _configService.Current.CurrentServer = value;
            _configService.Save();
        }
        get
        {
            if (_configService.Current.CurrentServer < 0)
            {
                _configService.Current.CurrentServer = 0;
                _configService.Save();
            }

            return _configService.Current.CurrentServer;
        }
    }

    public (string OAuthToken, string UID)? GetOAuth2(out bool hasMulti, int serverIdx = -1)
    {
        ServerStorage? currentServer;
        currentServer = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (currentServer == null)
        {
            currentServer = new();
            Save();
        }
        hasMulti = false;

        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cid = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult();

        // 1. Try matching by CID first (most reliable)
        var authByCid = currentServer.Authentications.FindAll(f => f.LastSeenCID != null && f.LastSeenCID != 0 && f.LastSeenCID == cid);
        if (authByCid.Count == 1)
        {
            var matchedAuth = authByCid.Single();
            if (!string.Equals(matchedAuth.CharacterName, charaName) || matchedAuth.WorldId != worldId)
            {
                _logger.LogInformation("Detected character identity change for CID {cid}: {oldName}@{oldWorld} -> {newName}@{newWorld}",
                    cid, matchedAuth.CharacterName, matchedAuth.WorldId, charaName, worldId);
                matchedAuth.CharacterName = charaName;
                matchedAuth.WorldId = worldId;
                Save();
            }

            if (!string.IsNullOrEmpty(matchedAuth.UID) && !string.IsNullOrEmpty(currentServer.OAuthToken))
            {
                _logger.LogTrace("GetOAuth2 accessed via CID, returning {key} ({keyValue}) for {chara} on {world}", matchedAuth.UID, string.Join("", currentServer.OAuthToken.Take(10)), charaName, worldId);
                return (currentServer.OAuthToken, matchedAuth.UID!);
            }

            _logger.LogTrace("GetOAuth2 accessed via CID, returning null because no UID found for {chara} on {world} or OAuthToken is not configured.", charaName, worldId);
            return null;
        }

        // 2. Fallback to name + world
        var auth = currentServer.Authentications.FindAll(f => string.Equals(f.CharacterName, charaName) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetOAuth2 accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetOAuth2 accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (!string.IsNullOrEmpty(auth.Single().UID) && !string.IsNullOrEmpty(currentServer.OAuthToken))
        {
            _logger.LogTrace("GetOAuth2 accessed, returning {key} ({keyValue}) for {chara} on {world}", auth.Single().UID, string.Join("", currentServer.OAuthToken.Take(10)), charaName, worldId);
            return (currentServer.OAuthToken, auth.Single().UID!);
        }

        _logger.LogTrace("GetOAuth2 accessed, returning null because no UID found for {chara} on {world} or OAuthToken is not configured.", charaName, worldId);

        return null;
    }

    public string? GetSecretKey(out bool hasMulti, int serverIdx = -1)
    {
        ServerStorage? currentServer;
        currentServer = serverIdx == -1 ? CurrentServer : GetServerByIndex(serverIdx);
        if (currentServer == null)
        {
            currentServer = new();
            Save();
        }
        hasMulti = false;

        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cid = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult();
        if (!currentServer.Authentications.Any() && currentServer.SecretKeys.Any())
        {
            currentServer.Authentications.Add(new Authentication()
            {
                CharacterName = charaName,
                WorldId = worldId,
                LastSeenCID = cid,
                SecretKeyIdx = currentServer.SecretKeys.Last().Key,
            });

            Save();
        }

        // 1. Try matching by CID first (most reliable)
        var authByCid = currentServer.Authentications.FindAll(f => f.LastSeenCID != null && f.LastSeenCID != 0 && f.LastSeenCID == cid);
        if (authByCid.Count == 1)
        {
            var matchedAuth = authByCid.Single();
            if (!string.Equals(matchedAuth.CharacterName, charaName, StringComparison.Ordinal) || matchedAuth.WorldId != worldId)
            {
                _logger.LogInformation("Detected character identity change for CID {cid}: {oldName}@{oldWorld} -> {newName}@{newWorld}",
                    cid, matchedAuth.CharacterName, matchedAuth.WorldId, charaName, worldId);
                matchedAuth.CharacterName = charaName;
                matchedAuth.WorldId = worldId;
                Save();
            }

            if (currentServer.SecretKeys.TryGetValue(matchedAuth.SecretKeyIdx, out var secretKey))
            {
                return secretKey.Key;
            }

            _logger.LogTrace("GetSecretKey accessed via CID, returning null because no fitting key found for {chara} on {world} for idx {idx}.", charaName, worldId, matchedAuth.SecretKeyIdx);
            return null;
        }

        // 2. Fallback to name + world
        var auth = currentServer.Authentications.FindAll(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);
        if (auth.Count >= 2)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because multiple ({count}) identical characters.", auth.Count);
            hasMulti = true;
            return null;
        }

        if (auth.Count == 0)
        {
            _logger.LogTrace("GetSecretKey accessed, returning null because no set up characters for {chara} on {world}", charaName, worldId);
            return null;
        }

        if (auth.Single().LastSeenCID != cid)
        {
            auth.Single().LastSeenCID = cid;
            _logger.LogTrace("GetSecretKey accessed, updating CID for {chara} on {world} to {cid}", charaName, worldId, cid);
            Save();
        }

        if (currentServer.SecretKeys.TryGetValue(auth.Single().SecretKeyIdx, out var fallbackSecretKey))
        {
            _logger.LogTrace("GetSecretKey accessed, returning {key} ({keyValue}) for {chara} on {world}", fallbackSecretKey.FriendlyName, string.Join("", fallbackSecretKey.Key.Take(10)), charaName, worldId);
            return fallbackSecretKey.Key;
        }

        _logger.LogTrace("GetSecretKey accessed, returning null because no fitting key found for {chara} on {world} for idx {idx}.", charaName, worldId, auth.Single().SecretKeyIdx);

        return null;
    }

    public string[] GetServerApiUrls()
    {
        return _configService.Current.ServerStorage.Select(v => v.ServerUri).ToArray();
    }

    public ServerStorage GetServerByIndex(int idx)
    {
        try
        {
            return _configService.Current.ServerStorage[idx];
        }
        catch
        {
            _configService.Current.CurrentServer = 0;
            EnsureMainExists();
            return CurrentServer!;
        }
    }

    public string GetDiscordUserFromToken(ServerStorage server)
    {
        JwtSecurityTokenHandler handler = new JwtSecurityTokenHandler();
        if (string.IsNullOrEmpty(server.OAuthToken)) return string.Empty;
        try
        {
            var token = handler.ReadJwtToken(server.OAuthToken);
            return token.Claims.First(f => string.Equals(f.Type, "discord_user", StringComparison.Ordinal)).Value!;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read jwt, resetting it");
            server.OAuthToken = null;
            Save();
            return string.Empty;
        }
    }

    public string[] GetServerNames()
    {
        return _configService.Current.ServerStorage.Select(v => v.ServerName).ToArray();
    }

    public bool HasValidConfig()
    {
        return CurrentServer != null && CurrentServer.Authentications.Count > 0;
    }

    public void Save()
    {
        var caller = new StackTrace().GetFrame(1)?.GetMethod()?.ReflectedType?.Name ?? "Unknown";
        _logger.LogDebug("{caller} Calling config save", caller);
        _configService.Save();
    }

    public void SelectServer(int idx)
    {
        _configService.Current.CurrentServer = idx;
        CurrentServer!.FullPause = false;
        Save();
    }

    internal void AddCurrentCharacterToServer(int serverSelectionIndex = -1, int secretKeyIdx = -1)
    {
        if (serverSelectionIndex == -1) serverSelectionIndex = CurrentServerIndex;
        var server = GetServerByIndex(serverSelectionIndex);
        var charaName = _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cid = _dalamudUtil.GetCIDAsync().GetAwaiter().GetResult();

        if (server.Authentications.Any(c => c.LastSeenCID != null && c.LastSeenCID != 0 && c.LastSeenCID == cid))
            return;

        if (server.Authentications.Any(c => string.Equals(c.CharacterName, charaName, StringComparison.Ordinal)
                && c.WorldId == worldId))
            return;

        int selectedKey = secretKeyIdx;
        if (selectedKey == -1 && !server.UseOAuth2 && server.SecretKeys.Any())
        {
            selectedKey = server.SecretKeys.Last().Key;
        }

        server.Authentications.Add(new Authentication()
        {
            CharacterName = charaName,
            WorldId = worldId,
            SecretKeyIdx = !server.UseOAuth2 ? selectedKey : -1,
            LastSeenCID = cid
        });
        Save();
    }

    internal void AddEmptyCharacterToServer(int serverSelectionIndex)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        server.Authentications.Add(new Authentication()
        {
            SecretKeyIdx = server.SecretKeys.Any() ? server.SecretKeys.First().Key : -1,
        });
        Save();
    }

    internal int AddSecretKey(int serverSelectionIndex, string key, string friendlyName)
    {
        if (serverSelectionIndex == -1) serverSelectionIndex = CurrentServerIndex;
        var server = GetServerByIndex(serverSelectionIndex);
        int nextIdx = server.SecretKeys.Keys.Count > 0 ? server.SecretKeys.Keys.Max() + 1 : 0;
        while (server.SecretKeys.ContainsKey(nextIdx))
        {
            nextIdx++;
        }
        server.SecretKeys[nextIdx] = new SecretKey()
        {
            Key = key,
            FriendlyName = friendlyName
        };
        Save();
        return nextIdx;
    }

    internal void AddOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Add(tag);
        _serverTagConfig.Save();
    }

    internal void AddTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Add(tag);
        _serverTagConfig.Save();
        _spheneMediator.Publish(new StructuralRefreshUiMessage());
    }

    internal void AddTagForUid(string uid, string tagName)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            tags.Add(tagName);
        }
        else
        {
            CurrentServerTagStorage().UidServerPairedUserTags[uid] = [tagName];
        }

        _serverTagConfig.Save();
        _spheneMediator.Publish(new StructuralRefreshUiMessage());
    }

    internal bool ContainsOpenPairTag(string tag)
    {
        return CurrentServerTagStorage().OpenPairTags.Contains(tag);
    }

    internal IReadOnlyCollection<string> GetOpenPairTags()
    {
        return [.. CurrentServerTagStorage().OpenPairTags];
    }

    internal bool ContainsTag(string uid, string tag)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            return tags.Contains(tag, StringComparer.Ordinal);
        }

        return false;
    }

    internal string? GetNoteForGid(string gID)
    {
        if (CurrentNotesStorage().GidServerComments.TryGetValue(gID, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }

        return null;
    }

    internal string? GetNoteForUid(string uid)
    {
        if (CurrentNotesStorage().UidServerComments.TryGetValue(uid, out var note))
        {
            if (string.IsNullOrEmpty(note)) return null;
            return note;
        }
        return null;
    }

    internal string GetPreferredUserDisplayName(string? uid, string? aliasOrUid)
    {
        if (!string.IsNullOrWhiteSpace(uid))
        {
            var note = GetNoteForUid(uid);
            if (!string.IsNullOrWhiteSpace(note))
            {
                return note;
            }
        }

        if (!string.IsNullOrWhiteSpace(aliasOrUid))
        {
            return aliasOrUid;
        }

        return uid ?? string.Empty;
    }

    /// <summary>Preferred display name for a user: local note, then display name, then alias/UID.</summary>
    internal string GetPreferredUserDisplayName(UserData user)
    {
        return GetPreferredUserDisplayName(user.UID,
            string.IsNullOrWhiteSpace(user.DisplayName) ? user.AliasOrUID : user.DisplayName);
    }

    internal HashSet<string> GetServerAvailablePairTags()
    {
        return CurrentServerTagStorage().ServerAvailablePairTags;
    }

    internal Dictionary<string, List<string>> GetUidServerPairedUserTags()
    {
        return CurrentServerTagStorage().UidServerPairedUserTags;
    }

    internal HashSet<string> GetUidsForTag(string tag)
    {
        return CurrentServerTagStorage().UidServerPairedUserTags.Where(p => p.Value.Contains(tag, StringComparer.Ordinal)).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
    }

    internal bool HasTags(string uid)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            return tags.Any();
        }

        return false;
    }

    internal void RemoveCharacterFromServer(int serverSelectionIndex, Authentication item)
    {
        var server = GetServerByIndex(serverSelectionIndex);
        server.Authentications.Remove(item);
        Save();
    }

    internal void RemoveOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Remove(tag);
        _serverTagConfig.Save();
    }

    internal void RemoveTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Remove(tag);
        foreach (var uid in GetUidsForTag(tag))
        {
            RemoveTagForUid(uid, tag, save: false);
        }
        _serverTagConfig.Save();
        _spheneMediator.Publish(new StructuralRefreshUiMessage());
    }

    internal void RemoveTagForUid(string uid, string tagName, bool save = true)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            tags.Remove(tagName);

            if (save)
            {
                _serverTagConfig.Save();
                _spheneMediator.Publish(new StructuralRefreshUiMessage());
            }
        }
    }

    internal bool RemoveLocalUserState(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        var removedTags = CurrentServerTagStorage().UidServerPairedUserTags.Remove(uid);
        var removedNote = CurrentNotesStorage().UidServerComments.Remove(uid);
        if (removedTags)
        {
            _serverTagConfig.Save();
        }
        if (removedNote)
        {
            _notesConfig.Save();
        }
        if (removedTags || removedNote)
        {
            _spheneMediator.Publish(new StructuralRefreshUiMessage());
        }
        return removedTags || removedNote;
    }

    internal void RenameTag(string oldName, string newName)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Remove(oldName);
        CurrentServerTagStorage().ServerAvailablePairTags.Add(newName);
        foreach (var existingTags in CurrentServerTagStorage().UidServerPairedUserTags.Select(k => k.Value))
        {
            if (existingTags.Remove(oldName))
                existingTags.Add(newName);
        }
    }

    internal void SaveNotes()
    {
        _notesConfig.Save();
        _spheneMediator.Publish(new RefreshUiMessage());
    }

    internal void SetNoteForGid(string gid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(gid)) return;

        CurrentNotesStorage().GidServerComments[gid] = note;
        if (!save) return;
        _notesConfig.Save();
        _spheneMediator.Publish(new RefreshUiMessage());
    }

    internal void SetNoteForUid(string uid, string note, bool save = true)
    {
        if (string.IsNullOrEmpty(uid)) return;

        CurrentNotesStorage().UidServerComments[uid] = note;
        if (!save) return;
        _notesConfig.Save();
        _spheneMediator.Publish(new RefreshUiMessage());
    }

    internal void AutoPopulateNoteForUid(string uid, string note)
    {
        if (!_SpheneConfigService.Current.AutoPopulateEmptyNotesFromCharaName
            || GetNoteForUid(uid) != null)
            return;

        SetNoteForUid(uid, note, save: true);
    }

    private ServerNotesStorage CurrentNotesStorage()
    {
        TryCreateCurrentNotesStorage();
        return _notesConfig.Current.ServerNotes[CurrentApiUrl];
    }

    private ServerTagStorage CurrentServerTagStorage()
    {
        TryCreateCurrentServerTagStorage();
        return _serverTagConfig.Current.ServerTagStorage[CurrentApiUrl];
    }

    private void EnsureMainExists()
    {
        const string mainServerName = "Sphene Server";
        const string mainServerUri = "wss://sphene.online";
        const string oldMainServerUri = "ws://sphene.online:6000";

        var servers = _configService.Current.ServerStorage;
        bool hasMainServer = false;
        int mainServerIndex = -1;
        List<int> duplicateMainServerIndices = new();
        List<int> indicesToRemove = new();

        for (int i = 0; i < servers.Count; i++)
        {
            var server = servers[i];

            if (server.ServerUri.Contains("test.sphene.online", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(server.ServerName, "Sphene Test Server", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(server.ServerName, "Sphene Debug Server", StringComparison.OrdinalIgnoreCase))
            {
                indicesToRemove.Add(i);
                continue;
            }

            bool isMainServer = string.Equals(server.ServerName, mainServerName, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(server.ServerUri, mainServerUri, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(server.ServerUri, oldMainServerUri, StringComparison.OrdinalIgnoreCase) ||
                                (server.ServerUri.Contains("sphene.online", StringComparison.OrdinalIgnoreCase) &&
                                 !server.ServerUri.Contains("test", StringComparison.OrdinalIgnoreCase) &&
                                 server.ServerName.Contains("Sphene", StringComparison.OrdinalIgnoreCase) &&
                                 server.ServerName.Contains("Server", StringComparison.OrdinalIgnoreCase) &&
                                 !server.ServerName.Contains("Test", StringComparison.OrdinalIgnoreCase) &&
                                 !server.ServerName.Contains("Debug", StringComparison.OrdinalIgnoreCase));

            if (!isMainServer)
                continue;

            if (!hasMainServer)
            {
                hasMainServer = true;
                mainServerIndex = i;
                server.ServerName = mainServerName;
                
                // Migrate old URI to new URI while preserving all user data
                if (string.Equals(server.ServerUri, oldMainServerUri, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Migrating server URI from {oldUri} to {newUri} for server {serverName}", oldMainServerUri, mainServerUri, server.ServerName);
                }
                server.ServerUri = mainServerUri;
                server.UseOAuth2 = false;
            }
            else
            {
                duplicateMainServerIndices.Add(i);
            }
        }

        foreach (int idx in indicesToRemove.Distinct().OrderByDescending(x => x))
        {
            if (idx < 0 || idx >= servers.Count)
                continue;

            servers.RemoveAt(idx);
        }

        if (indicesToRemove.Count > 0)
        {
            hasMainServer = false;
            mainServerIndex = -1;
            duplicateMainServerIndices.Clear();

            for (int i = 0; i < servers.Count; i++)
            {
                var server = servers[i];

                bool isMainServer = string.Equals(server.ServerName, mainServerName, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(server.ServerUri, mainServerUri, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(server.ServerUri, oldMainServerUri, StringComparison.OrdinalIgnoreCase) ||
                                    (server.ServerUri.Contains("sphene.online", StringComparison.OrdinalIgnoreCase) &&
                                     !server.ServerUri.Contains("test", StringComparison.OrdinalIgnoreCase) &&
                                     server.ServerName.Contains("Sphene", StringComparison.OrdinalIgnoreCase) &&
                                     server.ServerName.Contains("Server", StringComparison.OrdinalIgnoreCase) &&
                                     !server.ServerName.Contains("Test", StringComparison.OrdinalIgnoreCase) &&
                                     !server.ServerName.Contains("Debug", StringComparison.OrdinalIgnoreCase));

                if (!isMainServer)
                    continue;

                if (!hasMainServer)
                {
                    hasMainServer = true;
                    mainServerIndex = i;
                    server.ServerName = mainServerName;
                    
                    // Migrate old URI to new URI while preserving all user data
                    if (string.Equals(server.ServerUri, oldMainServerUri, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("Migrating server URI from {oldUri} to {newUri} for server {serverName}", oldMainServerUri, mainServerUri, server.ServerName);
                    }
                    server.ServerUri = mainServerUri;
                    server.UseOAuth2 = false;
                }
                else
                {
                    duplicateMainServerIndices.Add(i);
                }
            }
        }

        if (hasMainServer && (mainServerIndex < 0 || mainServerIndex >= servers.Count))
        {
            hasMainServer = false;
            mainServerIndex = -1;
            duplicateMainServerIndices.Clear();
        }

        ConsolidateServerData(servers, mainServerIndex, duplicateMainServerIndices);

        foreach (int duplicateIndex in duplicateMainServerIndices.Distinct().OrderByDescending(x => x))
        {
            if (duplicateIndex < 0 || duplicateIndex >= servers.Count)
                continue;

            servers.RemoveAt(duplicateIndex);
            if (mainServerIndex > duplicateIndex) mainServerIndex--;
        }

        if (!hasMainServer)
        {
            servers.Insert(0, new ServerStorage() { ServerUri = mainServerUri, ServerName = mainServerName, UseOAuth2 = false });
        }
        else if (mainServerIndex != 0)
        {
            var mainServer = servers[mainServerIndex];
            servers.RemoveAt(mainServerIndex);
            servers.Insert(0, mainServer);
        }

        if (_configService.Current.CurrentServer < 0 || _configService.Current.CurrentServer >= servers.Count)
        {
            _configService.Current.CurrentServer = 0;
        }

        Save();
    }

    private void TryCreateCurrentNotesStorage()
    {
        if (!_notesConfig.Current.ServerNotes.ContainsKey(CurrentApiUrl))
        {
            _notesConfig.Current.ServerNotes[CurrentApiUrl] = new();
        }
    }

    private void TryCreateCurrentServerTagStorage()
    {
        if (!_serverTagConfig.Current.ServerTagStorage.ContainsKey(CurrentApiUrl))
        {
            _serverTagConfig.Current.ServerTagStorage[CurrentApiUrl] = new();
        }
    }

    public async Task<Dictionary<string, string>> GetUIDsWithDiscordToken(string serverUri, string token)
    {
        try
        {
            var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            var oauthCheckUri = SpheneAuth.GetUIDsFullPath(new Uri(baseUri));
            _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var response = await _httpClient.GetAsync(oauthCheckUri).ConfigureAwait(false);
            var responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(responseStream).ConfigureAwait(false) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting UIDs");
            return [];
        }
    }

    public async Task<Uri?> CheckDiscordOAuth(string serverUri)
    {
        try
        {
            var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            var oauthCheckUri = SpheneAuth.GetDiscordOAuthEndpointFullPath(new Uri(baseUri));
            var response = await _httpClient.GetFromJsonAsync<Uri?>(oauthCheckUri).ConfigureAwait(false);
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure checking for Discord Auth");
            return null;
        }
    }

    public async Task<string?> GetDiscordOAuthToken(Uri discordAuthUri, string serverUri, CancellationToken token)
    {
        var sessionId = BitConverter.ToString(RandomNumberGenerator.GetBytes(64)).Replace("-", "").ToLower();
        Util.OpenLink(discordAuthUri.ToString() + "?sessionId=" + sessionId);

        string? discordToken = null;
        using CancellationTokenSource timeOutCts = new();
        timeOutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeOutCts.Token, token);
        try
        {
            var baseUri = serverUri.Replace("wss://", "https://").Replace("ws://", "http://");
            var oauthCheckUri = SpheneAuth.GetDiscordOAuthTokenFullPath(new Uri(baseUri), sessionId);
            var response = await _httpClient.GetAsync(oauthCheckUri, linkedCts.Token).ConfigureAwait(false);
            discordToken = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure getting Discord Token");
            return null;
        }

        if (discordToken == null)
            return null;

        return discordToken;
    }

    public HttpTransportType GetTransport()
    {
        return CurrentServer.HttpTransportType;
    }

    public void SetTransportType(HttpTransportType httpTransportType)
    {
        CurrentServer.HttpTransportType = httpTransportType;
        Save();
    }

    private static void ConsolidateServerData(List<ServerStorage> servers, int targetServerIndex, List<int> duplicateIndices)
    {
        if (targetServerIndex < 0 || targetServerIndex >= servers.Count || duplicateIndices.Count == 0)
            return;

        var targetServer = servers[targetServerIndex];

        foreach (int duplicateIndex in duplicateIndices)
        {
            if (duplicateIndex < 0 || duplicateIndex >= servers.Count)
                continue;

            var duplicateServer = servers[duplicateIndex];

            // Merge SecretKeys - avoid duplicates by checking existing keys
            foreach (var secretKeyPair in duplicateServer.SecretKeys)
            {
                if (!targetServer.SecretKeys.ContainsKey(secretKeyPair.Key))
                {
                    targetServer.SecretKeys[secretKeyPair.Key] = secretKeyPair.Value;
                }
                else
                {
                    // If key exists, find next available key index
                    int nextKey = targetServer.SecretKeys.Keys.Count > 0 ? targetServer.SecretKeys.Keys.Max() + 1 : 0;
                    while (targetServer.SecretKeys.ContainsKey(nextKey))
                    {
                        nextKey++;
                    }
                    targetServer.SecretKeys[nextKey] = secretKeyPair.Value;
                }
            }

            // Merge Authentications - avoid duplicates by checking character name and world ID
            foreach (var auth in duplicateServer.Authentications)
            {
                bool isDuplicate = targetServer.Authentications.Any(existingAuth =>
                    string.Equals(existingAuth.CharacterName, auth.CharacterName, StringComparison.Ordinal) &&
                    existingAuth.WorldId == auth.WorldId);

                if (!isDuplicate)
                {
                    targetServer.Authentications.Add(auth);
                }
            }

            // Merge other relevant properties if they are not set in target
            if (string.IsNullOrEmpty(targetServer.OAuthToken) && !string.IsNullOrEmpty(duplicateServer.OAuthToken))
            {
                targetServer.OAuthToken = duplicateServer.OAuthToken;
            }

            // Preserve transport settings if target has default values
            if (targetServer.HttpTransportType == HttpTransportType.WebSockets && 
                duplicateServer.HttpTransportType != HttpTransportType.WebSockets)
            {
                targetServer.HttpTransportType = duplicateServer.HttpTransportType;
            }

            if (!targetServer.ForceWebSockets && duplicateServer.ForceWebSockets)
            {
                targetServer.ForceWebSockets = duplicateServer.ForceWebSockets;
            }
        }
    }
}
