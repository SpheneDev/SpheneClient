using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto;
using Sphene.API.Dto.Announcement;
using Sphene.API.Dto.Support;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.API.Dto.Files;
using Sphene.SpheneConfiguration.Models;
using Sphene.Services.Mediator;
using Sphene.Services.Events;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using static FFXIVClientStructs.FFXIV.Client.Game.UI.MapMarkerData.Delegates;

namespace Sphene.WebAPI;

public partial class ApiController
{
    public Task Client_DownloadReady(Guid requestId)
    {
        Logger.LogDebug("Server sent {requestId} ready", requestId);
        Mediator.Publish(new DownloadReadyMessage(requestId));
        return Task.CompletedTask;
    }

    public Task Client_GroupChangePermissions(GroupPermissionDto groupPermission)
    {
        Logger.LogTrace("Client_GroupChangePermissions: {perm}", groupPermission);
        ExecuteSafely(() => _pairManager.SetGroupPermissions(groupPermission));
        return Task.CompletedTask;
    }

    public Task Client_GroupChangeUserPairPermissions(GroupPairUserPermissionDto dto)
    {
        Logger.LogDebug("Client_GroupChangeUserPairPermissions: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateGroupPairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_GroupDelete(GroupDto groupDto)
    {
        Logger.LogTrace("Client_GroupDelete: {dto}", groupDto);
        ExecuteSafely(() => _pairManager.RemoveGroup(groupDto.Group));
        return Task.CompletedTask;
    }

    public Task Client_GroupPairChangeUserInfo(GroupPairUserInfoDto userInfo)
    {
        Logger.LogTrace("Client_GroupPairChangeUserInfo: {dto}", userInfo);
        ExecuteSafely(() =>
        {
            if (string.Equals(userInfo.UID, UID, StringComparison.Ordinal)) _pairManager.SetGroupStatusInfo(userInfo);
            else _pairManager.SetGroupPairStatusInfo(userInfo);
        });
        return Task.CompletedTask;
    }

    public Task Client_GroupPairJoined(GroupPairFullInfoDto groupPairInfoDto)
    {
        Logger.LogTrace("Client_GroupPairJoined: {dto}", groupPairInfoDto);
        ExecuteSafely(() => _pairManager.AddGroupPair(groupPairInfoDto));
        return Task.CompletedTask;
    }

    public Task Client_GroupPairLeft(GroupPairDto groupPairDto)
    {
        Logger.LogTrace("Client_GroupPairLeft: {dto}", groupPairDto);
        ExecuteSafely(() => _pairManager.RemoveGroupPair(groupPairDto));
        return Task.CompletedTask;
    }

    public Task Client_GroupSendFullInfo(GroupFullInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendFullInfo: {dto}", groupInfo);
        ExecuteSafely(() => _pairManager.AddGroup(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_GroupSendInfo(GroupInfoDto groupInfo)
    {
        Logger.LogTrace("Client_GroupSendInfo: {dto}", groupInfo);
        ExecuteSafely(() => _pairManager.SetGroupInfo(groupInfo));
        return Task.CompletedTask;
    }

    public Task Client_ReceiveServerMessage(MessageSeverity messageSeverity, string message)
    {
        switch (messageSeverity)
        {
            case MessageSeverity.Error:
                Mediator.Publish(new NotificationMessage("Warning from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Error, TimeSpan.FromSeconds(7.5)));
                break;

            case MessageSeverity.Warning:
                Mediator.Publish(new NotificationMessage("Warning from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Warning, TimeSpan.FromSeconds(7.5)));
                break;

            case MessageSeverity.Information:
                if (ShouldSuppressInfoServerMessage())
                {
                    Logger.LogDebug("Suppressing info server message during transient disconnect grace: {message}", message);
                    break;
                }
                Mediator.Publish(new NotificationMessage("Info from " + _serverManager.CurrentServer!.ServerName, message, NotificationType.Info, TimeSpan.FromSeconds(5)));
                break;
        }

        return Task.CompletedTask;
    }

    public Task Client_UpdateSystemInfo(SystemInfoDto systemInfo)
    {
        SystemInfoDto = systemInfo;
        return Task.CompletedTask;
    }

    public Task Client_UpdateUserIndividualPairStatusDto(UserIndividualPairStatusDto dto)
    {
        Logger.LogDebug("Client_UpdateUserIndividualPairStatusDto: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateIndividualPairStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserAddClientPair(UserPairDto dto)
    {
        Logger.LogDebug("Client_UserAddClientPair: {dto}", dto);
        ExecuteSafely(() => _pairManager.AddUserPair(dto, addToLastAddedUser: true));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveCharacterData(OnlineUserCharaDataDto dataDto)
    {
        Logger.LogTrace("Client_UserReceiveCharacterData: {user}", dataDto.User);
        ExecuteSafely(() => _pairManager.ReceiveCharaData(dataDto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveBypassEmote(BypassEmoteUpdateDto dto)
    {
        ExecuteSafely(() => _pairManager.ReceiveBypassEmote(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveEmoteState(EmoteStateUpdateDto dto)
    {
        ExecuteSafely(() => _pairManager.ReceiveEmoteState(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveCharacterDataAcknowledgment(CharacterDataAcknowledgmentDto acknowledgmentDto)
    {
        var processed = false;
        ExecuteSafely(() => 
        {
            _pairManager.ReceiveCharacterDataAcknowledgment(acknowledgmentDto);
            processed = true;
        });
        
        if (processed)
        {
            Logger.LogDebug("Successfully processed acknowledgment callback for Hash: {hash}", 
                acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)]);
        }
        else
        {
            Logger.LogWarning("Failed to process acknowledgment callback for Hash: {hash}", 
                acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)]);
        }
        
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveCharacterDataAcknowledgmentV2(CharacterDataAcknowledgmentEventDto acknowledgmentEventDto)
    {
        return Client_UserReceiveCharacterDataAcknowledgment(acknowledgmentEventDto.Acknowledgment);
    }

    public Task Client_UserReceiveUploadStatus(UserUploadStatusDto dto)
    {
        Logger.LogTrace("Client_UserReceiveUploadStatus: {dto}", dto);
        ExecuteSafely(() => _pairManager.ReceiveUploadStatus(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserRemoveClientPair(UserDto dto)
    {
        Logger.LogDebug("Client_UserRemoveClientPair: {dto}", dto);
        ExecuteSafely(() => _pairManager.RemoveUserPair(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserSendOffline(UserDto dto)
    {
        Logger.LogDebug("Client_UserSendOffline: {dto}", dto);
        ExecuteSafely(() => _pairManager.MarkPairOffline(dto.User));
        return Task.CompletedTask;
    }

    public Task Client_UserSendOnline(OnlineUserIdentDto dto)
    {
        Logger.LogDebug("Client_UserSendOnline: {dto}", dto);
        ExecuteSafely(() => _pairManager.MarkPairOnline(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateDefaultPermissions(DefaultPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateDefaultPermissions: {dto}", dto);
        _connectionDto!.DefaultPreferredPermissions = dto;
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveChatMessage(ChatMessageDto message)
    {
        Logger.LogDebug("Client_UserReceiveChatMessage: {dto}", message);
        ExecuteSafely(() => Mediator.Publish(new ChatMessageReceivedMessage(message)));
        return Task.CompletedTask;
    }

    public Task Client_UserChatDelivered(UserDto reader)
    {
        Logger.LogDebug("Client_UserChatDelivered: {dto}", reader);
        ExecuteSafely(() => Mediator.Publish(new ChatPeerDeliveredMessage(reader.User)));
        return Task.CompletedTask;
    }

    public Task Client_UserChatRead(UserDto reader)
    {
        Logger.LogDebug("Client_UserChatRead: {dto}", reader);
        ExecuteSafely(() => Mediator.Publish(new ChatPeerReadMessage(reader.User)));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateOtherPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateOtherPairPermissions: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdatePairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateProfile(UserDto dto)
    {
        Logger.LogDebug("Client_UserUpdateProfile: {dto}", dto);
        ExecuteSafely(() => Mediator.Publish(new ClearProfileDataMessage(dto.User)));
        return Task.CompletedTask;
    }

    public Task Client_UserIdentityUpdated(UserDto dto)
    {
        Logger.LogDebug("Client_UserIdentityUpdated: {dto}", dto);
        ExecuteSafely(() =>
        {
            _pairManager.UpdatePairIdentity(dto.User);
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserUpdateSelfPairPermissions: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateSelfPairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserAckYouUpdate(UserPermissionsDto dto)
    {
        Logger.LogDebug("Client_UserAckYouUpdate: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateSelfPairPermissions(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserPenumbraReceivePreferenceUpdate(UserPenumbraReceivePreferenceDto dto)
    {
        Logger.LogDebug("Client_UserPenumbraReceivePreferenceUpdate: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdatePenumbraReceivePreference(dto));
        return Task.CompletedTask;
    }

    public void OnUserPenumbraReceivePreferenceUpdate(Action<UserPenumbraReceivePreferenceDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserPenumbraReceivePreferenceUpdate), act);
    }

    public Task Client_UserSupporterStyleUpdate(UserSupporterStyleDto dto)
    {
        Logger.LogDebug("Client_UserSupporterStyleUpdate: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateSupporterStyle(dto));
        return Task.CompletedTask;
    }

    public void OnUserSupporterStyleUpdate(Action<UserSupporterStyleDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserSupporterStyleUpdate), act);
    }

    public Task Client_UserMutualVisibilityUpdate(Sphene.API.Dto.Visibility.MutualVisibilityDto dto)
    {
        Logger.LogDebug("Client_UserMutualVisibilityUpdate: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateMutualVisibility(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserGposeStateUpdate(UserGposeStateDto dto)
    {
        Logger.LogDebug("Client_UserGposeStateUpdate: {dto}", dto);
        ExecuteSafely(() => _pairManager.UpdateGposeState(dto));
        return Task.CompletedTask;
    }

    public Task Client_UserReceiveFileNotification(FileTransferNotificationDto notification)
    {
        ExecuteSafely(() =>
        {
            Mediator.Publish(new FileTransferNotificationMessage(notification));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserCharacterDataRefreshRequested(UserData requester)
    {
        ExecuteSafely(() => Mediator.Publish(new CharacterDataRefreshRequestedMessage(requester)));
        return Task.CompletedTask;
    }

    // Client_UserAckOtherUpdate method removed - AckOther is controlled by other player's AckYou

    public Task Client_GposeLobbyJoin(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyJoin: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GposeLobbyUserJoin(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyLeave(UserData userData)
    {
        Logger.LogDebug("Client_GposeLobbyLeave: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyUserLeave(userData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushCharacterData(CharaDataDownloadDto charaDownloadDto)
    {
        Logger.LogDebug("Client_GposeLobbyPushCharacterData: {dto}", charaDownloadDto.Uploader);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveCharaData(charaDownloadDto)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushPoseData(UserData userData, PoseData poseData)
    {
        Logger.LogDebug("Client_GposeLobbyPushPoseData: {dto}", userData);
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceivePoseData(userData, poseData)));
        return Task.CompletedTask;
    }

    public Task Client_GposeLobbyPushWorldData(UserData userData, WorldData worldData)
    {
        ExecuteSafely(() => Mediator.Publish(new GPoseLobbyReceiveWorldData(userData, worldData)));
        return Task.CompletedTask;
    }

    public void OnDownloadReady(Action<Guid> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_DownloadReady), act);
    }

    public void OnGroupChangePermissions(Action<GroupPermissionDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupChangePermissions), act);
    }

    public void OnGroupChangeUserPairPermissions(Action<GroupPairUserPermissionDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupChangeUserPairPermissions), act);
    }

    public void OnGroupDelete(Action<GroupDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupDelete), act);
    }

    public void OnGroupPairChangeUserInfo(Action<GroupPairUserInfoDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupPairChangeUserInfo), act);
    }

    public void OnGroupPairJoined(Action<GroupPairFullInfoDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupPairJoined), act);
    }

    public void OnGroupPairLeft(Action<GroupPairDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupPairLeft), act);
    }

    public void OnGroupSendFullInfo(Action<GroupFullInfoDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupSendFullInfo), act);
    }

    public void OnGroupSendInfo(Action<GroupInfoDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GroupSendInfo), act);
    }

    public void OnReceiveServerMessage(Action<MessageSeverity, string> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_ReceiveServerMessage), act);
    }

    public void OnUpdateSystemInfo(Action<SystemInfoDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UpdateSystemInfo), act);
    }

    public void OnUpdateUserIndividualPairStatusDto(Action<UserIndividualPairStatusDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UpdateUserIndividualPairStatusDto), act);
    }

    public void OnUserAddClientPair(Action<UserPairDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserAddClientPair), act);
    }

    public void OnUserDefaultPermissionUpdate(Action<DefaultPermissionsDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserUpdateDefaultPermissions), act);
    }

    public void OnUserReceiveCharacterData(Action<OnlineUserCharaDataDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveCharacterData), act);
    }

    public void OnUserReceiveBypassEmote(Action<BypassEmoteUpdateDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveBypassEmote), act);
    }

    public void OnUserReceiveEmoteState(Action<EmoteStateUpdateDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveEmoteState), act);
    }

    public void OnUserReceiveCharacterDataAcknowledgment(Action<CharacterDataAcknowledgmentDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveCharacterDataAcknowledgment), act);
    }

    public void OnUserReceiveCharacterDataAcknowledgmentV2(Action<CharacterDataAcknowledgmentEventDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveCharacterDataAcknowledgmentV2), act);
    }

    public void OnUserReceiveUploadStatus(Action<UserUploadStatusDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveUploadStatus), act);
    }

