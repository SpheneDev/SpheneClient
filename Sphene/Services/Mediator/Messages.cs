using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures.TextureWraps;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.SpheneConfiguration.Models;
using Sphene.PlayerData.Handlers;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Events;
using Sphene.Services;
using Sphene.WebAPI.Files.Models;
using Sphene.API.Dto.Files;
using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Sphene.Services.Mediator;

#pragma warning disable MA0048 // File name must match type name
#pragma warning disable S2094
public record SwitchToIntroUiMessage : MessageBase;
public record SwitchToIdentitySetupUiMessage : MessageBase;
public record SwitchToMainUiMessage : MessageBase;
public record DalamudLoginMessage : MessageBase;
public record DalamudLogoutMessage : MessageBase;
public record PriorityFrameworkUpdateMessage : SameThreadMessage;
public record FrameworkUpdateMessage : SameThreadMessage;
public record ClassJobChangedMessage(GameObjectHandler GameObjectHandler) : MessageBase;
public record DelayedFrameworkUpdateMessage : SameThreadMessage;
public record ZoneSwitchStartMessage : MessageBase;
public record ZoneSwitchEndMessage : MessageBase;
public record DutyStartMessage : MessageBase;
public record DutyEndMessage : MessageBase;
public record CutsceneStartMessage : MessageBase;
public record GposeStartMessage : SameThreadMessage;
public record GposeEndMessage : MessageBase;
public record CutsceneEndMessage : MessageBase;
public record CutsceneFrameworkUpdateMessage : SameThreadMessage;
public record ConnectedMessage(ConnectionDto Connection, bool ForceCharacterDataReload = false) : MessageBase;
public record DisconnectedMessage : SameThreadMessage;
/// <summary>Why the <see cref="SessionContentWipedMessage"/> boundary fired.</summary>
public enum SessionWipeReason { Disconnect, AccountSwitch, ServerSwitch, Shutdown }
/// <summary>
/// Published by SessionContentGate whenever a session boundary (disconnect or connect under a
/// different server/account identity) invalidates all session-scoped community state. Any service,
/// store or window that holds server-sourced community content must either subscribe this or call
/// SessionContentGate.RegisterWipe - see AGENTS.md "Session content gate".
/// </summary>
public record SessionContentWipedMessage(SessionWipeReason Reason, int Generation) : SameThreadMessage;
public record PenumbraModSettingChangedMessage : MessageBase;
public record PenumbraInitializedMessage : MessageBase;
public record PenumbraDisposedMessage : MessageBase;
public record PenumbraRedrawMessage(IntPtr Address, int ObjTblIdx, bool WasRequested) : SameThreadMessage;
public record GlamourerChangedMessage(IntPtr Address) : MessageBase;
public record HeelsOffsetMessage : MessageBase;
public record PenumbraResourceLoadMessage(IntPtr GameObject, string GamePath, string FilePath) : SameThreadMessage;
public record CustomizePlusMessage(nint? Address) : MessageBase;
public record HonorificMessage(string NewHonorificTitle) : MessageBase;
public record MoodlesMessage(IntPtr Address, string? MoodlesData = null) : MessageBase;
public record PetNamesReadyMessage : MessageBase;
public record PetNamesMessage(string PetNicknamesData) : MessageBase;
public record HonorificReadyMessage : MessageBase;
public record BypassEmoteReadyMessage : MessageBase;
public record LifestreamTravelStateChangedMessage(LifestreamTravelStatus Status) : MessageBase;
public record BypassEmoteMessage(string BypassEmoteData) : MessageBase;

