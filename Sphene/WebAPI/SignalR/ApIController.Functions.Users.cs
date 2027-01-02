using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.API.Dto.Visibility;
using Sphene.API.Dto.CharaData;
using Sphene.Services.Mediator;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Sphene.WebAPI;

#pragma warning disable MA0040
public partial class ApiController
{
    public async Task PushCharacterData(API.Data.CharacterData data, List<UserData> visibleCharacters, string? acknowledgmentId = null, bool requiresAcknowledgment = true)
    {
        if (!IsConnected) return;
        try
        {
            await PushCharacterDataInternal(data, [.. visibleCharacters], acknowledgmentId, requiresAcknowledgment).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Upload operation was cancelled");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during upload of files");
        }
    }

    public async Task UserReportVisibility(UserVisibilityReportDto dto)
    {
        if (!IsConnected)
        {
            Logger.LogDebug("Suppressing visibility report for {target} - not connected", dto.Target.AliasOrUID);
            return;
        }
        try
        {
            await _spheneHub!.InvokeAsync(nameof(UserReportVisibility), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to report visibility to server for {target}", dto.Target.AliasOrUID);
        }
    }

    /// <summary>Strips a leading "@handle" prefix users may paste along.</summary>
    private static UserDto NormalizeIdentityInput(UserDto dto)
        => dto with { User = dto.User with { UID = dto.User.UID.Trim().TrimStart('@') } };

    public async Task UserAddPair(UserDto user)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserAddPair), NormalizeIdentityInput(user)).ConfigureAwait(false);
    }

    public async Task UserDelete()
    {
        CheckConnection();
        await _spheneHub!.SendAsync(nameof(UserDelete)).ConfigureAwait(false);
        await CreateConnectionsAsync().ConfigureAwait(false);
    }

    public async Task<List<OnlineUserIdentDto>> UserGetOnlinePairs(CensusDataDto? censusDataDto)
    {
        return await _spheneHub!.InvokeAsync<List<OnlineUserIdentDto>>(nameof(UserGetOnlinePairs), censusDataDto).ConfigureAwait(false);
    }

    public async Task<List<UserFullPairDto>> UserGetPairedClients()
    {
        return await _spheneHub!.InvokeAsync<List<UserFullPairDto>>(nameof(UserGetPairedClients)).ConfigureAwait(false);
    }

    public async Task<UserProfileDto> UserGetProfile(UserDto dto)
    {
        var normalized = NormalizeIdentityInput(dto);
        if (!IsConnected) return new UserProfileDto(normalized.User, Disabled: false, IsNSFW: null, ProfilePictureBase64: null, Description: null);
        return await _spheneHub!.InvokeAsync<UserProfileDto>(nameof(UserGetProfile), normalized).ConfigureAwait(false);
    }

    public async Task<UserProfileExtrasDto> UserGetProfileExtras(UserDto dto)
    {
        var normalized = NormalizeIdentityInput(dto);
        if (!IsConnected) return new UserProfileExtrasDto(normalized.User, null, null);
        return await _spheneHub!.InvokeAsync<UserProfileExtrasDto>(nameof(UserGetProfileExtras), normalized).ConfigureAwait(false);
    }

    /// <summary>Public-profile surfaces - the slim Community Hub contract, kept deliberately separate from the pair-facing profile reads.</summary>
    public async Task<List<PublicProfileSummaryDto>> UserSearchPublicProfiles(PublicProfileSearchDto dto)
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<PublicProfileSummaryDto>>(
            nameof(UserSearchPublicProfiles), dto).ConfigureAwait(false);
    }

    /// <summary>Random pick of public profiles for the unsearched People tab - slim rows, same shape as search hits.</summary>
    public async Task<List<PublicProfileSummaryDto>> UserGetPublicProfileSuggestions(int take)
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<PublicProfileSummaryDto>>(
            nameof(UserGetPublicProfileSuggestions), take).ConfigureAwait(false);
    }

    public async Task<PublicProfileDto?> UserGetPublicProfile(UserDto dto)
    {
        var normalized = NormalizeIdentityInput(dto);
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<PublicProfileDto?>(
            nameof(UserGetPublicProfile), normalized).ConfigureAwait(false);
    }

    public async Task<bool> UserSetProfileFollow(UserProfileFollowDto dto)
    {
        var normalized = new UserProfileFollowDto(
            NormalizeIdentityInput(new UserDto(dto.User)).User, dto.Follow);
        if (!IsConnected) return false;
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(UserSetProfileFollow), normalized).ConfigureAwait(false);
    }

    public async Task<SyncshellCommunityFeedPageDto> UserGetFollowingFeed(FeedPageRequestDto dto)
    {
        if (!IsConnected) return new SyncshellCommunityFeedPageDto([], null);
        return await _spheneHub!.InvokeAsync<SyncshellCommunityFeedPageDto>(
            nameof(UserGetFollowingFeed), dto).ConfigureAwait(false);
    }

    public async Task<SyncshellCommunityFeedPageDto> UserGetForYouFeed(FeedPageRequestDto dto)
    {
        if (!IsConnected) return new SyncshellCommunityFeedPageDto([], null);
        return await _spheneHub!.InvokeAsync<SyncshellCommunityFeedPageDto>(
            nameof(UserGetForYouFeed), dto).ConfigureAwait(false);
    }

    public async Task<UserProfileGalleryImageDto?> UserUpsertProfileGalleryImage(UserProfileGalleryImageUpdateDto dto)
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<UserProfileGalleryImageDto?>(nameof(UserUpsertProfileGalleryImage), dto).ConfigureAwait(false);
    }

    public async Task<bool> UserDeleteProfileGalleryImage(UserProfileItemDeleteDto dto)
    {
        if (!IsConnected) return false;
        return await _spheneHub!.InvokeAsync<bool>(nameof(UserDeleteProfileGalleryImage), dto).ConfigureAwait(false);
    }

    public async Task<UserProfileGalleryAlbumDto?> UserUpsertProfileGalleryAlbum(UserProfileGalleryAlbumUpdateDto dto)
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<UserProfileGalleryAlbumDto?>(nameof(UserUpsertProfileGalleryAlbum), dto).ConfigureAwait(false);
    }

    public async Task<bool> UserDeleteProfileGalleryAlbum(UserProfileItemDeleteDto dto)
    {
        if (!IsConnected) return false;
        return await _spheneHub!.InvokeAsync<bool>(nameof(UserDeleteProfileGalleryAlbum), dto).ConfigureAwait(false);
    }

    public async Task<UserProfileGalleryImageLikeResultDto?> UserToggleProfileGalleryImageLike(UserProfileGalleryImageLikeDto dto)
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<UserProfileGalleryImageLikeResultDto?>(nameof(UserToggleProfileGalleryImageLike), dto).ConfigureAwait(false);
    }

    /// <summary>Single profile-photo read - the viewer upgrades a feed thumbnail to the canonical full payload on demand.</summary>
    public async Task<UserProfileGalleryImageDto?> UserGetProfileGalleryImage(UserProfileGalleryImageRequestDto dto)
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<UserProfileGalleryImageDto?>(nameof(UserGetProfileGalleryImage), dto).ConfigureAwait(false);
    }

    public async Task<UserProfileBlogPostDto?> UserUpsertProfileBlogPost(UserProfileBlogPostUpdateDto dto)
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<UserProfileBlogPostDto?>(nameof(UserUpsertProfileBlogPost), dto).ConfigureAwait(false);
    }

    public async Task<bool> UserDeleteProfileBlogPost(UserProfileItemDeleteDto dto)
    {
        if (!IsConnected) return false;
        return await _spheneHub!.InvokeAsync<bool>(nameof(UserDeleteProfileBlogPost), dto).ConfigureAwait(false);
    }

    /// <summary>Fire-and-forget "seen" marker for a Chronicle the caller just opened - the server dedups per (post, viewer) and skips self-reads.</summary>
    public async Task UserMarkBlogPostViewed(long postId)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserMarkBlogPostViewed), postId)
            .ConfigureAwait(false);
    }

    /// <summary>Fire-and-forget "seen" marker for a profile photo the caller just opened - the server dedups per (image, viewer) and skips owner reads.</summary>
    public async Task UserMarkProfileGalleryImageViewed(UserProfileGalleryImageRequestDto dto)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserMarkProfileGalleryImageViewed), dto)
            .ConfigureAwait(false);
    }

    /// <summary>Fire-and-forget "seen" marker for a community photo the caller just opened - the server dedups per (image, viewer) and skips uploader reads.</summary>
    public async Task GroupMarkCommunityGalleryImageViewed(SyncshellGalleryImageRequestDto dto)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(GroupMarkCommunityGalleryImageViewed), dto)
            .ConfigureAwait(false);
    }

    // Track last push data time per session to debounce rapid successive pushes (e.g. after zoning).
    private DateTime _lastPushDataTime = DateTime.MinValue;
    private const int PushDataDebounceMs = 500; // Minimum 500ms between data pushes to prevent duplicates

    public async Task UserPushData(UserCharaDataMessageDto dto)
    {
        try
        {
            var now = DateTime.UtcNow;
            var timeSinceLastPush = (now - _lastPushDataTime).TotalMilliseconds;
            
            // Debounce rapid successive data pushes to prevent duplicates (e.g., after zoning)
            if (timeSinceLastPush < PushDataDebounceMs)
            {
                Logger.LogDebug("Debouncing data push - only {ms}ms since last push (threshold: {threshold}ms)", 
                    timeSinceLastPush, PushDataDebounceMs);
                return; // Skip this push to prevent duplicate
            }
            
            _lastPushDataTime = now;
            
            await _spheneHub!.InvokeAsync(nameof(UserPushData), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to Push character data");
        }
    }

    public async Task UserRequestCharacterDataRefresh(UserDto userDto)
    {
        if (!IsConnected) return;

        try
        {
            await _spheneHub!.InvokeAsync(nameof(UserRequestCharacterDataRefresh), userDto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to request character data refresh for {user}", userDto.User.AliasOrUID);
        }
    }

    public async Task SetBulkPermissions(BulkPermissionsDto dto)
    {
        CheckConnection();

        try
        {
            await _spheneHub!.InvokeAsync(nameof(SetBulkPermissions), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to set permissions");
        }
    }

    public async Task UserRemovePair(UserDto userDto)
    {
        if (!IsConnected) return;
        try
        {
            await _spheneHub!.SendAsync(nameof(UserRemovePair), userDto).ConfigureAwait(false);
            _pairManager.RemoveUserPair(userDto);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to remove pair {user}", userDto.User.AliasOrUID);
        }
    }

    public async Task UserBlock(UserDto user)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserBlock), user).ConfigureAwait(false);
    }

    public async Task UserUnblock(UserDto user)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserUnblock), user).ConfigureAwait(false);
    }

    public async Task<List<UserDto>> UserGetBlockedUsers()
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<UserDto>>(
            nameof(UserGetBlockedUsers)).ConfigureAwait(false);
    }

    public async Task UserSendChatMessage(UserDto recipient, string message)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserSendChatMessage), recipient,
            message).ConfigureAwait(false);
    }

    public async Task<List<ChatMessageDto>> UserGetChatHistory(UserDto other,
        int skip = 0, int take = 50)
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<ChatMessageDto>>(
            nameof(UserGetChatHistory), other, skip, take).ConfigureAwait(false);
    }

    public async Task UserMarkChatRead(UserDto other)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserMarkChatRead), other)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Acknowledges delivery of the conversation's incoming rows -
    /// the sender's client turns "sent" into "delivered" (read is a separate, later receipt).
    /// </summary>
    public async Task UserMarkChatDelivered(UserDto other)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserMarkChatDelivered), other)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Unread counts per conversation for connect-time discovery -
    /// empty when disconnected or when the server does not know the method yet.
    /// </summary>
    public async Task<List<ChatUnreadDto>> UserGetChatUnread()
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<ChatUnreadDto>>(
            nameof(UserGetChatUnread)).ConfigureAwait(false);
    }

    /// <summary>Publishes/renews this installation's chat E2EE public key.</summary>
    public async Task UserPublishChatDeviceKey(string deviceId, byte[] publicKey)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserPublishChatDeviceKey), deviceId,
            publicKey).ConfigureAwait(false);
    }

    public async Task UserRevokeChatDeviceKey(string deviceId)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserRevokeChatDeviceKey), deviceId)
            .ConfigureAwait(false);
    }

    /// <summary>Active device keys for the caller plus the given paired UIDs.</summary>
    public async Task<List<ChatDeviceKeyDto>> UserGetChatDeviceKeys(List<string> uids)
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<ChatDeviceKeyDto>>(
            nameof(UserGetChatDeviceKeys), uids).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an end-to-end sealed message - the server only ever stores/forwards the opaque cipher copies;
    /// sentAtUtc must be the exact timestamp sealed into the envelopes' metadata.
    /// </summary>
    public async Task UserSendSealedChatMessage(UserDto recipient, Guid messageId,
        List<ChatCipherCopyDto> copies, DateTime sentAtUtc)
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserSendSealedChatMessage), recipient,
            messageId, copies, sentAtUtc).ConfigureAwait(false);
    }

    /// <summary>Atomically replaces a plaintext history row with sealed copies - idempotent, returns false when the row cannot be claimed.</summary>
    public async Task<bool> UserMigrateChatMessage(Guid messageId,
        List<ChatCipherCopyDto> copies)
    {
        if (!IsConnected) return false;
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(UserMigrateChatMessage), messageId, copies).ConfigureAwait(false);
    }

    /// <summary>
    /// Compare-and-swap write of the encrypted chat key backup:
    /// applies only while expectedRevision still matches the stored revision;
    /// the result carries the new revision or the conflicting server state for a merge retry.
    /// </summary>
    public async Task<ChatKeyBackupResult> UserPutChatKeyBackup(byte[] blob,
        long expectedRevision)
    {
        if (!IsConnected) return new ChatKeyBackupResult(false, -1, null);
        return await _spheneHub!.InvokeAsync<ChatKeyBackupResult>(
            nameof(UserPutChatKeyBackup), blob, expectedRevision)
            .ConfigureAwait(false);
    }

    /// <summary>The own encrypted chat key backup plus server revision; null when none exists.</summary>
    public async Task<ChatKeyBackupDto?> UserGetChatKeyBackup()
    {
        if (!IsConnected) return null;
        return await _spheneHub!.InvokeAsync<ChatKeyBackupDto?>(
            nameof(UserGetChatKeyBackup)).ConfigureAwait(false);
    }

    /// <summary>Newest-first durable notifications for the signed-in user.</summary>
    public async Task<List<UserNotificationDto>> UserGetNotifications(int take = 50)
    {
        if (!IsConnected) return [];
        return await _spheneHub!.InvokeAsync<List<UserNotificationDto>>(
            nameof(UserGetNotifications), take).ConfigureAwait(false);
    }

    /// <summary>Marks server-side notifications read · fire and forget.</summary>
    public async Task UserMarkNotificationsRead(List<long> ids)
    {
        if (!IsConnected || ids.Count == 0) return;
        await _spheneHub!.SendAsync(nameof(UserMarkNotificationsRead), ids)
            .ConfigureAwait(false);
    }

    /// <summary>Clears the server-side notification inbox.</summary>
    public async Task UserClearNotifications()
    {
        if (!IsConnected) return;
        await _spheneHub!.SendAsync(nameof(UserClearNotifications))
            .ConfigureAwait(false);
    }

    public async Task UserSetPairPermissions(UserPermissionsDto userPermissions)
    {
        await SetBulkPermissions(new(new(StringComparer.Ordinal)
        {
                { userPermissions.User.UID, userPermissions.Permissions }
            }, new(StringComparer.Ordinal))).ConfigureAwait(false);
    }

    public async Task UserSetProfile(UserProfileDto userDescription)
    {
        if (!IsConnected && ServerState != SignalR.Utils.ServerState.AwaitingIdentitySetup) return;
        await _spheneHub!.InvokeAsync(nameof(UserSetProfile), userDescription).ConfigureAwait(false);
    }

    public async Task<AliasAvailabilityResult> UserCheckAliasAvailability(string alias)
    {
        if (!IsConnected && ServerState != SignalR.Utils.ServerState.AwaitingIdentitySetup) return AliasAvailabilityResult.Invalid;
        try
        {
            return await _spheneHub!.InvokeAsync<AliasAvailabilityResult>(nameof(UserCheckAliasAvailability), alias).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to check alias availability for {alias}", alias);
            return AliasAvailabilityResult.Invalid;
        }
    }

    public async Task<SetAliasResult> UserSetAlias(string alias)
    {
        if ((!IsConnected && ServerState != SignalR.Utils.ServerState.AwaitingIdentitySetup) || _connectionDto == null) return SetAliasResult.Invalid;
        try
        {
            var result = await _spheneHub!.InvokeAsync<SetAliasResult>(nameof(UserSetAlias), alias).ConfigureAwait(false);
            if (result == SetAliasResult.Success)
            {
                _connectionDto = _connectionDto with
                {
                    User = _connectionDto.User with { Alias = alias.Trim() },
                    RequiresAliasSetup = false,
                };
            }
            return result;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to set alias {alias}", alias);
            return SetAliasResult.Invalid;
        }
    }

    public async Task<SetAliasResult> UserRenameAlias(string newAlias)
    {
        if (!IsConnected || _connectionDto == null) return SetAliasResult.Invalid;
        try
        {
            var result = await _spheneHub!.InvokeAsync<SetAliasResult>(nameof(UserRenameAlias), newAlias).ConfigureAwait(false);
            if (result == SetAliasResult.Success)
            {
                _connectionDto = _connectionDto with
                {
                    User = _connectionDto.User with { Alias = newAlias.Trim() },
                    AliasChangeAvailableAt = DateTime.UtcNow.AddDays(Constants.AliasRenameCooldownDays),
                };
            }
            return result;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to rename alias to {alias}", newAlias);
            return SetAliasResult.Invalid;
        }
    }

    public async Task UserSetDisplayName(string? displayName)
    {
        if ((!IsConnected && ServerState != SignalR.Utils.ServerState.AwaitingIdentitySetup) || _connectionDto == null) return;
        try
        {
            await _spheneHub!.InvokeAsync(nameof(UserSetDisplayName), displayName).ConfigureAwait(false);
            var normalized = DisplayNameNormalizer.Normalize(displayName);
            _connectionDto = _connectionDto with { User = _connectionDto.User with { DisplayName = normalized } };
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to set display name");
        }
    }

    /// <summary>Continues the deferred connect flow after the user completed mandatory identity setup.</summary>
    public async Task CompleteIdentitySetupAsync()
    {
        if (_connectionDto == null || (!IsConnected && ServerState != SignalR.Utils.ServerState.AwaitingIdentitySetup)) return;
        if (ServerState == SignalR.Utils.ServerState.AwaitingIdentitySetup)
        {
            ServerState = SignalR.Utils.ServerState.Connected;
        }
        await RefreshPairStateAfterReconnectAsync(forceCharacterDataReload: true).ConfigureAwait(false);
    }

    public async Task UserUpdateDefaultPermissions(DefaultPermissionsDto defaultPermissionsDto)
    {
        CheckConnection();
        await _spheneHub!.InvokeAsync(nameof(UserUpdateDefaultPermissions), defaultPermissionsDto).ConfigureAwait(false);
    }

    public async Task UserUpdateAckYou(bool ackYou)
    {
        CheckConnection();
        await _spheneHub!.InvokeAsync(nameof(UserUpdateAckYou), ackYou).ConfigureAwait(false);
    }

    public async Task UserUpdatePenumbraReceivePreference(bool allowMods)
    {
        CheckConnection();
        await _spheneHub!.InvokeAsync(nameof(UserUpdatePenumbraReceivePreference), allowMods).ConfigureAwait(false);
    }

    public async Task UserUpdateSupporterStyle(SupporterStyleDto? style)
    {
        if (!IsConnected) return;

        try
        {
            await _spheneHub!.InvokeAsync(nameof(UserUpdateSupporterStyle), style).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to update supporter style");
        }
    }

    public async Task<List<SupporterIconInfoDto>> SupporterGetIcons()
    {
        if (!IsConnected) return [];

        try
        {
            return await _spheneHub!.InvokeAsync<List<SupporterIconInfoDto>>(nameof(SupporterGetIcons)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to retrieve supporter icon catalog");
            return [];
        }
    }

    public async Task<byte[]?> SupporterGetIconFile(string iconId)
    {
        if (!IsConnected) return null;

        try
        {
            return await _spheneHub!.InvokeAsync<byte[]?>(nameof(SupporterGetIconFile), iconId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to download supporter icon {iconId}", iconId);
            return null;
        }
    }

    public async Task UserUpdateGposeState(bool isInGpose)
    {
        if (!IsConnected) return;

        try
        {
            await _spheneHub!.InvokeAsync(nameof(UserUpdateGposeState), isInGpose).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to update GPose state to {isInGpose}", isInGpose);
        }
    }


    public Task UserSendCharacterDataAcknowledgment(CharacterDataAcknowledgmentDto acknowledgmentDto)
    {
        return UserSendCharacterDataAcknowledgmentV2(new CharacterDataAcknowledgmentEventDto(acknowledgmentDto));
    }

    public async Task UserSendCharacterDataAcknowledgmentV2(CharacterDataAcknowledgmentEventDto acknowledgmentEventDto)
    {
        var acknowledgmentDto = acknowledgmentEventDto.Acknowledgment;
        Logger.LogDebug("UserSendCharacterDataAcknowledgment called - Hash: {hash}, User: {user}, Success: {success}, Connected: {connected}", 
            acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)], acknowledgmentDto.User.AliasOrUID, acknowledgmentDto.Success, IsConnected);
        
        if (!IsConnected)
        {
            Logger.LogWarning("Cannot send acknowledgment - not connected to server. Hash: {hash}",
                acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)]);
            throw new InvalidOperationException("Cannot send acknowledgment while disconnected from the server");
        }
        
        await _spheneHub!.SendAsync(nameof(UserSendCharacterDataAcknowledgmentV2), acknowledgmentEventDto).ConfigureAwait(false);
        Logger.LogDebug("Successfully sent acknowledgment to server - Hash: {hash}",
            acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)]);
    }

    public async Task<List<UserHousingPropertyDto>> UserGetHousingProperties()
    {
        if (!IsConnected) return new List<UserHousingPropertyDto>();
        
        try
        {
            return await _spheneHub!.InvokeAsync<List<UserHousingPropertyDto>>(nameof(UserGetHousingProperties)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to get housing properties from server");
            return new List<UserHousingPropertyDto>();
        }
    }

    public async Task<UserHousingPropertyDto?> UserSetHousingProperty(UserHousingPropertyUpdateDto dto)
    {
        if (!IsConnected)
        {
            Logger.LogWarning("UserSetHousingProperty: not connected to server");
            return null;
        }

        try
        {
            return await _spheneHub!.InvokeAsync<UserHousingPropertyDto?>(nameof(UserSetHousingProperty), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to set housing property: {location}", dto.Location);
            return null;
        }
    }

    public async Task<bool> UserDeleteHousingProperty(LocationInfo location)
    {
        if (!IsConnected) return false;
        
        try
        {
            return await _spheneHub!.InvokeAsync<bool>(nameof(UserDeleteHousingProperty), location).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to delete housing property: {location}", location);
            return false;
        }
    }

    private async Task PushCharacterDataInternal(API.Data.CharacterData character, List<UserData> visibleCharacters, string? acknowledgmentId = null, bool requiresAcknowledgment = true)
    {
        Logger.LogDebug("Pushing character data for {hash} to {charas} with acknowledgment ID {ackId}", character.DataHash.Value, string.Join(", ", visibleCharacters.Select(c => c.AliasOrUID)), acknowledgmentId);
        StringBuilder sb = new();
        foreach (var kvp in character.FileReplacements.ToList())
        {
            sb.AppendLine($"FileReplacements for {kvp.Key}: {kvp.Value.Count}");
        }
        foreach (var item in character.GlamourerData)
        {
            sb.AppendLine($"GlamourerData for {item.Key}: {!string.IsNullOrEmpty(item.Value)}");
        }
        Logger.LogDebug("Chara data contained: {nl} {data}", Environment.NewLine, sb.ToString());

        CensusDataDto? censusDto = null;
        if (_serverManager.SendCensusData && _lastCensus != null)
        {
            var world = await _dalamudUtil.GetWorldIdAsync().ConfigureAwait(false);
            censusDto = new((ushort)world, _lastCensus.RaceId, _lastCensus.TribeId, _lastCensus.Gender);
            Logger.LogDebug("Attaching Census Data: {data}", censusDto);
        }

        await UserPushData(new(visibleCharacters, character, censusDto, requiresAcknowledgment)).ConfigureAwait(false);
    }

    public async Task UserAckFileTransfer(FileTransferAckMessage msg)
    {
        if (string.IsNullOrWhiteSpace(msg.Hash) || string.IsNullOrWhiteSpace(msg.SenderUID))
        {
            return;
        }

        if (!IsConnected || _spheneHub == null)
        {
            EnqueueFileTransferAck(msg);
            return;
        }

        if (!await TrySendFileTransferAckAsync(msg).ConfigureAwait(false))
        {
            EnqueueFileTransferAck(msg);
        }
    }
}
#pragma warning restore MA0040