    public void OnUserRemoveClientPair(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserRemoveClientPair), act);
    }

    public void OnUserSendOffline(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserSendOffline), act);
    }

    public void OnUserReceiveChatMessage(Action<ChatMessageDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveChatMessage), act);
    }

    public void OnUserChatDelivered(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserChatDelivered), act);
    }

    public void OnUserChatRead(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserChatRead), act);
    }

    public void OnUserSendOnline(Action<OnlineUserIdentDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserSendOnline), act);
    }

    public void OnUserUpdateOtherPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserUpdateOtherPairPermissions), act);
    }

    public void OnUserUpdateProfile(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserUpdateProfile), act);
    }

    public void OnUserIdentityUpdated(Action<UserDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserIdentityUpdated), act);
    }

    public void OnUserUpdateSelfPairPermissions(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserUpdateSelfPairPermissions), act);
    }

    public void OnUserAckYouUpdate(Action<UserPermissionsDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserAckYouUpdate), act);
    }

    public void OnUserMutualVisibilityUpdate(Action<Sphene.API.Dto.Visibility.MutualVisibilityDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserMutualVisibilityUpdate), act);
    }

    public void OnUserGposeStateUpdate(Action<UserGposeStateDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserGposeStateUpdate), act);
    }

    public void OnUserReceiveFileNotification(Action<FileTransferNotificationDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReceiveFileNotification), act);
    }

    public void OnUserCharacterDataRefreshRequested(Action<UserData> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserCharacterDataRefreshRequested), act);
    }

    public void OnUserUpdateSupporterStatus(Action<bool> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserUpdateSupporterStatus), act);
    }

    // OnUserAckOtherUpdate method removed - AckOther is controlled by other player's AckYou

    public void OnGposeLobbyJoin(Action<UserData> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GposeLobbyJoin), act);
    }

    public void OnGposeLobbyLeave(Action<UserData> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GposeLobbyLeave), act);
    }

    public void OnGposeLobbyPushCharacterData(Action<CharaDataDownloadDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GposeLobbyPushCharacterData), act);
    }

    public void OnGposeLobbyPushPoseData(Action<UserData, PoseData> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GposeLobbyPushPoseData), act);
    }

    public void OnGposeLobbyPushWorldData(Action<UserData, WorldData> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_GposeLobbyPushWorldData), act);
    }

    public Task Client_AreaBoundJoinRequest(AreaBoundJoinRequestDto dto)
    {
        ExecuteSafely(() =>
        {
            Logger.LogDebug("Received area-bound join request for group: {GroupId} from user: {UserId}", dto.GID, dto.UID);
            Mediator.Publish(new AreaBoundJoinRequestMessage(dto));
        });
        return Task.CompletedTask;
    }

    public Task Client_AreaBoundJoinResponse(AreaBoundJoinResponseDto dto)
    {
        ExecuteSafely(() =>
        {
            Logger.LogDebug("Received area-bound join response for group: {GroupId}, Accepted: {Accepted}", dto.GID, dto.Accepted);
            Mediator.Publish(new AreaBoundJoinResponseMessage(dto));
        });
        return Task.CompletedTask;
    }

    public Task Client_UserUpdateSupporterStatus(bool isSupporter)
    {
        Logger.LogInformation("Supporter status updated: {isSupporter}", isSupporter);
        ExecuteSafely(() =>
        {
            if (_connectionDto != null)
            {
                _connectionDto = _connectionDto with { IsSupporter = isSupporter };
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>A non-draft announcement went live · toast + cache refresh.</summary>
    public Task Client_AnnouncementPublished(AnnouncementDto dto)
    {
        Logger.LogDebug("Announcement published: {title}", dto.Title);
        ExecuteSafely(() => Mediator.Publish(new AnnouncementPublishedMessage(dto)));
        return Task.CompletedTask;
    }

    /// <summary>An announcement was edited or deleted · caches invalidate.</summary>
    public Task Client_AnnouncementsChanged()
    {
        Logger.LogDebug("Announcements changed");
        ExecuteSafely(() => Mediator.Publish(new AnnouncementsChangedMessage()));
        return Task.CompletedTask;
    }

    public void OnAnnouncementPublished(Action<AnnouncementDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AnnouncementPublished), act);
    }

    public void OnAnnouncementsChanged(Action act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AnnouncementsChanged), act);
    }


    /// <summary>Admin-only queue notice · metadata only, never payload or reporter identity.</summary>
    public Task Client_AdminSupportReportCreated(SupportReportSummaryDto dto)
    {
        Logger.LogDebug("Support report created: {reference}", dto.ReferenceCode);
        ExecuteSafely(() => Mediator.Publish(new AdminSupportReportCreatedMessage(dto)));
        return Task.CompletedTask;
    }

    public void OnAdminSupportReportCreated(Action<SupportReportSummaryDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AdminSupportReportCreated), act);
    }

    /// <summary>Admin-only deletion notice · metadata only, never payload or reporter identity.</summary>
    public Task Client_AdminSupportReportDeleted(SupportReportDeletedDto dto)
    {
        Logger.LogDebug("Support report deleted: {reference}", dto.ReferenceCode);
        ExecuteSafely(() => Mediator.Publish(new AdminSupportReportDeletedMessage(dto)));
        return Task.CompletedTask;
    }

    public void OnAdminSupportReportDeleted(Action<SupportReportDeletedDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AdminSupportReportDeleted), act);
    }

    /// <summary>Admin-only content-report notice - queue row metadata incl. the
    /// evidence flag; the image bytes themselves are fetched on demand.</summary>
    public Task Client_AdminContentReportCreated(CommunityReportDto dto)
    {
        Logger.LogDebug("Content report created: {id} ({kind})", dto.Id, dto.TargetKind);
        ExecuteSafely(() => Mediator.Publish(new AdminContentReportCreatedMessage(dto)));
        return Task.CompletedTask;
    }

    public void OnAdminContentReportCreated(Action<CommunityReportDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AdminContentReportCreated), act);
    }

    /// <summary>Staff activity on one of the caller's own reports - thread reply
    /// or a state change through staff action.</summary>
    public Task Client_ReportMessageAdded(ReportThreadMessageDto message)
    {
        ExecuteSafely(() => Mediator.Publish(new ReportMessageAddedMessage(message)));
        return Task.CompletedTask;
    }

    public void OnReportMessageAdded(Action<ReportThreadMessageDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_ReportMessageAdded), act);
    }

    /// <summary>Admin-only - a reporter posted on a report thread.</summary>
    public Task Client_AdminReportMessageAdded(ReportThreadMessageDto message)
    {
        ExecuteSafely(() => Mediator.Publish(new AdminReportMessageAddedMessage(message)));
        return Task.CompletedTask;
    }

    public void OnAdminReportMessageAdded(Action<ReportThreadMessageDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_AdminReportMessageAdded), act);
    }

    /// <summary>A reaction changed on profile-owned content · surfaces patch
    /// counts in place - nothing invalidates, nothing reloads.</summary>
    public Task Client_UserReactionChanged(UserReactionChangedDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new UserReactionChangedMessage(dto)));
        return Task.CompletedTask;
    }

    public void OnUserReactionChanged(Action<UserReactionChangedDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserReactionChanged), act);
    }

    /// <summary>A syncshell's community content changed · the hub invalidates that shell's cache.</summary>
    public Task Client_CommunityChanged(CommunityChangedDto dto)
    {
        ExecuteSafely(() =>
        {
            if (dto.Section == SyncshellCommunitySection.Staff && dto.StaffState != null)
            {
                _pairManager.SetGroupStaffState(dto.Group, dto.StaffState);
            }
            Mediator.Publish(new CommunityChangedMessage(dto));
        });
        return Task.CompletedTask;
    }

    public void OnCommunityChanged(Action<CommunityChangedDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_CommunityChanged), act);
    }

    /// <summary>A durable user notification arrived · feed the inbox.</summary>
    public Task Client_UserNotification(UserNotificationDto dto)
    {
        ExecuteSafely(() => Mediator.Publish(new UserNotificationReceivedMessage(dto)));
        return Task.CompletedTask;
    }

    public void OnUserNotification(Action<UserNotificationDto> act)
    {
        if (_initialized) return;
        _spheneHub!.On(nameof(Client_UserNotification), act);
    }

    private void ExecuteSafely(Action act)
    {
        try
        {
            act();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex, "Error on executing safely");
        }
    }
}