/// <summary>
/// BypassEmote's live mode diverged from the configured preference - carries the observed upstream mode;
/// the prompt explains tradeoffs once per session.
/// </summary>
public record BypassEmoteModePromptMessage(int ActualMode) : MessageBase;
public record PairCharacterDataAppliedMessage(nint CharacterAddress, string? Uid = null, bool IsDataChange = true, bool IsModDataChange = false, string? ChangeSummary = null, bool LazyPlaybackContentChanged = false, bool PlayerObjectRedrawn = false) : MessageBase;
public record BypassEmoteUpdateMessage(string BypassEmoteData, string DataHash) : MessageBase;
public record PairEmoteStateReceivedMessage(Sphene.API.Data.UserData Sender, Sphene.API.Dto.User.EmoteStateUpdateDto State) : MessageBase;
public record PairBypassEmoteReceivedMessage(UserData Sender, string BypassEmoteData) : MessageBase;
public record TransientResourceChangedMessage(IntPtr Address) : MessageBase;
public record TransientFilesDetectedMessage(List<string> FilePaths) : MessageBase;
public record HaltScanMessage(string Source) : MessageBase;
public record ResumeScanMessage(string Source) : MessageBase;
public record NotificationMessage
    (string Title, string Message, NotificationType Type, TimeSpan? TimeShownOnScreen = null,
    string? DiagnosticSource = null, bool SuppressNotificationSound = false) : MessageBase;
public record PlayNotificationSoundTestMessage(NotificationSoundConfig Config) : SameThreadMessage;
public record CreateCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;
public record ClearCacheForObjectMessage(GameObjectHandler ObjectToCreateFor) : SameThreadMessage;
public record CharacterDataCreatedMessage(CharacterData CharacterData) : SameThreadMessage;
public record CharacterDataBuildStartedMessage : MessageBase;
public record CharacterDataBuildNoChangesMessage(string? DataHash = null) : MessageBase;
public record CharacterDataApplicationCompletedMessage(string PlayerName, string UserUID, Guid ApplicationId, bool Success, string? DataHash,
    Sphene.API.Dto.User.AcknowledgmentErrorCode ErrorCode = Sphene.API.Dto.User.AcknowledgmentErrorCode.None,
    string? ErrorMessage = null) : MessageBase;
public record CharacterDataAnalyzedMessage : MessageBase;
public record PenumbraStartRedrawMessage(IntPtr Address) : MessageBase;
public record PenumbraEndRedrawMessage(IntPtr Address) : MessageBase;
public record HubReconnectingMessage(Exception? Exception) : SameThreadMessage;
public record HubReconnectedMessage(string? Arg) : SameThreadMessage;
public record HubClosedMessage(Exception? Exception) : SameThreadMessage;
public record DebugLogEventMessage(LogLevel Level, string Category, string Message, string? Uid = null, string? Details = null) : SameThreadMessage;
public record DownloadReadyMessage(Guid RequestId) : MessageBase;
public record DownloadStartedMessage(GameObjectHandler DownloadId, Dictionary<string, FileDownloadStatus> DownloadStatus) : MessageBase;
public record DownloadFinishedMessage(GameObjectHandler DownloadId) : MessageBase;
public record OpenEventLogMessage : MessageBase;
public record UiToggleMessage(Type UiType) : MessageBase;
public record QueryWindowOpenStateMessage(Type UiType, Action<bool> Respond) : SameThreadMessage;
public record OpenSyncshellImageViewerMessage(List<SyncshellGalleryImageDto> Images, int StartIndex, string GroupGid, string? Title = null, bool ResolveFullImages = false) : MessageBase;

/// <summary>What the photo studio is editing for - fixes crop aspect, hints and defaults.</summary>
public enum PhotoStudioTarget
{
    /// <summary>Wide community page banner.</summary>
    CommunityBanner,
    /// <summary>Square community avatar.</summary>
    CommunityAvatar,
    /// <summary>Free-form gallery photo.</summary>
    CommunityPhoto,
    /// <summary>Own profile picture.</summary>
    ProfileAvatar,
    /// <summary>Own profile banner.</summary>
    ProfileBanner,
    /// <summary>Pair-list row background strip.</summary>
    ProfileRowImage,
    /// <summary>Free-form photo for the own profile gallery.</summary>
    ProfileGalleryPhoto,
    /// <summary>3:1 event banner (1200x400) - the event detail header.</summary>
    EventBanner,
    /// <summary>16:9 event preview image (800x450) - list and card contexts.</summary>
    EventPreview,
    /// <summary>3:1 announcement hero banner (1200x400) - News &amp; Updates articles.</summary>
    AnnouncementBanner,
}

/// <summary>Opens the photo studio - null FilePath starts the browser, a path jumps into the editor; OnPrepared runs on confirm.</summary>
public record OpenPhotoStudioMessage(string? FilePath, PhotoStudioTarget Target,
    Action<Sphene.Utils.ImageUploadProcessor.Prepared> OnPrepared) : MessageBase;
public record PlayerUploadingMessage(GameObjectHandler Handler, bool IsUploading) : MessageBase;
public record ClearProfileDataMessage(UserData? UserData = null) : MessageBase;
public record CyclePauseMessage(UserData UserData) : MessageBase;
public record PauseMessage(UserData UserData) : MessageBase;
public record ProfilePopoutToggle(Pair? Pair) : SameThreadMessage;
public record ProfilePopoutPreload(Pair? Pair) : SameThreadMessage;
public record CompactUiChange(Vector2 Size, Vector2 Position) : SameThreadMessage;
public record RemoveWindowMessage(WindowMediatorSubscriberBase Window) : MessageBase;
public record RefreshUiMessage : MessageBase
{
    public override bool DeferExecutionToDrainEnd => true;
}

public record StructuralRefreshUiMessage : MessageBase
{
    public override bool DeferExecutionToDrainEnd => true;
}
public record OpenBanUserPopupMessage(Pair PairToBan, GroupFullInfoDto GroupFullInfoDto) : MessageBase;
public record OpenCensusPopupMessage() : MessageBase;
/// <summary>Opens the content-report dialog - Template carries the prefilled target
/// incl. the mandatory content snapshot (the evidence anchor), Submit is the surface's
/// report op; Evidence is the optional reporter-chosen image.</summary>
public record OpenContentReportPopupMessage(ReportCreateDto Template,
    Func<ReportCreateDto, Task<bool>> Submit,
    Utils.ImageUploadProcessor.Prepared? Evidence = null) : MessageBase;
public record OpenTextureConversionMessage : MessageBase;
public record RequestSpheneReconnectMessage : MessageBase;
public record OpenPenumbraModInstallPopupMessage(FileTransferNotificationDto Notification) : MessageBase;
public record InstallReceivedPenumbraModMessage(FileTransferNotificationDto Notification) : SameThreadMessage;
public record PenumbraModTransferAvailableMessage(FileTransferNotificationDto Notification) : MessageBase;
public record PenumbraModTransferCompletedMessage(FileTransferNotificationDto Notification, bool Success) : MessageBase;
public record PenumbraModTransferDiscardedMessage(FileTransferNotificationDto Notification) : MessageBase;
public record FileTransferAckMessage(string Hash, string SenderUID) : MessageBase;
public record PenumbraModTransferProgressMessage(FileTransferNotificationDto Notification, string Status, float? Progress) : SameThreadMessage;
public record OpenPenumbraReceiveModWindow(List<FileTransferNotificationDto> Notifications) : MessageBase;
public record OpenSyncshellAdminPanel(GroupFullInfoDto GroupInfo) : MessageBase;
public record OpenPermissionWindow(Pair Pair) : MessageBase;
public record OpenSendPenumbraModWindow(Pair? Pair, string? PreselectedModFolderName = null) : MessageBase;
public enum ModSharingTab
{
    Send = 0,
    Receive = 1,
    History = 2
}
public record OpenModSharingWindow(ModSharingTab Tab) : MessageBase;
public record ChatMessageReceivedMessage(ChatMessageDto Message) : MessageBase;

/// <summary>A chat entry is display-ready - OtherUid keys the conversation; the entry carries the resolved text for previews.</summary>
public record ChatMessageReadyMessage(string OtherUid, Services.ChatEntry Entry) : MessageBase;

/// <summary>A peer's published chat encryption key material changed after first sight - the conversation UI surfaces a warning.</summary>
public record ChatPeerKeyChangedMessage(string OtherUid) : MessageBase;

/// <summary>Device keys were restored from the encrypted account key backup - entries that failed to open may now decrypt.</summary>
public record ChatKeysRestoredMessage : MessageBase;

/// <summary>
/// The server-stored chat key backup exists but cannot be unwrapped or proven locally-authored -
/// it is preserved unchanged and all local keys remain.
/// </summary>
public record ChatKeyVaultBlockedMessage(long Revision) : MessageBase;

public enum SpheneHubPage
{
    Profile = 0,
    Friends = 1,
    Syncshells = 2,
    CharacterData = 3,
    ModSharing = 4,
    ProfileStyle = 5,
    Settings = 6,
    Home = 7,
    DataAnalysis = 9,
    Supporter = 10,
    Housing = 11,
    News = 12,
    Community = 13,
    PublicProfile = 14,
    Debug = 15,
    SupportReport = 16,

    /// <summary>The reporter's own ticket inbox - content + support reports with threads.</summary>
    MyReports = 17
}

/// <summary>A public-profile follow edge changed - followers of the "Following" feed and open profile views refresh.</summary>
public record PublicFollowChangedMessage(string TargetUid, bool Following) : MessageBase;
public enum SyncshellHubSubPage
{
    List = 0,
    Join = 1,
    Create = 2,
    Discover = 3,
    Following = 4
}

/// <summary>Friend-detail tab - matches SpheneHubUi's friend tab order; used by OpenSpheneHubMessage.FriendSub to deep-link into one tab.</summary>
public enum FriendHubSubPage
{
    Profile = 0,
    Gallery = 1,
    Chronicles = 2,
    Chat = 3,
    Activity = 4
}

/// <summary>Public-profile tab - matches SpheneHubUi's public profile tab order; carried through HubLocation.SubPage.</summary>
public enum PublicProfileSubPage
{
    Profile = 0,
    Chat = 1
}
public record OpenSpheneHubMessage(SpheneHubPage? Page = null, string? GroupGid = null, Pair? Friend = null, bool EditProfile = false, SyncshellHubSubPage? SyncshellSub = null,
    /// <summary>Prefill target for the Join subpage - discovery CTAs hand the shell gid straight to the join flow.</summary>
    string? JoinGid = null,
    /// <summary>Community deep-link - lands on the shell's community page opened at this section (scrolled to CommunityItemId).</summary>
    SyncshellCommunitySection? CommunitySection = null, long? CommunityItemId = null,
    /// <summary>Syncshell detail-tab deep-link - SpheneHubUi's internal tab enum as int; the hub maps it when GroupGid is set.</summary>
    int? DetailTab = null,
    /// <summary>
    /// Event-Planner deep-link - opens this event in the planner editor once the community cache lands;
    /// the optional occurrence start scopes the edit to one series date.
    /// </summary>
    long? EditEventId = null, SyncshellEventOccurrenceDto? EditOccurrence = null,
    /// <summary>Friend-detail deep-link - opens Friend on this tab instead of the default Profile tab.</summary>
    FriendHubSubPage? FriendSub = null,
    /// <summary>
    /// Chronicle deep-link -
    /// opens the blog post in the reader on the owner's Chronicles tab and scrolls the discussion to FocusCommentId when set.
    /// </summary>
    string? ChronicleOwnerUid = null, long? ChroniclePostId = null,
    long? FocusCommentId = null,
    /// <summary>
    /// Public-profile deep-link - opens the Community-Hub-visible profile for this uid;
    /// optional ChroniclePostId/FocusCommentId land inside the public reader.
    /// </summary>
    string? PublicProfileUid = null, bool OpenDiscussion = false, long? NewsArticleId = null,
    /// <summary>Settings/Supporter deep-link - SettingsUi.SettingsPage as int, carried through hub history.</summary>
    int? SettingsSub = null,
    /// <summary>Generic embedded-section deep-link - the target section's page enum as int, mapped by the hub's sub-page dispatch.</summary>
    int? SubPage = null,
    /// <summary>My-Reports deep-link - opens the ticket matching this thread key once the inbox lands.</summary>
    ReportThreadKind? ReportKind = null, long? ReportId = null) : MessageBase;

/// <summary>The user opened a DM conversation - unread surfaces for that peer should clear.</summary>
public record ChatConversationOpenedMessage(string OtherUid) : MessageBase;

/// <summary>The peer's client acknowledged delivery of the caller's messages - sent-state flips to delivered.</summary>
public record ChatPeerDeliveredMessage(UserData User) : MessageBase;

/// <summary>The peer marked the caller's messages read - state flips to read on own-sent rows.</summary>
public record ChatPeerReadMessage(UserData User) : MessageBase;

/// <summary>The caller's syncshell bookmarks changed - the Followed surface reloads.</summary>
public record SyncshellFavoritesChangedMessage : MessageBase;

/// <summary>Opens the Event Planner live-preview popout for the draft - binds the composer; nothing saves.</summary>
internal record OpenEventPreviewMessage(GroupData Group,
    Sphene.API.Dto.Group.SyncshellCommunityDto Community,
    Sphene.API.Dto.Group.GroupFullInfoDto? GroupInfo,
    Sphene.UI.Syncshell.SyncshellCommunityView.CommunityEventComposer Composer) : MessageBase;

/// <summary>
/// Opens the Chronicle Live Preview bound to the editor's draft -
/// the window binds the ChronicleComposer so unsaved edits update live; author name/accent are snapshot at open.
/// </summary>
internal record OpenChroniclePreviewMessage(
    Sphene.UI.Chronicles.ChronicleComposer Composer, string AuthorUid,
    string AuthorDisplayName, System.Numerics.Vector4 Accent) : MessageBase;
public record DownloadLimitChangedMessage() : SameThreadMessage;
public record CensusUpdateMessage(byte Gender, byte RaceId, byte TribeId) : MessageBase;
public record TargetPairMessage(Pair Pair) : MessageBase;
public record CombatOrPerformanceStartMessage : MessageBase;
public record CombatOrPerformanceEndMessage : MessageBase;
public record EventMessage(Event Event) : MessageBase;
public record PenumbraDirectoryChangedMessage(string? ModDirectory) : MessageBase;
public record PenumbraRedrawCharacterMessage(ICharacter Character) : SameThreadMessage;

public enum TestIconEventType
{
    ModTransferAvailable,
    ModTransferCompleted,
    PairRequest,
    Notification
}

public record TestIconEventMessage(TestIconEventType EventType, string Description) : MessageBase;
public record GameObjectHandlerCreatedMessage(GameObjectHandler GameObjectHandler, bool OwnedObject) : SameThreadMessage;
public record GameObjectHandlerDestroyedMessage(GameObjectHandler GameObjectHandler, bool OwnedObject) : SameThreadMessage;
public record HaltCharaDataCreation(bool Resume = false) : SameThreadMessage;
public record GposeLobbyUserJoin(UserData UserData) : MessageBase;
public record GPoseLobbyUserLeave(UserData UserData) : MessageBase;
public record GPoseLobbyReceiveCharaData(CharaDataDownloadDto CharaDataDownloadDto) : MessageBase;
public record GPoseLobbyReceivePoseData(UserData UserData, PoseData PoseData) : MessageBase;
public record GPoseLobbyReceiveWorldData(UserData UserData, WorldData WorldData) : MessageBase;
public record CharacterDataRefreshRequestedMessage(UserData Requester) : MessageBase;
public record RequestRemoteCharacterDataRefreshMessage(UserData Target, string? DataHash, string? Reason) : MessageBase;
public record CharacterDataReceivedForPairMessage(Pair Pair, Sphene.API.Data.CharacterData? CharacterData) : MessageBase;
public record OpenCharaDataHubWithFilterMessage(UserData UserData) : MessageBase;
public record SendCharacterDataAcknowledgmentMessage(CharacterDataAcknowledgmentDto AcknowledgmentDto) : MessageBase;
public record ShowUpdateNotificationMessage(UpdateInfo UpdateInfo) : MessageBase;
public record SelfUpdateRequestedMessage : MessageBase;
public record SelfUpdateFinishedMessage(bool Success) : MessageBase;
public record CheckForUpdatesMessage : MessageBase;
public record ShowReleaseChangelogMessage(string CurrentVersion, string? ChangelogText, string? LastSeenVersionBeforeUpdate = null) : MessageBase;
public record ReleaseChangelogClosedMessage : MessageBase;
public record UiServiceInitializedMessage : MessageBase;

public record ThemePickerModeToggleMessage(bool IsEnabled) : MessageBase;
public record ThemeNavigateToButtonSettingsMessage(string ButtonStyleKey) : MessageBase;

public record CompactUiStickToSettingsMessage(bool Enabled, Vector2 SettingsPos, Vector2 SettingsSize) : SameThreadMessage;

public record OpenPairRequestsUiMessage : SameThreadMessage;

// Opens the New Options window as a preview for one release tag, regardless of seen state - dev tooling,
// devbridge builds only.
public record OpenNewOptionsPreviewMessage(string Tag) : SameThreadMessage;

// Server announcements - publish pushes carry the DTO for the toast, changed asks every cache to invalidate.
public record AnnouncementPublishedMessage(Sphene.API.Dto.Announcement.AnnouncementDto Announcement) : MessageBase;
public record AnnouncementsChangedMessage : MessageBase;
public record AdminSupportReportCreatedMessage(Sphene.API.Dto.Support.SupportReportSummaryDto Report) : MessageBase;
public record AdminSupportReportDeletedMessage(Sphene.API.Dto.Support.SupportReportDeletedDto Report) : MessageBase;

/// <summary>A new content report reached the admin queue (admin-only push) -
/// carries the queue row; evidence bytes stay server-side until explicitly fetched.</summary>
public record AdminContentReportCreatedMessage(CommunityReportDto Report) : MessageBase;

/// <summary>Staff activity on one of the caller's own reports - thread reply or
/// a state change through staff action. Drives the My-Reports inbox + toast.</summary>
public record ReportMessageAddedMessage(ReportThreadMessageDto Message) : MessageBase;

/// <summary>Admin-only - a reporter posted on a report thread (incl. reopen-on-reply).</summary>
public record AdminReportMessageAddedMessage(ReportThreadMessageDto Message) : MessageBase;

// Local Dalamud crash-artifact reporting -
// payload objects stay client-side. Projections transport only redacted inbox metadata.
public record CrashReportDetectedMessage(CrashArtifactInfo Artifact, int AdditionalCrashCount) : MessageBase;
public record OpenCrashSupportReportMessage(CrashArtifactInfo Artifact, int AdditionalCrashCount = 0) : MessageBase;
public record CrashReportDismissedMessage(string ArtifactKey) : MessageBase;
public record CrashReportSubmittedMessage(string ArtifactKey) : MessageBase;
public record CrashReportHandledMessage(string ArtifactKey) : MessageBase;

public record CommunityChangedMessage(Sphene.API.Dto.Group.CommunityChangedDto Community) : MessageBase;
public record CommunityReactionWrittenMessage : MessageBase;
public record UserReactionChangedMessage(Sphene.API.Dto.Group.UserReactionChangedDto Reaction) : MessageBase;
public record OpenAuthorProfileMessage(string Uid) : MessageBase;

public record UserNotificationReceivedMessage(Sphene.API.Dto.User.UserNotificationDto Notification) : MessageBase;

public record AreaBoundJoinRequestMessage(AreaBoundJoinRequestDto JoinRequest) : MessageBase;
public record AreaBoundJoinResponseMessage(AreaBoundJoinResponseDto JoinResponse) : MessageBase;
public record AreaBoundLocationChangedMessage(LocationInfo NewLocation, LocationInfo? PreviousLocation) : MessageBase;
public record AreaBoundSyncshellNotificationMessage(string Title, string Message, NotificationLocation Location) : SameThreadMessage;
public record AreaBoundSyncshellConfigurationUpdateMessage : MessageBase;
public record AreaBoundSyncshellConsentRequestMessage(AreaBoundSyncshellDto Syncshell, bool RequiresRulesAcceptance) : SameThreadMessage;
public record AreaBoundSyncshellSelectionRequestMessage(List<AreaBoundSyncshellDto> AvailableSyncshells) : SameThreadMessage;
public record AreaBoundSyncshellLeftMessage(string SyncshellId) : MessageBase;
#pragma warning restore S2094
#pragma warning restore MA0048 // File name must match type name
