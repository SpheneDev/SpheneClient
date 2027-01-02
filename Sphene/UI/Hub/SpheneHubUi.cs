using System.Collections.Concurrent;
using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.API.Dto.Announcement;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Models;
using Sphene.UI.CharaDataHub;
using Sphene.UI.Components;
using Sphene.UI.Components.Popup;
using Sphene.UI.Design;
using Sphene.UI.Housing;
using Sphene.UI.Panels;
using Sphene.UI.Syncshell;
using Sphene.Utils;
using Sphene.WebAPI;
using Sphene.WebAPI.Data;
#if SPHENE_UI_WORKBENCH
using Sphene.UI.Workbench.Scenes;
#endif
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text;

namespace Sphene.UI.Hub;

/// <summary>
/// Central "Sphene Hub" window: a nav-rail main UI hosting the user profile, syncshell overview,
/// character data hub and mod sharing - one extensible entry point next to the CompactUI.
/// </summary>
internal sealed class SpheneHubUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly SupporterNameplateStudioUi _supporterStudio;
    private readonly PairManager _pairManager;
    private readonly SpheneProfileManager _spheneProfileManager;
    private readonly UiFactory _uiFactory;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly EditProfileUi _editProfileUi;
    private readonly CharaDataHubUi _charaDataHubUi;
    private readonly DataAnalysisUi _dataAnalysisUi;
    private readonly ModSharingUi _modSharingUi;
    private readonly SettingsUi _settingsUi;
    private readonly StatusDebugUi _statusDebugUi;
    private readonly CommunityMediaClientService _communityMedia;
    private readonly ISupportReportSubmitter _supportReportService;
    private bool _supportReportBusy;
    private bool _supportReportSuccess;
    private string _supportReportNote = string.Empty;
    private string? _supportReportReference;
    private string? _supportReportError;
    private CrashArtifactInfo? _supportReportCrashArtifact;
    private int _supportReportAdditionalCrashCount;

    private SpheneHubPage _activePage = SpheneHubPage.Home;
    private bool _profileEditMode;
    private readonly SpheneUI.Profile.HeroEdit _heroEdit = new();

    private int _profilePageTab;
    private int _friendPageTab;
    /// <summary>Deep-link target tab for the friend page - consumed by the uid-change reset.</summary>
    private int? _pendingFriendTab;
    private string? _friendPageUid;
    private readonly List<SpheneUI.Controls.TabItem> _profileTabItems = [];
    private readonly List<SpheneUI.Controls.TabItem> _friendTabItems = [];
    // Lightbox shared by both profile surfaces (own manage + friend view).
    private readonly List<SyncshellGalleryImageDto> _profileViewerImages = [];
    private int _profileViewerIndex;
    private float _profileViewerOpenT;
    private string? _profileViewerKey;
    private bool _photoEditOpen;
    private long _photoEditImageId;
    private string _photoEditCaption = string.Empty;
    private long? _photoEditAlbumId;
    private bool _photoEditSaving;
    private string? _photoEditError;
    private bool _photoDeleteArmed;
    private long? _pendingViewerRemoveId;
    private readonly Sphene.UI.Chronicles.ChronicleComposer _chronicleComposer = new();
    private (string OwnerUid, long Id)? _openChronicle;
    private readonly HashSet<string> _chronicleViewsMarked = [];
    /// <summary>"{viewerKey}:{imageId}" keys already reported as viewed this session - the server dedups again, this just saves repeat calls.</summary>
    private readonly HashSet<string> _galleryViewsMarked = [];
    /// <summary>First-seen dedup for the people-row avatar debug line - keeps one entry per (uid, hash) per session.</summary>
    private readonly HashSet<string> _peopleAvatarLogged = new(StringComparer.Ordinal);
    private readonly PublicProfileService _publicProfiles;
    private string? _publicUid;
    private int _publicProfileTab;
    private readonly List<SpheneUI.Controls.TabItem> _publicTabItems = [];
    private byte[] _publicAvatarBytes = [];
    private byte[] _publicBannerBytes = [];
    private string? _publicAvatarB64;
    private string? _publicBannerB64;
    private string _publicSearchInput = string.Empty;
    private string? _publicSearchCommitted;
    private string? _publicFollowBusy;
    /// <summary>Shown when a deep-linked post cannot resolve after the list loaded (deleted or hidden).</summary>
    private string? _chronicleNotice;
    private const string ChronicleMissingNotice =
        "That Chronicle couldn't be opened - it may have been deleted or is no longer visible to you.";
    private readonly MarkdownComposer _blogComposer = new("own-blog");
    private readonly SpheneUI.Popups.ConfirmDialog _chronicleDeleteConfirm = new();
    private bool _chronicleSaving;
    private string? _chronicleError;
    private long? _ownGalleryAlbumFilter;
    private long? _friendGalleryAlbumFilter;
    private string _ownAlbumName = string.Empty;
    private long _ownAlbumEditId;
    private string _ownAlbumEditName = string.Empty;
    private string? _galleryUploadPhase;
    // Remapped extras DTOs for the shared gallery grid/viewer.
    private readonly List<SyncshellGalleryImageDto> _profileGalleryScratch = [];
    /// <summary>Overview preview tile list plus the full-gallery payload handed to the viewer.</summary>
    private readonly List<SyncshellGalleryImageDto> _overviewGridScratch = [];
    private readonly List<SyncshellGalleryImageDto> _overviewViewerScratch = [];
    private float _profileTabSwitchT = 1f;
    private float _friendTabSwitchT = 1f;
    private bool _styleUseAccent, _styleUseTop, _styleUseBottom;
    private bool _styleSeeded;
    private bool _styleTopOver, _styleBottomOver;
    private Vector4 _styleAccent = new(0.30f, 0.80f, 0.95f, 1f);
    private Vector4 _styleTop = new(0.30f, 0.80f, 0.95f, 1f);
    private Vector4 _styleBottom = new(0.40f, 0.30f, 0.80f, 1f);
    private SpheneProfileTheme _styleBaseTheme = SpheneProfileTheme.Default;
    private string? _selectedGroupGid;
    private SyncshellDetailTab _syncshellDetailTab = SyncshellDetailTab.Community;
    private long? _pendingEditEventId;
    private SyncshellEventOccurrenceDto? _pendingEditOccurrence;
    private SyncshellHubSubPage _syncshellSubPage = SyncshellHubSubPage.List;
    private readonly JoinSyncshellUI _joinSyncshellUi;
    private readonly CreateSyncshellUI _createSyncshellUi;
    private string? _communityCacheGid;
    /// <summary>Bounded per-shell community cache (MRU) - survives hub navigation so revisits skip the aggregate fetch.</summary>
    private readonly ConcurrentDictionary<string, CommunityEntry> _communityMap = new(StringComparer.Ordinal);
    private readonly System.Threading.Lock _communityGate = new();
    private readonly ConcurrentDictionary<string, object> _communityLoadingMap = new(StringComparer.Ordinal);
    /// <summary>Per-gid failure latch - backs off retries instead of re-firing every frame.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _communityFailedAt = new(StringComparer.Ordinal);
    /// <summary>Debounce latch - one in-flight-or-pending refresh per gid.</summary>
    private readonly ConcurrentDictionary<string, byte> _communityRefreshScheduled = new(StringComparer.Ordinal);
    /// <summary>Shells that returned a null community - kept apart from the failure latch so they do not render as errors. Stamped so a shell gaining a page re-probes after the window.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _communityNoPage = new(StringComparer.Ordinal);
    private const int MaxCachedCommunities = 6;
    private static readonly TimeSpan CommunityFailureBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CommunityRefreshDebounce = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan CommunityFetchTimeout = TimeSpan.FromSeconds(25);
    /// <summary>Warm-entry revalidation while a shell page is open - the missed-push fallback (non-member viewers never get the push).</summary>
    private static readonly TimeSpan CommunityRevalidation = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CommunityNoPageRevalidation = TimeSpan.FromSeconds(60);

    private sealed class CommunityEntry
    {
        public SyncshellCommunityDto Dto;
        public long LastUsedTicks;
        public DateTimeOffset FetchedUtc;
        public CommunityEntry(SyncshellCommunityDto dto) { Dto = dto; }
    }

    private sealed class CommunityLoadingVisualState
    {
        public DateTimeOffset StartedAt;
        public DateTimeOffset FadeStartedAt;
        public Vector2 PanelMin;
        public Vector2 PanelMax;
        public Vector2 ContentOrigin;
        public string Status = string.Empty;
        public string? Detail;
        public Vector4 Accent;
    }

    private readonly Dictionary<string, CommunityLoadingVisualState> _communityLoadingVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (SyncshellCommunityDto Community, CommunityMediaPreloader Preloader)> _communityMediaPreloaders
        = new(StringComparer.Ordinal);
    private readonly HashSet<string> _communityMediaInitiallyPrepared = new(StringComparer.Ordinal);
    private DateTimeOffset _devCommunityMediaHoldUntil = DateTimeOffset.MinValue;
    private CommunityComposers? _communityComposers;
    private readonly CommunityEditSession _communityEditSession = new();
    private readonly UnsavedChangesToast _communityToast = new();
    private string? _communityEditSessionGid;
    private GroupData? _communityEditSessionGroup;
    private UserProfileDto? _profilePatch;
    private bool _profileNameSet;
    private string? _profileName;
    private bool _profileAliasSet;
    private string? _profileAlias;
    private byte[]? _profileAvatarBytes;
    private byte[]? _profileBannerBytes;
    private readonly UnsavedChangesToast _profileToast = new();

    /// <summary>Contextual post/event/photo editors · anchored flyouts on the community page.</summary>
    private CommunityComposers CommunityComposers
        => _communityComposers ??= CreateCommunityComposers();

    private CommunityComposers CreateCommunityComposers()
    {
        var composers = new CommunityComposers(_apiController, Mediator, _logger, _communityMedia);
        composers.OnAuthorClick = NavigateToAuthor;
        return composers;
    }
    private readonly SyncshellCommunityView.CommunityPageState _communityPage = new();
    /// <summary>Shared comment-thread widget for the friend journal surface.</summary>
    private readonly CommentThreadView _blogComments = new();
    // Deferred pinned-header overlay - set by the community page, invoked after the nav scroll child ends.
    private Action? _communityOverlay;
    private Action? _communityLoadingRevealOverlay;
    private SyncshellCommunityDto? CommunityCache
        => _communityCacheGid is { } g ? CommunityFor(g) : null;

    private SyncshellCommunityDto? CommunityFor(string gid)
    {
        if (_communityMap.TryGetValue(gid, out var e))
        {
            e.LastUsedTicks = Environment.TickCount64;
            return e.Dto;
        }
        return null;
    }

    private void PutCommunity(string gid, SyncshellCommunityDto dto)
    {
        _communityMap[gid] = new CommunityEntry(dto)
        {
            LastUsedTicks = Environment.TickCount64,
            FetchedUtc = DateTimeOffset.UtcNow,
        };
        _communityFailedAt.TryRemove(gid, out _);
        _communityNoPage.TryRemove(gid, out _);
        if (_communityMap.Count > MaxCachedCommunities)
        {
            var oldest = _communityMap.OrderBy(kv => kv.Value.LastUsedTicks).First().Key;
            _communityMap.TryRemove(oldest, out _);
        }
    }

    /// <summary>Patches a cached community in place so mutations apply without the debounced refresh.</summary>
    private void MutateCommunity(string gid, Func<SyncshellCommunityDto, SyncshellCommunityDto> mutate)
    {
        if (_communityMap.TryGetValue(gid, out var e))
        {
            e.Dto = mutate(e.Dto);
            e.LastUsedTicks = Environment.TickCount64;
        }
    }
    /// <summary>Serialized Discover request state - fetches bind to the issuing generation so a reset cannot race completions.</summary>
    private readonly DiscoverRequestTracker _discover = new();
    private List<SyncshellDirectoryEntryDto>? _favoriteEntries;
    private bool _favoritesLoading;
    private string _discoverSearch = string.Empty;
    private int _discoverSort;
    private readonly CommunityFeedStore _friendActivity = new();
    private Pair? _viewingFriend;
    private readonly Dictionary<string, SyncshellAdminUI> _embeddedAdminPanels = new(StringComparer.Ordinal);
    private string? _noteEditUid;
    private string _noteEditBuffer = string.Empty;
    private List<AreaBoundSyncshellDto>? _areaBoundShells;
    private bool _areaBoundLoading;
    private bool _charaDataVisible;
    private bool _dataAnalysisVisible;
    private bool _wasOpenBeforeGpose;
    private bool _suppressOpenStatePersist;
    private readonly SpheneConfigService _configService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly UiSharedService _uiShared;
    private readonly AreaBoundSyncshellService _areaBoundService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly NotificationInboxService _notificationInbox;
    private readonly CommunityFeedService _communityFeed;
    private readonly AnnouncementService _announcements;
    private readonly ChangelogService _changelogService;
    private readonly ChatService _chatService;
    private readonly LifestreamTravelService _lifestreamTravel;
    private readonly Interop.Ipc.IpcManager _ipcManager;
    // Rail swap animation: 0 = hub nav, 1 = section nav.
    private float _sectionRailAnim;
    private SpheneHubPage _drawnRailList = SpheneHubPage.Home;

    /// <summary>Last non-section location - the "Back to Hub" strip inside a section jumps straight here.</summary>
    private HubLocation _lastHubLocation = new(SpheneHubPage.Home, null, null);
    private HubLocation? _lastDrawnLocation;
    private double _pageSwitchAt = -1;

    /// <summary>One location in the hub's back/forward history - page plus detail context, including the section sub-page.</summary>
    private readonly record struct HubLocation(SpheneHubPage Page, string? GroupGid, Pair? Friend,
        int? SubPage = null, string? HousingKey = null,
        string? ReleaseVersion = null,
        long? AnnouncementId = null, bool AnnouncementEdit = false,
        SyncshellCommunitySection? CommunitySection = null, long? CommunityItemId = null,
        /// <summary>Chronicle deep-link - the reader opens this post and focuses the comment.</summary>
        long? ChroniclePostId = null, long? FocusCommentId = null,
        /// <summary>Uid whose shared profile is on screen (only while Page == PublicProfile).</summary>
        string? PublicUid = null, bool OpenDiscussion = false);
    /// <summary>Back/forward history - each entry pairs the location with its captured scroll offset.</summary>
    private readonly List<(HubLocation Location, float ScrollY)> _navBack = [];
    private readonly List<(HubLocation Location, float ScrollY)> _navForward = [];
    /// <summary>Live scroll offset of the shared content child, refreshed every frame.</summary>
    private float _contentScrollY;
    /// <summary>Pending plugin update - drives the gold indicator in the header utility cluster.</summary>
    private UpdateInfo? _hubUpdateInfo;
    /// <summary>Scroll offset for the first draw of a restored location; null resets to top.</summary>
    private float? _pendingScrollRestore;
    /// <summary>List scroll offset stashed when a chronicle reader opens in place.</summary>
    private float _preReaderScrollY;

    public SpheneHubUi(ILogger<SpheneHubUi> logger, SpheneMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        ApiController apiController, PairManager pairManager,
        SpheneProfileManager spheneProfileManager, UiFactory uiFactory,
        DalamudUtilService dalamudUtilService, EditProfileUi editProfileUi,
        CharaDataHubUi charaDataHubUi, DataAnalysisUi dataAnalysisUi,
        ModSharingUi modSharingUi, SettingsUi settingsUi,
        StatusDebugUi statusDebugUi,
        SpheneConfigService configService, AreaBoundSyncshellService areaBoundService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        UiSharedService uiShared,
        ServerConfigurationManager serverConfigurationManager,
        JoinSyncshellUI joinSyncshellUi, CreateSyncshellUI createSyncshellUi,
        HousingPageView housingPageView,
        SupporterNameplateStudioUi supporterStudio,
        NotificationInboxService notificationInbox,
        CommunityFeedService communityFeed, AnnouncementService announcements,
        ChangelogService changelogService,
        ChatService chatService, CommunityMediaClientService communityMedia,
        LifestreamTravelService lifestreamTravel, Interop.Ipc.IpcManager ipcManager,
        Services.Gifs.IGifProvider gifProvider, PublicProfileService publicProfiles,
        ISupportReportSubmitter supportReportService,
        MyReportsView myReportsView)
        : base(logger, mediator, "Sphene Hub###SpheneHubUI", performanceCollectorService)
    {
        _lifestreamTravel = lifestreamTravel;
        _ipcManager = ipcManager;
        _notificationInbox = notificationInbox;
        _communityFeed = communityFeed;
        _announcements = announcements;
        _changelogService = changelogService;
        _chatService = chatService;
        _communityMedia = communityMedia;
        _publicProfiles = publicProfiles;
        _supportReportService = supportReportService;
        _myReportsView = myReportsView;
        _myReportsView.OnReportProblem = OpenSupportReportDialog;
        SyncshellCommunityView.MediaClient = communityMedia;
        MarkdownComposer.MediaClient = communityMedia;
        _gifProvider = gifProvider;
        _gifPicker = new UI.Components.GifPicker(gifProvider, configService);
        _stickerPicker = new UI.Components.GifPicker(gifProvider, configService, stickers: true);
        SpheneUI.EmojiPickerHook = new UI.Components.EmojiPicker(configService);
        EntityChipList.Api = _apiController;
        EntityChipList.Navigate = NavigateEntityRef;
        _apiController = apiController;
        _supporterStudio = supporterStudio;
        _housingPageView = housingPageView;
        _housingPageView.OnNavigate = loc => NavigateTo(new HubLocation(
            SpheneHubPage.Housing, null, null,
            HousingKey: loc == null ? null : HousingPageView.KeyOf(loc.Value)));
        _pairManager = pairManager;
        _spheneProfileManager = spheneProfileManager;
        _uiFactory = uiFactory;
        _dalamudUtilService = dalamudUtilService;
        _editProfileUi = editProfileUi;
        _charaDataHubUi = charaDataHubUi;
        _dataAnalysisUi = dataAnalysisUi;
        _modSharingUi = modSharingUi;
        _settingsUi = settingsUi;
        _statusDebugUi = statusDebugUi;
        _configService = configService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _uiShared = uiShared;
        _areaBoundService = areaBoundService;
        _serverConfigurationManager = serverConfigurationManager;
        _joinSyncshellUi = joinSyncshellUi;
        _createSyncshellUi = createSyncshellUi;
        _settingsUi.SettingsPageChanged += OnSettingsPageChanged;
        _modSharingUi.SubPageChanged += OnModSharingPageChanged;
        _charaDataHubUi.SubPageChanged += OnCharaDataPageChanged;
        _dataAnalysisUi.SubPageChanged += OnDataAnalysisPageChanged;
        _statusDebugUi.SubPageChanged += OnStatusDebugPageChanged;

        IsOpen = configService.Current.ReopenSpheneHubOnStartup
            && configService.Current.SpheneHubWasOpen;
        Size = new Vector2(1150, 750);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new(1024, 560),
            MaximumSize = new(2000, 1600),
        };

        Mediator.Subscribe<OpenSpheneHubMessage>(this, (msg) =>
        {
#if SPHENE_DEV_BRIDGE
            Development.DevBridge.DevBridgeUiUserInteraction.Report(GetType());
#endif
            if (!string.IsNullOrEmpty(msg.GroupGid))
            {
                NavigateTo(new HubLocation(SpheneHubPage.Syncshells, msg.GroupGid, null,
                    msg.DetailTab,
                    CommunitySection: msg.CommunitySection, CommunityItemId: msg.CommunityItemId,
                    FocusCommentId: msg.FocusCommentId, OpenDiscussion: msg.OpenDiscussion));
                if (msg.EditEventId is { } editEventId)
                {
                    _pendingEditEventId = editEventId;
                    _pendingEditOccurrence = msg.EditOccurrence;
                }
            }
            else if (msg.SyncshellSub is { } syncshellSub)
            {
                NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null, (int)syncshellSub));
                if (syncshellSub == SyncshellHubSubPage.Join && msg.JoinGid != null)
                {
                    _joinSyncshellUi.PrefillTarget(msg.JoinGid);
                }
            }
            else if (msg.PublicProfileUid is { } pubUid)
            {
                NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
                    msg.SubPage, PublicUid: pubUid, ChroniclePostId: msg.ChroniclePostId,
                    FocusCommentId: msg.FocusCommentId, OpenDiscussion: msg.OpenDiscussion));
            }
            else if (msg.ChroniclePostId is { } chronId)
            {
                var owner = msg.ChronicleOwnerUid;
                var ownUid = _apiController.UID;
                if (owner == null || string.Equals(owner, ownUid, StringComparison.Ordinal))
                {
                    NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null, 2,
                        ChroniclePostId: chronId, FocusCommentId: msg.FocusCommentId, OpenDiscussion: msg.OpenDiscussion));
                }
                else if (FindPairByUid(owner) is { } ownerPair)
                {
                    NavigateTo(new HubLocation(SpheneHubPage.Friends, null, ownerPair,
                        (int)FriendHubSubPage.Chronicles,
                        ChroniclePostId: chronId, FocusCommentId: msg.FocusCommentId, OpenDiscussion: msg.OpenDiscussion));
                }
                else
                {
                    NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
                        PublicUid: owner, ChroniclePostId: chronId,
                        FocusCommentId: msg.FocusCommentId, OpenDiscussion: msg.OpenDiscussion));
                }
            }
            else if (msg.ReportId is { } reportId)
            {
                _myReportsView.PreviewSelect(msg.ReportKind ?? ReportThreadKind.Content, reportId);
                NavigateTo(new HubLocation(SpheneHubPage.MyReports, null, null, null));
            }
            else if (msg.Friend != null)
            {
                NavigateTo(new HubLocation(SpheneHubPage.Friends, null, msg.Friend,
                    msg.FriendSub is { } friendSub ? (int)friendSub : null));
            }
            else if (msg.NewsArticleId is { } articleId)
            {
                NavigateTo(new HubLocation(SpheneHubPage.News, null, null, AnnouncementId: articleId));
            }
            else if (msg.Page is { } page)
            {
                if (msg.SettingsSub is { } settingsSub
                    && page is SpheneHubPage.Settings or SpheneHubPage.Supporter)
                {
                    NavigateTo(new HubLocation(page, null, null, settingsSub));
                }
                else
                {
                    NavigateTo(new HubLocation(page, null, null, msg.SubPage));
                }
            }
            if (msg.EditProfile)
            {
                _profileEditMode = true;
                SeedHeroEditBuffers(_spheneProfileManager.GetSpheneProfile(
                    new UserData(_apiController.UID)));
            }
            // Already-open-but-folded must expand too - OnOpen only fires on the closed->open transition.
            SpheneUI.Chrome.ResetFold(this, WindowName);
            IsOpen = true;
        });
        Mediator.Subscribe<OpenCrashSupportReportMessage>(this, msg =>
        {
            OpenSupportReportDialog(msg.Artifact, msg.AdditionalCrashCount);
            SpheneUI.Chrome.ResetFold(this, WindowName);
            IsOpen = true;
        });
        Mediator.Subscribe<OpenAuthorProfileMessage>(this, (msg) =>
        {
            if (string.IsNullOrEmpty(msg.Uid)) return;
            NavigateToAuthor(msg.Uid);
            SpheneUI.Chrome.ResetFold(this, WindowName);
            IsOpen = true;
        });
        Mediator.Subscribe<SyncshellFavoritesChangedMessage>(this, (_) =>
        {
            _favoriteEntries = null;
            _discover.Reset();
        });
        Mediator.Subscribe<DisconnectedMessage>(this, (_) =>
        {
            SetOpenWithoutPersist(false);
            ResetTransientState();
        });
        Mediator.Subscribe<SessionContentWipedMessage>(this, (_) =>
        {
            SetOpenWithoutPersist(false);
            ResetTransientState();
        });
        Mediator.Subscribe<GposeStartMessage>(this, (_) => { _wasOpenBeforeGpose = IsOpen; SetOpenWithoutPersist(false); });
        Mediator.Subscribe<GposeEndMessage>(this, (_) => SetOpenWithoutPersist(_wasOpenBeforeGpose));
        Mediator.Subscribe<LifestreamTravelStateChangedMessage>(this, (_) =>
            _communityPage.TravelVersion++);
        Mediator.Subscribe<CommunityReactionWrittenMessage>(this, _ => _friendActivity.ActivityChanged(DateTime.UtcNow));
        Mediator.Subscribe<UserReactionChangedMessage>(this, _ => _friendActivity.ActivityChanged(DateTime.UtcNow));
        Mediator.Subscribe<CommunityChangedMessage>(this, (msg) =>
        {
            var gid = msg.Community.Group.GID;
            var change = msg.Community;
            _friendActivity.ActivityChanged(DateTime.UtcNow);
            // Drop the pushed target's cached thread pages even when another group is on screen.
            // Reaction-only pushes only invalidate summaries and must never collapse the page.
            _communityPage.Comments.InvalidateForChange(change);
            if (change.ReactionsOnly)
            {
                return;
            }
            _shellMediaCache.TryRemove(gid, out _);
            if (string.Equals(_communityCacheGid, gid, StringComparison.Ordinal))
            {
                _ = FetchCommunityAsync(gid, refresh: true);
            }
            else
            {
                lock (_communityGate)
                {
                    _communityLoadingMap.TryRemove(gid, out _);
                    _communityRefreshScheduled.TryRemove(gid, out _);
                    _communityMap.TryRemove(gid, out _);
                    _communityNoPage.TryRemove(gid, out _);
                }
            }
        });
        Mediator.Subscribe<ShowUpdateNotificationMessage>(this, (msg) => _hubUpdateInfo = msg.UpdateInfo);
        Mediator.Subscribe<ClearProfileDataMessage>(this, (msg) =>
        {
            // Avatar/banner textures swap content-aware inside the media cache.
            if (msg.UserData == null
                || (_viewingFriend != null
                    && string.Equals(msg.UserData.UID, _viewingFriend.UserData.UID, StringComparison.Ordinal)))
            {
                _friendActivity.Invalidate();
            }
            // Comment threads cache per post and only refetch on invalidate -
            // drop every cached page lazily. Drafts and expansion state survive.
            _blogComments.InvalidateAll();
        });
    }

    public override void OnOpen()
    {
        base.OnOpen();
        EnsureNewsChangelogRequested();
        // Reopening a folded window expands it instead of leaving a dead strip.
        SpheneUI.Chrome.ResetFold(this, WindowName);
        if (_suppressOpenStatePersist)
        {
            _suppressOpenStatePersist = false;
            return;
        }
        PersistOpenState(true);
    }

#if SPHENE_DEV_BRIDGE
    /// <summary>Dev-bridge restore entry: programmatic open state that must not overwrite the remembered preference.</summary>
    internal void DevSetOpenWithoutPersist(bool open) => SetOpenWithoutPersist(open);
#endif

    private void SetOpenWithoutPersist(bool open)
    {
        // Programmatic transitions (disconnect, GPose) are not user intent and must not overwrite the remembered open state.
        if (IsOpen == open)
        {
            return;
        }
        _suppressOpenStatePersist = true;
        IsOpen = open;
    }

    private void PersistOpenState(bool open)
    {
        if (_configService.Current.SpheneHubWasOpen == open)
        {
            return;
        }
        _configService.Current.SpheneHubWasOpen = open;
        // OnOpen/OnClose run outside the draw try/catch and Save() fires ConfigSave synchronously -
        // a throwing subscriber must not crash the WindowSystem pass.
        try
        {
            _configService.Save();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ConfigSave subscriber failed while persisting hub open state");
        }
    }

    protected override bool ChromeHasTitleBar => false;

    protected override bool ChromeWindowPattern => true;

    protected override bool DrawCollapsedDuringFold => true;

    protected override float ChromeCollapsedHeight
        => (CollapsedStripHeight + ImGui.GetStyle().WindowBorderSize * 2f) / SpheneUI.Scale;

    /// <summary>Fixed rail width - the settings vocabulary plus a flat bonus for the header profile card; longer text ellipsizes.</summary>
    private static float CurrentRailWidth =>
        SpheneUI.Layout.NavRailSegmentedWidth(SettingsUi.EmbeddedNavItems)
        - ImGui.GetStyle().WindowPadding.X
        + 48f * SpheneUI.Scale;

    /// <summary>Smallest content width the hub shows - window minimum minus the rail; popouts reuse it.</summary>
    internal static float MinContentWidth => 1024f - CurrentRailWidth;

    /// <summary>Width of the header profile card - rail width plus padding minus insets; the compact identity strip matches it.</summary>
    internal static float ProfileCardWidth =>
        CurrentRailWidth + ImGui.GetStyle().WindowPadding.X - 8f * SpheneUI.Scale;

    protected override float ChromeCollapsedWidth
    {
        get
        {
            var scale = SpheneUI.Scale;
            var buttonCount = ShowCloseButton ? 2f : 1f;
            var controlButtons = buttonCount * HeaderActionButtonSize * scale
                + (buttonCount - 1f) * HeaderControlActionGap * scale;
            var controlPlate = controlButtons + HeaderActionGroupPaddingX * 2f * scale;
            var identityPlate = CollapsedIdentityPlateWidth * scale;
            var dragGap = CollapsedDragGapWidth * scale;
            var outerMargins = HeaderActionGroupPaddingX * 2f * scale;
            var border = ImGui.GetStyle().WindowBorderSize * 2f;
            return (identityPlate + controlPlate + dragGap + outerMargins + border) / scale;
        }
    }

    private const float HeaderActionButtonSize = 34f;
    private const float HeaderActionsOuterMargin = 8f;
    private const float HeaderUtilityActionGap = 4f;
    private const float HeaderControlActionGap = 2f;
    private const float HeaderActionGroupPaddingX = 4f;
    private const float HeaderActionGroupPaddingY = 2f;
    private const float HeaderActionGroupGap = 8f;
    private const float CollapsedIdentityActionGap = 4f;
    private const float CollapsedIdentityPlateWidth = HeaderActionGroupPaddingX * 2f
        + HeaderActionButtonSize * 2f + CollapsedIdentityActionGap;
    private const float CollapsedDragGapWidth = 8f;

    private static float CollapsedStripHeight => SpheneUI.Density.Current switch
    {
        SpheneUI.DensityProfile.Compact => 44f,
        SpheneUI.DensityProfile.Comfortable => 58f,
        _ => 52f,
    } * SpheneUI.Scale;

    private static float HeaderActionsLeftEdge(float bandMaxX, float scale, int extraUtilitySlots = 0)
    {
        var btnSize = HeaderActionButtonSize * scale;
        var controlGap = HeaderControlActionGap * scale;
        var utilityGap = HeaderUtilityActionGap * scale;
        var paddingX = HeaderActionGroupPaddingX * scale;
        var controlPlateWidth = btnSize * 3f + controlGap * 2f + paddingX * 2f;
        var utilityPlateWidth = btnSize * (4f + extraUtilitySlots)
            + utilityGap * (3f + extraUtilitySlots) + paddingX * 2f;
        return bandMaxX - HeaderActionsOuterMargin * scale + paddingX
            - controlPlateWidth - HeaderActionGroupGap * scale - utilityPlateWidth;
    }

    private string AvatarKey => $"sphenehub:avatar:{_apiController.UID}";
    private string BannerKey => $"sphenehub:banner:{_apiController.UID}";
    private string FriendAvatarKey => $"sphenehub:friendavatar:{_viewingFriend?.UserData.UID}";
    private string FriendBannerKey => $"sphenehub:friendbanner:{_viewingFriend?.UserData.UID}";

    protected override void DrawInternal()
    {
        var theme = SpheneTheme.Current;
        var ownTheme = _spheneProfileManager
            .GetSpheneProfile(new UserData(_apiController.UID)).ProfileTheme.Value;
        var accentMe = ownTheme.AccentColor(theme.AccentCyan);
        var accentCommunity = theme.AccentBlue;
        var accentTools = SpheneUI.Palette.EtherealPurple;

        var sectionMode = IsSectionPage(_activePage)
            || (_activePage == SpheneHubPage.Syncshells && _selectedGroupGid != null);
        var railTarget = sectionMode ? 1f : 0f;
        if (!MathF.Equals(_sectionRailAnim, railTarget))
        {
            var step = ImGui.GetIO().DeltaTime / 0.22f;
            _sectionRailAnim = sectionMode
                ? MathF.Min(1f, _sectionRailAnim + step)
                : MathF.Max(0f, _sectionRailAnim - step);
        }

        var railWidth = CurrentRailWidth;
        var bandHeight = CollapsedStripHeight;
        var bandMin = ImGui.GetWindowPos();
        var railRightX = ImGui.GetCursorScreenPos().X + railWidth;

        // Reserve the full-width header band (painted after EndNavRail). SetCursorScreenPos lands exactly on its edge -
        // a Dummy would trail ItemSpacing.
        var reserve = bandMin.Y + bandHeight - ImGui.GetCursorScreenPos().Y;
        if (reserve > 0f)
        {
            ImGui.SetCursorScreenPos(ImGui.GetCursorScreenPos() + new Vector2(0f, reserve));
        }

        var railAnim = _sectionRailAnim;
        var pan = railAnim * railAnim * (3f - 2f * railAnim);
        // Swap progress measured from the departing side.
        var swap = sectionMode ? pan : 1f - pan;
        var outT = Math.Clamp(swap * 2f, 0f, 1f);
        var inT = Math.Clamp(swap * 2f - 1f, 0f, 1f);
        var slideDist = 30f * SpheneUI.Scale;
        var showHub = sectionMode ? outT < 1f : inT > 0f;
        var showSection = sectionMode ? inT > 0f : outT < 1f;
        var hubShiftY = sectionMode ? -outT * slideDist : -(1f - inT) * slideDist;
        var sectionShiftY = sectionMode ? (1f - inT) * slideDist : outT * slideDist;
        var swapVeil = 1f - MathF.Abs(pan * 2f - 1f);
        // Pinned zone at the rail top while a section rail shows:
        // "Back to Hub" + pinned category band. The scroll top-inset clips items below it.
        var pinItemH = SpheneUI.Layout.NavRailItemHeightPx;
        var pinDividerH = SpheneUI.Layout.NavRailDividerHeight;
        var pinBandH = ImGui.GetTextLineHeight() + 8f * SpheneUI.Scale;
        var contentPadY = 8f * SpheneUI.Scale;
        var pinOffsetY = SpheneUI.Spacing.X8.Scaled + ImGui.GetStyle().ItemSpacing.Y;

        SpheneUI.Layout.BeginNavRail("sphenehub", railWidth,
            topInset: contentPadY + pinOffsetY + pinItemH
                + (pinDividerH + pinBandH) * railAnim,
            backdropPattern: true, transition: railAnim,
            bottomInset: RailFooterHeight);
        // Window pos inside the rail child is not shifted by the child's scroll offset - the pinned strip never rides the scroll.
        var railItemOrigin = ImGui.GetWindowPos() + new Vector2(0f, contentPadY);
        var drawnRailList = showSection ? _activePage : SpheneHubPage.Home;
        if (drawnRailList != _drawnRailList)
        {
            _drawnRailList = drawnRailList;
            ImGui.SetScrollY(0f);
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        var blockStart = ImGui.GetCursorScreenPos();
        var pinTop = new Vector2(railItemOrigin.X, railItemOrigin.Y + pinOffsetY);
        var pinnedCenterY = pinTop.Y + sectionShiftY
            + pinItemH + pinDividerH + pinBandH * 0.5f;
        if (showHub)
        {
            ImGui.SetCursorScreenPos(blockStart + new Vector2(0f, hubShiftY));
            // Reserve the morphing top slot's height.
            ImGui.Dummy(new Vector2(1f, pinItemH));
            if (SpheneUI.Layout.NavRailSegmentItem("My Profile", FontAwesomeIcon.UserCircle,
                    _activePage is SpheneHubPage.Profile or SpheneHubPage.ProfileStyle, accentMe))
            {
                SetPage(SpheneHubPage.Profile);
            }
            var supporterPageActive = _apiController.SupporterFeaturesEnabled
                && _activePage == SpheneHubPage.Supporter;
            var supporterSeen = _configService.Current.HasSeenSupporterSection;
            if (supporterPageActive && !supporterSeen)
            {
                _configService.Current.HasSeenSupporterSection = true;
                _configService.Save();
                supporterSeen = true;
            }
            if (_apiController.SupporterFeaturesEnabled
                && SpheneUI.Layout.NavRailSegmentItem("Supporter", FontAwesomeIcon.Crown,
                    supporterPageActive, SpheneUI.Palette.SpheneGold, special: !supporterSeen,
                    helpId: "settings-Supporter"))
            {
                SetPage(SpheneHubPage.Supporter);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("Friends", FontAwesomeIcon.UserFriends,
                    _activePage == SpheneHubPage.Friends, accentMe,
                    helpId: "friends", helpDrawer: FriendsHelpContent))
            {
                SetPage(SpheneHubPage.Friends);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("News & Updates", FontAwesomeIcon.Bullhorn,
                    _activePage == SpheneHubPage.News, accentMe,
                    helpId: "news", helpDrawer: NewsHelpContent))
            {
                SetPage(SpheneHubPage.News);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("My Reports", FontAwesomeIcon.ClipboardList,
                    _activePage == SpheneHubPage.MyReports, accentMe,
                    special: _myReportsView.HasUnreadStaffReply,
                    helpId: "myreports", helpDrawer: MyReportsHelpContent))
            {
                SetPage(SpheneHubPage.MyReports);
            }
            SpheneUI.Layout.NavRailDivider(accentMe, accentCommunity);
            if (SpheneUI.Layout.NavRailSegmentItem("Syncshells", FontAwesomeIcon.Users,
                    _activePage == SpheneHubPage.Syncshells, accentCommunity,
                    helpId: "syncshells", helpDrawer: SyncshellsHelpContent))
            {
                SetPage(SpheneHubPage.Syncshells);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("Community", FontAwesomeIcon.Newspaper,
                    _activePage == SpheneHubPage.Community, accentCommunity))
            {
                SetPage(SpheneHubPage.Community);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("Housing", FontAwesomeIcon.Home,
                    _activePage == SpheneHubPage.Housing, accentCommunity,
                    helpId: "housing", helpDrawer: HousingPageView.HousingHelpContent))
            {
                SetPage(SpheneHubPage.Housing);
            }
            SpheneUI.Layout.NavRailDivider(accentCommunity, accentTools);
            if (SpheneUI.Layout.NavRailSegmentItem("Character Data", FontAwesomeIcon.IdCard,
                    _activePage == SpheneHubPage.DataAnalysis, accentTools,
                    helpId: "dataanalysis"))
            {
                SetPage(SpheneHubPage.DataAnalysis);
            }
            if (SpheneUI.Layout.NavRailSegmentItem("Mod Sharing", FontAwesomeIcon.ShareAlt,
                    _activePage == SpheneHubPage.ModSharing, accentTools,
                    helpId: "modsharing", helpDrawer: ModSharingUi.ModSharingHelpContent))
            {
                SetPage(SpheneHubPage.ModSharing);
            }
            SpheneUI.Layout.NavRailDivider(accentTools, accentMe);
            if (SpheneUI.Layout.NavRailSegmentItem("Settings", FontAwesomeIcon.Cog,
                    _activePage == SpheneHubPage.Settings, accentMe))
            {
                SetPage(SpheneHubPage.Settings);
            }
            ImGui.SetCursorScreenPos(blockStart);
        }
        List<(string Label, float CenterY, Vector4 Accent)>? pinnedCategories = null;
        if (showSection)
        {
            ImGui.SetCursorScreenPos(blockStart + new Vector2(0f, sectionShiftY));
            // Reserve back item + divider + pin offset so the first category slot centers on the band (spacer and dummy each carry a
            // trailing ItemSpacing).
            ImGui.Dummy(new Vector2(1f,
                pinItemH + pinDividerH + pinOffsetY
                - SpheneUI.Spacing.X4.Value * SpheneUI.Scale
                - ImGui.GetStyle().ItemSpacing.Y * 2f));
            pinnedCategories = [];
            switch (_activePage)
            {
                case SpheneHubPage.Settings:
                    _settingsUi.DrawEmbeddedRail(pinnedCategories, pinnedCenterY);
                    break;
                case SpheneHubPage.ModSharing:
                    _modSharingUi.DrawEmbeddedRail(pinnedCategories, pinnedCenterY);
                    break;
                case SpheneHubPage.CharacterData:
                    _charaDataHubUi.DrawEmbeddedRail(pinnedCategories, pinnedCenterY);
                    break;
                case SpheneHubPage.DataAnalysis:
                    _dataAnalysisUi.DrawEmbeddedRail(pinnedCategories, pinnedCenterY);
                    break;
                case SpheneHubPage.Debug:
                    _statusDebugUi.DrawEmbeddedRail(pinnedCategories, pinnedCenterY);
                    break;
                case SpheneHubPage.Syncshells:
                    DrawSyncshellRail(pinnedCategories, pinnedCenterY);
                    break;
            }
            ImGui.SetCursorScreenPos(blockStart);
        }
        if (_activePage == SpheneHubPage.Home)
        {
            SpheneUI.Layout.NavRailReportActive("sphenehub", "Home",
                pinTop.Y + pinItemH * 0.5f, accentMe);
        }
        SpheneUI.Layout.EndNavRail(fadeMinY: railItemOrigin.Y
            + pinOffsetY + pinItemH + (pinDividerH + pinBandH) * railAnim);

        var railPad = SpheneUI.Layout.NavRailPadX * SpheneUI.Scale;
        // Items span to railMax-pad. Measuring from the right edge keeps the pinned row as wide as the scroll items.
        var pinW = railRightX - railPad - pinTop.X;
        var railDrawList = ImGui.GetWindowDrawList();
        var railBg = SpheneUI.Layout.NavRailBandColor() with { W = 1f };
        var railClipMin = new Vector2(pinTop.X - railPad, railItemOrigin.Y);
        var railClipMax = new Vector2(railRightX, bandMin.Y + ImGui.GetWindowSize().Y);

        // Rail footer - brand lockup pinned to the rail's bottom edge.
        var footH = RailFooterHeight;
        var logoSz = 40f * SpheneUI.Scale;
        var footY = railClipMax.Y - footH;
        railDrawList.AddRectFilled(
            new Vector2(railClipMin.X - railPad, footY),
            new Vector2(railClipMax.X, railClipMax.Y),
            SpheneUI.ColorUtils.ToU32(railBg));
        railDrawList.AddLine(new Vector2(railClipMin.X - railPad, footY),
            new Vector2(railClipMax.X, footY),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                Vector4.One, 0.09f)));
        var logo = SpheneBrandIcons.SpheneLogo();
        if (logo != null)
        {
            var logoPos = new Vector2(railClipMin.X + railPad,
                footY + (footH - logoSz) * 0.5f);
            SpheneUI.Media.ImageRoundedInRect(railDrawList, logo,
                logoPos, logoPos + new Vector2(logoSz), 10f * SpheneUI.Scale);
            var tx = logoPos.X + logoSz + 8f * SpheneUI.Scale;
            railDrawList.AddText(new Vector2(tx, footY + footH * 0.5f
                    - ImGui.GetTextLineHeight()),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary), "Sphene");
            railDrawList.AddText(new Vector2(tx, footY + footH * 0.5f),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted),
#if SPHENE_UI_WORKBENCH
                "v" + (Plugin.WorkbenchVersionOverride ?? typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown"));
#else
                "v" + typeof(Plugin).Assembly.GetName().Version);
#endif
        }

        var supportButtonSize = 28f * SpheneUI.Scale;
        var supportButtonPos = new Vector2(
            railClipMax.X - railPad - supportButtonSize,
            footY + (footH - supportButtonSize) * 0.5f);
        var resumeFooterCursor = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(supportButtonPos);
        if (SpheneUI.Controls.IconButton("##hub-support-report", FontAwesomeIcon.Bug,
                enabled: _apiController.IsConnected && _apiController.ServerInfo.SupportReportsEnabled && !_supportReportBusy, size: supportButtonSize))
        {
            OpenSupportReportDialog();
        }
#if SPHENE_DEV_BRIDGE
        if (_apiController.IsAdmin)
        {
            ImGui.SetCursorScreenPos(supportButtonPos - new Vector2(supportButtonSize + 6f * SpheneUI.Scale, 0f));
            if (SpheneUI.Controls.IconButton("##hub-support-admin", FontAwesomeIcon.ShieldAlt,
                    enabled: _apiController.IsConnected && _apiController.ServerInfo.SupportReportsEnabled, size: supportButtonSize))
            {
                Mediator.Publish(new UiToggleMessage(typeof(Development.DevBridge.AdminDashboardUi)));
            }
            SpheneUI.AttachTooltip("Open the DevBridge admin console");
        }
#endif
        ImGui.SetCursorScreenPos(resumeFooterCursor);
        if (!_apiController.IsConnected)
        {
            SpheneUI.AttachTooltip("Connect to Sphene before sending a support report");
        }
        else
        {
            SpheneUI.AttachTooltip("Send a privacy-redacted support report");
        }

        // Section extras (divider + pinned category band) travel with the section rail's pan.
        if (showSection)
        {
            var extrasMin = new Vector2(pinTop.X, pinTop.Y + pinItemH + sectionShiftY);
            var extrasMax = extrasMin + new Vector2(pinW, pinDividerH + pinBandH);
            ImGui.PushClipRect(railClipMin, railClipMax, false);
            railDrawList.AddRectFilled(extrasMin, extrasMax, SpheneUI.ColorUtils.ToU32(railBg));
            ImGui.SetCursorScreenPos(extrasMin);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            var extrasBegun = ImGui.BeginChild("##hubnav-pinex",
                new Vector2(pinW, pinDividerH), false,
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoScrollWithMouse);
            ImGui.PopStyleVar();
            if (extrasBegun)
            {
                SpheneUI.Layout.NavRailDivider(accentMe, accentMe);
            }
            ImGui.EndChild();
            if (pinnedCategories != null)
            {
                SpheneUI.Layout.PinnedSectionLabel(extrasMin, extrasMax, pinnedCategories,
                    bandMin, bandMin + ImGui.GetWindowSize(),
                    baseColor: railBg, pinCenterY: pinnedCenterY);
            }
            ImGui.PopClipRect();
        }

        if (railAnim is > 0f and < 1f && swapVeil > 0.01f)
        {
            var veilC = SpheneUI.Layout.NavRailBandColor();
            railDrawList.AddRectFilled(
                new Vector2(bandMin.X, bandMin.Y + bandHeight),
                new Vector2(railRightX, bandMin.Y + ImGui.GetWindowSize().Y),
                SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(veilC, veilC.W * swapVeil * 0.97f)));
        }

        ImGui.PushClipRect(railClipMin, railClipMax, false);
        ImGui.SetCursorScreenPos(pinTop);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var pinBegun = ImGui.BeginChild("##hubnav-pin", new Vector2(pinW, pinItemH), false,
            ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar();
        if (pinBegun
            && SpheneUI.Layout.NavRailTopSlotItem("Home", FontAwesomeIcon.Home,
                _activePage == SpheneHubPage.Home,
                _activePage switch
                {
                    SpheneHubPage.Syncshells => "Syncshells",
                    SpheneHubPage.Debug => "Back to Settings",
                    _ => "Back to Hub",
                },
                FontAwesomeIcon.ChevronLeft, false, pan, accentMe,
                helpId: "home", helpDrawer: HomeHelpContent))
        {
            if (sectionMode)
            {
                NavigateTo(_activePage == SpheneHubPage.Debug
                    ? new HubLocation(SpheneHubPage.Settings, null, null)
                    : _lastHubLocation);
            }
            else
            {
                SetPage(SpheneHubPage.Home);
            }
        }
        ImGui.EndChild();
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("hub-nav-top-slot", "clickable");
#endif
        ImGui.PopClipRect();

        DrawHubHeaderBand(bandMin, bandHeight, railRightX, accentMe);

        _supporterStudio.DrawUnlockWindow();

        // Embedded admin/analysis own their inner rail and scroll regions - an outer scroll area would fight their layout.
        var ownsScrolling = _activePage == SpheneHubPage.DataAnalysis
            || (_activePage == SpheneHubPage.Community && _communityTab == 0);
        var communityEdge = _activePage == SpheneHubPage.Syncshells
            && _selectedGroupGid != null
            && _syncshellDetailTab == SyncshellDetailTab.Community;
        var switchEase = 1f;
        if (_pageSwitchAt >= 0)
        {
            var e = Math.Clamp((float)(ImGui.GetTime() - _pageSwitchAt) / 0.22f, 0f, 1f);
            switchEase = 1f - MathF.Pow(1f - e, 3f);
            if (e >= 1f)
            {
                _pageSwitchAt = -1;
            }
        }
        var contentMin = Vector2.Zero;
        var contentMax = Vector2.Zero;
        if (SpheneUI.Layout.BeginNavContent("sphenehub",
                scrollable: !ownsScrolling, padded: !communityEdge,
                contentInset: communityEdge ? 12f * SpheneUI.Scale : -1f,
                fixedContent: o => PageFixedChrome(o, accentMe, accentCommunity),
                scrollHints: false))
        {
            contentMin = ImGui.GetWindowPos();
            contentMax = contentMin + ImGui.GetWindowSize();
            _contentScrollY = ImGui.GetScrollY();
            // One scroll child serves every page - snap to top on location change. Back/forward restores the captured offset.
            var drawn = CurrentLocation;
            if (_lastDrawnLocation != drawn)
            {
                var scroll = _pendingScrollRestore ?? 0f;
                if (_pendingScrollRestore == null)
                {
                    if (_lastDrawnLocation?.ChroniclePostId == null
                        && drawn.ChroniclePostId != null)
                    {
                        _preReaderScrollY = _contentScrollY;
                    }
                    else if (_lastDrawnLocation?.ChroniclePostId != null
                        && drawn.ChroniclePostId == null)
                    {
                        scroll = _preReaderScrollY;
                    }
                }
                _lastDrawnLocation = drawn;
                _pendingScrollRestore = null;
                ImGui.SetScrollY(scroll);
            }
            else if (_pendingScrollRestore is float mirroredScroll)
            {
                ImGui.SetScrollY(Math.Max(mirroredScroll, 0f));
                _pendingScrollRestore = null;
            }
            switch (_activePage)
            {
                case SpheneHubPage.Home:
                    DrawHomePage(accentMe);
                    break;
                case SpheneHubPage.News:
                    DrawNewsPage(accentMe);
                    break;
                case SpheneHubPage.Community:
                    DrawCommunityPage(accentCommunity);
                    break;
                case SpheneHubPage.PublicProfile:
                    DrawPublicProfilePage(accentCommunity);
                    DrawProfileViewerOverlay();
                    break;
                case SpheneHubPage.Profile:
                    DrawProfilePage(accentMe);
                    break;
                case SpheneHubPage.ProfileStyle:
                    DrawStylePage(accentMe);
                    break;
                case SpheneHubPage.Friends:
                    DrawFriendsPage(accentCommunity);
                    break;
                case SpheneHubPage.Syncshells:
                    DrawSyncshellsPage();
                    break;
                case SpheneHubPage.Housing:
                    _housingPageView.DrawContent();
                    break;
                case SpheneHubPage.CharacterData:
                    _charaDataVisible = true;
                    _charaDataHubUi.DrawEmbeddedContent();
                    break;
                case SpheneHubPage.DataAnalysis:
                    _dataAnalysisVisible = true;
                    _dataAnalysisUi.DrawEmbeddedContent();
                    break;
                case SpheneHubPage.ModSharing:
                    _modSharingUi.DrawEmbeddedContent();
                    break;
                case SpheneHubPage.Settings:
                    _settingsUi.DrawEmbeddedContent();
                    break;
                case SpheneHubPage.Debug:
                    _statusDebugUi.DrawEmbeddedContent();
                    break;
                case SpheneHubPage.Supporter:
                    _settingsUi.DrawEmbeddedSupporterContent();
                    break;
                case SpheneHubPage.SupportReport:
                    DrawSupportReportPage();
                    break;
                case SpheneHubPage.MyReports:
                    _myReportsView.DrawContent(accentMe);
                    break;
            }
        }
        SpheneUI.Layout.EndNavContent();
        // The community page's pinned header parks over the nav content's pinned zone - it must run after the scroll child ends.
        if (_communityOverlay != null)
        {
            var resumeCursor = ImGui.GetCursorScreenPos();
            _communityOverlay();
            ImGui.SetCursorScreenPos(resumeCursor);
            _communityOverlay = null;
        }
        if (_communityLoadingRevealOverlay != null)
        {
            var resumeCursor = ImGui.GetCursorScreenPos();
            _communityLoadingRevealOverlay();
            ImGui.SetCursorScreenPos(resumeCursor);
            _communityLoadingRevealOverlay = null;
        }
        if (switchEase < 1f && contentMax.X > contentMin.X)
        {
            var windowPos = ImGui.GetWindowPos();
            var windowMax = windowPos + ImGui.GetWindowSize();
            var veil = SpheneUI.Chrome.WindowSurfaceColorAt(windowPos, windowMax, contentMin.Y);
            ImGui.GetWindowDrawList().AddRectFilled(contentMin, contentMax,
                SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(veil, veil.W * (1f - switchEase))));
        }
#if SPHENE_DEV_BRIDGE
        var devLocation = CurrentLocation;
        Development.DevBridge.Presentation.DevBridgeHubInteraction.Report(
            new Development.DevBridge.Presentation.DevBridgeHubInteraction.SnapshotData(
                devLocation.Page.ToString(),
                devLocation.SubPage,
                devLocation.GroupGid,
                devLocation.Friend?.UserData.UID,
                devLocation.HousingKey,
                devLocation.ReleaseVersion,
                devLocation.AnnouncementId,
                devLocation.AnnouncementEdit,
                devLocation.Page == SpheneHubPage.Syncshells && devLocation.GroupGid != null
                    ? _communityPage.Tab?.ToString() ?? string.Empty
                    : devLocation.CommunitySection?.ToString(),
                devLocation.CommunityItemId,
                devLocation.ChroniclePostId,
                _openChronicle?.OwnerUid,
                devLocation.PublicUid,
                devLocation.OpenDiscussion,
                ImGui.GetWindowPos().X,
                ImGui.GetWindowPos().Y,
                ImGui.GetWindowSize().X,
                ImGui.GetWindowSize().Y,
                _contentScrollY,
                _activePage == SpheneHubPage.Supporter ? _supporterStudio.CatalogScrollY : null));
#endif
    }

#if SPHENE_UI_WORKBENCH
    /// <summary>Seeds one mirrored opened discussion into the matching hub comment widget.</summary>
    internal void DevClearCommentThreads()
    {
        _blogComments.DevClearThreads();
        _communityPage.Comments.DevClearThreads();
    }

    internal void DevSeedCommentThread(CommentTargetKind kind, long targetId,
        IReadOnlyList<CommunityCommentDto> roots,
        IReadOnlyDictionary<long, List<CommunityCommentDto>> replies)
    {
        if (kind == CommentTargetKind.Blog) _blogComments.DevSeedThread(kind, targetId, roots, replies);
        else _communityPage.Comments.DevSeedThread(kind, targetId, roots, replies);
    }

#endif

#if SPHENE_UI_WORKBENCH || SPHENE_DEV_BRIDGE
    /// <summary>Dev-bridge restore entry point - same navigation shape as production.</summary>
    internal void DevApplyNavigationForRestore(string pageName, int? subPage,
        string? groupGid, Pair? friend, string? housingKey, string? releaseVersion,
        long? announcementId, bool announcementEdit, string? communitySectionName,
        long? communityItemId, long? chroniclePostId, string? publicUid,
        bool openDiscussion, float? contentScrollY = null, float? studioScrollY = null)
        => DevApplyWorkbenchNavigation(pageName, subPage, groupGid, friend, housingKey,
            releaseVersion, announcementId, announcementEdit, communitySectionName,
            communityItemId, chroniclePostId, publicUid, openDiscussion, contentScrollY,
            studioScrollY);

    /// <summary>Applied location read by deterministic workbench probes.</summary>
    internal (string Page, int? SubPage) DevLocationSnapshot
        => (CurrentLocation.Page.ToString(), CurrentLocation.SubPage);

    /// <summary>Diagnostics view of the staged profile draft.</summary>
    internal (int StagedPrivacy, bool CommittedPublic, int CommittedAudience)
        DevProfilePrivacySnapshot
    {
        get
        {
            var profile = _spheneProfileManager.GetSpheneProfile(
                new UserData(_apiController.UID));
            return (StagedPrivacyChangeCount(), profile.PublicProfile,
                profile.Audience);
        }
    }

    /// <summary>Flushes the staged profile draft like the toast's Apply - verification hook only.</summary>
    internal Task DevApplyProfileDraftAsync() => ApplyProfileDraftAsync();

    /// <summary>Workbench live mirror entry - applies a hub location like production navigation.</summary>
    internal void DevApplyWorkbenchNavigation(string pageName, int? subPage,
        string? groupGid, Pair? friend, string? housingKey, string? releaseVersion,
        long? announcementId, bool announcementEdit, string? communitySectionName,
        long? communityItemId, long? chroniclePostId, string? publicUid,
        bool openDiscussion, float? contentScrollY = null, float? studioScrollY = null)
    {
        if (!Enum.TryParse<SpheneHubPage>(pageName, out var page)) return;
        SyncshellCommunitySection? section = null;
        if (communitySectionName != null
            && Enum.TryParse<SyncshellCommunitySection>(communitySectionName, out var parsedSection))
        {
            section = parsedSection;
        }
        NavigateTo(new HubLocation(page, groupGid, friend, subPage, housingKey,
            releaseVersion, announcementId, announcementEdit, section, communityItemId,
            chroniclePostId, null, publicUid, openDiscussion));
        if (page == SpheneHubPage.Syncshells
            && string.Equals(communitySectionName, string.Empty, StringComparison.Ordinal))
        {
            _communityPage.Tab = null;
            _communityPage.AlbumId = null;
            _communityPage.EventId = null;
            _communityPage.FocusItemId = null;
            _communityPage.ViewerImages = null;
            _communityPage.ManagingAlbums = false;
            _communityPage.PickingAlbumPhotos = false;
            _communityPage.Subpage = SyncshellCommunityView.CommunitySubpage.None;
            _communityPage.SwitchT = 0f;
        }
        // Assign the replayed scroll offset after navigation so NavigateTo's fresh-location reset cannot overwrite it.
        if (contentScrollY.HasValue)
        {
            _pendingScrollRestore = contentScrollY.Value;
        }
        if (studioScrollY.HasValue && page == SpheneHubPage.Supporter)
        {
            _supporterStudio.DevPendingCatalogScroll = studioScrollY.Value;
        }
    }
#endif

    public override void OnClose()
    {
        base.OnClose();
        if (_suppressOpenStatePersist)
        {
            _suppressOpenStatePersist = false;
        }
        else
        {
            PersistOpenState(false);
        }
        ResetTransientState();
    }

    private HubLocation CurrentLocation => BuildCurrentLocation();

    /// <summary>Snapshots the live surface into a location - page + sub-state + open reader + pending comment focus.</summary>
    private HubLocation BuildCurrentLocation()
    {
        var chronId = _openChronicle is { OwnerUid: var openOwner, Id: var openId }
            && ChronicleOwnerOnPage(openOwner)
            ? openId : (long?)null;
        // FocusCommentId stays unset -
        // capturing it would flip the location identity when the focus is consumed and yank scroll to top.
        return new HubLocation(_activePage, _selectedGroupGid, _viewingFriend,
            _activePage switch
            {
                SpheneHubPage.Settings => (int)_settingsUi.ActiveSettingsPageValue,
                SpheneHubPage.Supporter => (int)_settingsUi.ActiveSettingsPageValue,
                SpheneHubPage.ModSharing => (int)_modSharingUi.ActiveSubPageValue,
                SpheneHubPage.CharacterData => (int)_charaDataHubUi.ActiveSubPageValue,
                SpheneHubPage.DataAnalysis => (int)_dataAnalysisUi.ActiveSubPageValue,
                SpheneHubPage.Debug => (int)_statusDebugUi.ActiveSubPageValue,
                SpheneHubPage.Syncshells => _selectedGroupGid != null
                    ? (int)_syncshellDetailTab : (int)_syncshellSubPage,
                SpheneHubPage.Community => _communityTab,
                // Profile-tab surfaces carry their tab in SubPage so back/forward lands on the same tab.
                SpheneHubPage.Friends => _pendingFriendTab ?? _friendPageTab,
                SpheneHubPage.Profile => _profilePageTab,
                SpheneHubPage.PublicProfile => _publicProfileTab,
                _ => null
            },
            _activePage == SpheneHubPage.Housing ? _housingPageView.SelectedKey : null,
            null,
            _activePage == SpheneHubPage.News ? _viewingAnnouncementId : null,
            _activePage == SpheneHubPage.News && _announcementEditMode,
            _activePage == SpheneHubPage.Syncshells && _selectedGroupGid != null
                ? _communityPage.Tab : null,
            _activePage == SpheneHubPage.Syncshells && _selectedGroupGid != null
                ? _communityPage.EventId ?? _communityPage.FocusItemId : null,
            chronId,
            null,
            _activePage == SpheneHubPage.PublicProfile ? _publicUid : null);
    }

    private bool ChronicleOwnerOnPage(string ownerUid) => _activePage switch
    {
        SpheneHubPage.Profile => string.Equals(ownerUid, _apiController.UID,
            StringComparison.Ordinal),
        SpheneHubPage.Friends => string.Equals(ownerUid,
            _viewingFriend?.UserData.UID, StringComparison.Ordinal),
        SpheneHubPage.PublicProfile => string.Equals(ownerUid, _publicUid,
            StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>
    /// Folds an embedded settings-page switch into hub history - the page is already applied,
    /// so the previous location is pushed directly.
    /// </summary>
    private void OnSettingsPageChanged(SettingsUi.SettingsPage previous, SettingsUi.SettingsPage next, bool embedded)
    {
        if (!embedded || _activePage is not (SpheneHubPage.Settings or SpheneHubPage.Supporter)) return;
        _navBack.Add((new HubLocation(_activePage, null, null, (int)previous),
            _contentScrollY));
        _navForward.Clear();
    }

    /// <summary>Same fold as <see cref="OnSettingsPageChanged"/> for the mod sharing section.</summary>
    private void OnModSharingPageChanged(ModSharingUi.ModSharingPage previous,
        ModSharingUi.ModSharingPage next, bool embedded)
    {
        if (!embedded || _activePage != SpheneHubPage.ModSharing) return;
        _navBack.Add((new HubLocation(SpheneHubPage.ModSharing, null, null,
            (int)previous), _contentScrollY));
        _navForward.Clear();
    }

    /// <summary>Same fold as <see cref="OnSettingsPageChanged"/> for the character data section.</summary>
    private void OnCharaDataPageChanged(CharaDataHubUi.CharaDataPage previous,
        CharaDataHubUi.CharaDataPage next, bool embedded)
    {
        if (!embedded || _activePage != SpheneHubPage.CharacterData) return;
        _navBack.Add((new HubLocation(SpheneHubPage.CharacterData, null, null,
            (int)previous), _contentScrollY));
        _navForward.Clear();
    }

    /// <summary>Same fold as <see cref="OnSettingsPageChanged"/> for the data analysis section.</summary>
    private void OnDataAnalysisPageChanged(DataAnalysisUi.DataAnalysisPage previous,
        DataAnalysisUi.DataAnalysisPage next, bool embedded)
    {
        if (!embedded || _activePage != SpheneHubPage.DataAnalysis) return;
        _navBack.Add((new HubLocation(SpheneHubPage.DataAnalysis, null, null,
            (int)previous), _contentScrollY));
        _navForward.Clear();
    }

    /// <summary>Same fold as <see cref="OnSettingsPageChanged"/> for the debug section.</summary>
    private void OnStatusDebugPageChanged(StatusDebugUi.StatusDebugPage previous,
        StatusDebugUi.StatusDebugPage next, bool embedded)
    {
        if (!embedded || _activePage != SpheneHubPage.Debug) return;
        _navBack.Add((new HubLocation(SpheneHubPage.Debug, null, null,
            (int)previous), _contentScrollY));
        _navForward.Clear();
    }

    private void SetPage(SpheneHubPage page)
        => NavigateTo(new HubLocation(page, null, null));

    /// <summary>Tears down every embedded image viewer on explicit user navigation.</summary>
    private void CloseEmbeddedViewers()
    {
        _communityPage.CloseViewer();
        _profileViewerImages.Clear();
        _profileViewerIndex = 0;
        _profileViewerKey = null;
        _profileViewerOpenT = 0f;
        _pendingViewerRemoveId = null;
    }

    /// <summary>User-initiated navigation: pushes the current location onto the back stack.</summary>
    private void NavigateTo(HubLocation target)
    {
        CloseEmbeddedViewers();
        var current = CurrentLocation;
        if (current.Equals(target)) return;
        _navBack.Add((current, _contentScrollY));
        _navForward.Clear();
        _pendingScrollRestore = null;
        ApplyLocation(target);
    }

    private void NavigateBack()
    {
        if (_navBack.Count == 0) return;
        _navForward.Add((CurrentLocation, _contentScrollY));
        var (target, scrollY) = _navBack[^1];
        _navBack.RemoveAt(_navBack.Count - 1);
        CloseEmbeddedViewers();
        _pendingScrollRestore = scrollY;
        ApplyLocation(target);
    }

    private void NavigateForward()
    {
        if (_navForward.Count == 0) return;
        _navBack.Add((CurrentLocation, _contentScrollY));
        var (target, scrollY) = _navForward[^1];
        _navForward.RemoveAt(_navForward.Count - 1);
        CloseEmbeddedViewers();
        _pendingScrollRestore = scrollY;
        ApplyLocation(target);
    }

    /// <summary>Applies a location · leaving-cleanup of the previous page, then the target state.</summary>
    private void ApplyLocation(HubLocation target)
    {
        _blogComments.PendingDiscussion = null;
        _communityPage.Comments.PendingDiscussion = null;
        if (_charaDataVisible)
        {
            _charaDataVisible = false;
            _charaDataHubUi.OnEmbeddedHidden();
        }
        if (_dataAnalysisVisible)
        {
            _dataAnalysisVisible = false;
            _dataAnalysisUi.OnEmbeddedHidden();
        }
        if (_activePage == SpheneHubPage.Syncshells
            && (target.Page != SpheneHubPage.Syncshells
                || !string.Equals(_selectedGroupGid, target.GroupGid, StringComparison.Ordinal)))
        {
            DisposeEmbeddedAdminPanels();
            if (_selectedGroupGid != null)
            {
                _communityLoadingVisuals.Remove(_selectedGroupGid);
                RemoveCommunityMediaPreloader(_selectedGroupGid);
                _communityMediaInitiallyPrepared.Remove(_selectedGroupGid);
            }
            _syncshellDetailTab = SyncshellDetailTab.Community;
            _communityCacheGid = null;
            _communityPage.Tab = null;
            _communityPage.AlbumId = null;
            _communityPage.EventId = null;
            _communityPage.FocusItemId = null;
            _communityPage.ViewerImages = null;
        }
        // Community deep-links land on tab + drill-in. Same-shell jumps clear stale drill-ins (open album, manage subpage,
        // leftover viewer) so they cannot intercept the target.
        if (target.Page == SpheneHubPage.Syncshells && target.CommunitySection.HasValue)
        {
            _communityPage.Tab = target.CommunitySection.Value;
            _communityPage.EventId = target.CommunitySection == SyncshellCommunitySection.Events
                ? target.CommunityItemId : null;
            _communityPage.FocusItemId = !target.OpenDiscussion && target.CommunitySection != SyncshellCommunitySection.Events
                ? target.CommunityItemId : null;
            _communityPage.AlbumId = null;
            _communityPage.ViewerImages = null;
            _communityPage.ManagingAlbums = false;
            _communityPage.AlbumDrafts.Clear();
            _communityPage.PickingAlbumPhotos = false;
            _communityPage.Subpage = SyncshellCommunityView.CommunitySubpage.None;
            _communityPage.SwitchT = 0f;
            // Arm the shared thread view - it walks the thread to the comment (auto-paginating) once it renders.
            if (target.CommunityItemId is { } commentHostId)
            {
                var commentKind = target.CommunitySection == SyncshellCommunitySection.Events
                    ? CommentTargetKind.Event
                    : target.CommunitySection == SyncshellCommunitySection.News
                        ? CommentTargetKind.News
                        : (CommentTargetKind?)null;
                if (commentKind is { } kind)
                {
                    if (target.OpenDiscussion) _communityPage.Comments.PendingDiscussion = (kind, commentHostId);
                    else if (target.FocusCommentId is { } focusCommentId)
                        _communityPage.Comments.FocusComment(kind, commentHostId, focusCommentId);
                }
            }
        }
        // Chronicle deep-links open the reader once the post list resolves the id.
        // Uid swap clears the per-uid texture cache and drops the previous profile's reader.
        var nextPublicUid = target.Page == SpheneHubPage.PublicProfile
            ? target.PublicUid : null;
        if (!string.Equals(nextPublicUid, _publicUid, StringComparison.Ordinal))
        {
            if (_openChronicle is { } oc
                && !string.Equals(oc.OwnerUid, nextPublicUid, StringComparison.Ordinal))
            {
                _openChronicle = null;
            }
            _publicAvatarBytes = [];
            _publicBannerBytes = [];
            _publicAvatarB64 = null;
            _publicBannerB64 = null;
            _publicProfileTab = 0;
        }
        _publicUid = nextPublicUid;
        if (target.ChroniclePostId is { } chronId)
        {
            var ownerUid = target.Page == SpheneHubPage.PublicProfile
                ? target.PublicUid
                : target.Page == SpheneHubPage.Friends
                ? target.Friend?.UserData.UID
                : _apiController.UID;
            if (ownerUid != null)
            {
                _openChronicle = (ownerUid, chronId);
                _chronicleNotice = null;
                if (target.OpenDiscussion) _blogComments.PendingDiscussion = (CommentTargetKind.Blog, chronId);
                else if (target.FocusCommentId is { } focusId)
                {
                    _blogComments.FocusComment(CommentTargetKind.Blog, chronId, focusId);
                }
            }
        }
        else if (_openChronicle is { OwnerUid: var openOwner })
        {
            // Plain profile visits land on the profile page itself - an open reader on that profile must not survive.
            var hostUid = target.Page switch
            {
                SpheneHubPage.PublicProfile => target.PublicUid,
                SpheneHubPage.Friends => target.Friend?.UserData.UID,
                SpheneHubPage.Profile => _apiController.UID,
                _ => null,
            };
            if (hostUid != null
                && string.Equals(openOwner, hostUid, StringComparison.Ordinal))
            {
                _openChronicle = null;
            }
        }
        if (IsProfileFamily(_activePage) && !IsProfileFamily(target.Page))
        {
            FlushHeroDescriptionEdit();
            _profileEditMode = false;
            _heroEdit.AddingTag = false;
            _profileViewerImages.Clear();
            _profileViewerIndex = 0;
            _profileViewerKey = null;
            _profileViewerOpenT = 0f;
            _photoEditOpen = false;
            _photoEditImageId = 0;
            _photoDeleteArmed = false;
            _pendingViewerRemoveId = null;
        }
        var nextFriend = target.Page == SpheneHubPage.Friends ? target.Friend : null;
        if (!ReferenceEquals(nextFriend, _viewingFriend))
        {
            _viewingFriend = nextFriend;
        }
        if (_activePage != target.Page)
        {
            _pageSwitchAt = ImGui.GetTime();
        }
        _activePage = target.Page;
        _selectedGroupGid = target.Page == SpheneHubPage.Syncshells ? target.GroupGid : null;
        _viewingAnnouncementId = target.Page == SpheneHubPage.News
            ? target.AnnouncementId : null;
        _announcementEditMode = target.Page == SpheneHubPage.News
            && target.AnnouncementEdit;
        _housingPageView.SelectProperty(
            target.Page == SpheneHubPage.Housing ? target.HousingKey : null);
        if (target.Page == SpheneHubPage.MyReports)
        {
            _myReportsView.Activate();
        }
        if (!string.IsNullOrWhiteSpace(target.ReleaseVersion))
        {
            _settingsUi.SelectReleaseNote(target.ReleaseVersion);
        }
        if (!IsSectionPage(target.Page)
            && !(target.Page == SpheneHubPage.Syncshells && target.GroupGid != null))
        {
            _lastHubLocation = target;
        }
        // A fresh section entry lands on the surface's entry page. History restores and deep links carry a SubPage and bypass
        // this.
        if (target.SubPage == null)
        {
            switch (target.Page)
            {
                case SpheneHubPage.Settings:
                    _settingsUi.ResetEmbeddedNavigation(SettingsUi.SettingsPage.Home);
                    break;
                case SpheneHubPage.Supporter:
                    _settingsUi.ResetEmbeddedNavigation(SettingsUi.SettingsPage.Supporter);
                    break;
                case SpheneHubPage.ModSharing:
                    _modSharingUi.ResetEmbeddedNavigation();
                    break;
                case SpheneHubPage.CharacterData:
                    _charaDataHubUi.ResetEmbeddedNavigation();
                    break;
                case SpheneHubPage.DataAnalysis:
                    _dataAnalysisUi.ResetEmbeddedNavigation();
                    break;
                case SpheneHubPage.Debug:
                    _statusDebugUi.ResetEmbeddedNavigation();
                    break;
                case SpheneHubPage.Syncshells:
                    // Plain syncshell entries land on the list - a stale join/create form must not resurrect.
                    _syncshellSubPage = SyncshellHubSubPage.List;
                    break;
                case SpheneHubPage.Community:
                    _communityTab = 0;
                    break;
                case SpheneHubPage.PublicProfile:
                    _publicProfileTab = 0;
                    break;
            }
        }
        if (target.SubPage is { } subPage)
        {
            switch (target.Page)
            {
                case SpheneHubPage.Settings:
                case SpheneHubPage.Supporter:
                    _settingsUi.ApplySettingsPageQuiet((SettingsUi.SettingsPage)subPage);
                    break;
                case SpheneHubPage.ModSharing:
                    _modSharingUi.ApplySubPageQuiet((ModSharingUi.ModSharingPage)subPage);
                    break;
                case SpheneHubPage.CharacterData:
                    _charaDataHubUi.ApplySubPageQuiet((CharaDataHubUi.CharaDataPage)subPage);
                    break;
                case SpheneHubPage.DataAnalysis:
                    _dataAnalysisUi.ApplySubPageQuiet((DataAnalysisUi.DataAnalysisPage)subPage);
                    break;
                case SpheneHubPage.Debug:
                    _statusDebugUi.ApplySubPageQuiet((StatusDebugUi.StatusDebugPage)subPage);
                    break;
                case SpheneHubPage.Syncshells:
                    if (target.GroupGid != null)
                    {
                        _syncshellDetailTab = (SyncshellDetailTab)subPage;
                    }
                    else
                    {
                        _syncshellSubPage = (SyncshellHubSubPage)subPage;
                        if (_syncshellSubPage == SyncshellHubSubPage.Join)
                        {
                            _joinSyncshellUi.Reset();
                        }
                        else if (_syncshellSubPage == SyncshellHubSubPage.Create)
                        {
                            _createSyncshellUi.Reset();
                        }
                    }
                    break;
                case SpheneHubPage.Community:
                    _communityTab = Math.Clamp(subPage, 0, 7);
                    break;
                case SpheneHubPage.PublicProfile:
                    _publicProfileTab = Math.Clamp(subPage, 0,
                        (int)PublicProfileSubPage.Chat);
                    break;
                case SpheneHubPage.Friends:
                    _pendingFriendTab = Math.Clamp(subPage, 0, 4);
                    break;
                case SpheneHubPage.Profile:
                    _profilePageTab = Math.Clamp(subPage, 0, 2);
                    break;
            }
        }
        if (target.Page != SpheneHubPage.Community || _communityTab != CommunityPeopleTabIndex)
        {
            _peopleSurfaceActive = false;
        }
    }

    private static bool IsSectionPage(SpheneHubPage page)
        => page is SpheneHubPage.Settings or SpheneHubPage.ModSharing
            or SpheneHubPage.CharacterData or SpheneHubPage.DataAnalysis
            or SpheneHubPage.Debug;

    private static bool IsProfileFamily(SpheneHubPage page)
        => page is SpheneHubPage.Profile or SpheneHubPage.ProfileStyle;

    private void ResetTransientState()
    {
        if (_charaDataVisible)
        {
            _charaDataVisible = false;
            _charaDataHubUi.OnEmbeddedHidden();
        }
        if (_dataAnalysisVisible)
        {
            _dataAnalysisVisible = false;
            _dataAnalysisUi.OnEmbeddedHidden();
        }
        _selectedGroupGid = null;
        _syncshellSubPage = SyncshellHubSubPage.List;
        _communityTab = 0;
        _peopleSurfaceActive = false;
        _overviewFeedTab = 0;
        _communityCacheGid = null;
        _friendActivity.Invalidate();
        lock (_communityGate)
        {
            _communityMap.Clear();
            _communityLoadingMap.Clear();
            _communityFailedAt.Clear();
            _communityNoPage.Clear();
            _communityRefreshScheduled.Clear();
        }
        _communityLoadingVisuals.Clear();
        _communityMediaInitiallyPrepared.Clear();
        DisposeCommunityMediaPreloaders();
        _shellMediaCache.Clear();
        _shellMediaLoading.Clear();
        _profileViewerImages.Clear();
        _profileViewerKey = null;
        _lastDrawnLocation = null;
        _areaBoundShells = null;
        _areaBoundLoading = false;
        // New generation: in-flight completions land as stale and the freed flags let this profile request immediately.
        _discover.Reset();
        FlushHeroDescriptionEdit();
        _profileEditMode = false;
        _styleSeeded = false;
        _navBack.Clear();
        NotificationsOptionBlock.ResetCommunityMuteCache();
        _navForward.Clear();
        _viewingAnnouncementId = null;
        _announcementEditMode = false;
        _editorSeededId = long.MinValue;
        _editorBusy = false;
        _editorError = null;
        _sectionRailAnim = 0f;
        _heroEdit.AddingTag = false;
        ClearViewingFriend();
        DisposeEmbeddedAdminPanels();
        _communityPage.Reset();
        _blogComments.InvalidateAll();
        _communityEditSession.Reset();
        _communityEditSessionGid = null;
        _communityEditSessionGroup = null;
        _favoriteEntries = null;
        _favoritesLoading = false;
        _openChronicle = null;
        _pendingFriendTab = null;
        _chronicleViewsMarked.Clear();
        _galleryViewsMarked.Clear();
        _pendingEditEventId = null;
        _pendingEditOccurrence = null;
        _chatKeyWarnDismissed.Clear();
        _supporterStudio.ResetSessionState();
        _chronicleComposer.Reset();
        _myReportsView.Reset();
        SpheneUI.Fx.Reset();
        SpheneUI.Popups.ResetDropdowns();
        SpheneUI.Layout.ResetExpanders();
    }

    private void ClearViewingFriend()
    {
        _viewingFriend = null;
    }

    protected override void Dispose(bool disposing)
    {
        _gifPicker.Dispose();
        _stickerPicker.Dispose();
        DisposeCommunityMediaPreloaders();
        _settingsUi.SettingsPageChanged -= OnSettingsPageChanged;
        _modSharingUi.SubPageChanged -= OnModSharingPageChanged;
        _charaDataHubUi.SubPageChanged -= OnCharaDataPageChanged;
        _dataAnalysisUi.SubPageChanged -= OnDataAnalysisPageChanged;
        _statusDebugUi.SubPageChanged -= OnStatusDebugPageChanged;
        base.Dispose(disposing);
    }


    internal void OpenSupportReportDialog()
    {
        OpenSupportReportDialog(null, 0);
    }

    private void OpenSupportReportDialog(CrashArtifactInfo? crashArtifact, int additionalCrashCount)
    {
        _supportReportBusy = false;
        _supportReportSuccess = false;
        _supportReportReference = null;
        _supportReportError = null;
        _supportReportNote = string.Empty;
        _supportReportCrashArtifact = crashArtifact;
        _supportReportAdditionalCrashCount = additionalCrashCount;
        NavigateTo(new HubLocation(SpheneHubPage.SupportReport, null, null));
    }

    private void CloseSupportReportDialog()
    {
        _supportReportCrashArtifact = null;
        _supportReportAdditionalCrashCount = 0;
        if (_navBack.Count > 0)
        {
            NavigateBack();
        }
        else
        {
            NavigateTo(new HubLocation(SpheneHubPage.Home, null, null));
        }
    }

    /// <summary>Explicit user-consent support-report dialog - the first click explains the package, submission needs the separate confirm action.</summary>
    /// <summary>The support/crash report as a hub page: three-step explanation plus payload/privacy wording behind one expander.</summary>
    private void DrawSupportReportPage()
    {
        var theme = SpheneTheme.Current;
        var crashArtifact = _supportReportCrashArtifact;
        var isCrashReport = crashArtifact != null;

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        SpheneUI.Text.PageIntro(isCrashReport
            ? "Send the detected crash log plus the Sphene trace around it - privacy-redacted, you get a reference to quote."
            : "Send a small privacy-redacted diagnostics package so support can investigate - nothing public is posted.");

        if (crashArtifact != null)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            var crashSummary = string.IsNullOrWhiteSpace(crashArtifact.Summary)
                ? "The crash log was created by Dalamud's crash handler."
                : crashArtifact.Summary;
            SpheneUI.Layout.Callout(crashSummary, FontAwesomeIcon.Bug, SpheneUI.Colors.Warning, "Detected crash");
            SpheneUI.Text.MutedWrapped("Crash time: " + SpheneUI.Text.FormatDateTime(crashArtifact.CrashTimeUtc.ToLocalTime(), true)
                + " · " + crashArtifact.FileName
                + (string.IsNullOrWhiteSpace(crashArtifact.ExceptionCode) ? string.Empty : " · code " + crashArtifact.ExceptionCode));
            if (_supportReportAdditionalCrashCount > 0)
            {
                SpheneUI.Text.Muted("This is the newest of " + (_supportReportAdditionalCrashCount + 1) + " unreported crash logs. Older logs can be reviewed after this one.");
            }
        }

        // The exact payload wording stays behind the details expander.
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Section);
        SpheneUI.Layout.AccentCard(() =>
        {
            SupportReportStep(FontAwesomeIcon.BoxOpen,
                "We collect", isCrashReport
                    ? "the crash log and the Sphene events around it"
                    : "recent diagnostics events and connection state");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SupportReportStep(FontAwesomeIcon.UserSecret,
                "We redact", "names, UIDs, paths and secrets are pseudonymized before upload");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SupportReportStep(FontAwesomeIcon.Hashtag,
                "You get a reference", "a code staff can look up - nothing public is posted");
        }, accentColor: theme.AccentBlue, animatedBackdrop: false, id: "support-report-steps");

        var detailsOpen = SpheneUI.Layout.IsExpanderOpen("support-report-details");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (HubRow("sr-details", FontAwesomeIcon.InfoCircle, theme.AccentBlue,
                "What exactly is included",
                detailsOpen ? "less" : "more", SpheneUI.Colors.TextMuted))
        {
            SpheneUI.Layout.ToggleExpander("support-report-details");
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("support-report-details", "clickable");
#endif
        if (SpheneUI.Layout.BeginExpander("support-report-details"))
        {
            if (isCrashReport)
            {
                SpheneUI.Text.Wrapped("• The detected Dalamud crash log. Very large crash logs are bounded with the middle omitted; the memory dump (.dmp) is never uploaded.");
                SpheneUI.Text.Wrapped("• Sphene trace entries from the 10 minutes before the crash through shortly after it, plus Status Debug events, a curated noise-filtered stream of Sphene diagnostic entries at debug depth, and non-secret client diagnostic settings.");
                SpheneUI.Text.Wrapped("• Your optional short description below. Chat content, profile media, secret keys, tokens and mod files are not included.");
            }
            else
            {
                SpheneUI.Text.Wrapped("• Status Debug events at Debug level and above, with details and APPLY details included even if those display filters are off.");
                SpheneUI.Text.Wrapped("• A curated, noise-filtered stream of Sphene diagnostic entries at debug depth covering at most the last 60 minutes before sending, captured even when your visible log level is set higher.");
                SpheneUI.Text.Wrapped("• Sphene trace entries from the current session covering at most the last 60 minutes before sending, plus client version, server shard, connection state and non-secret diagnostic settings. Previous sessions are never included in manual reports.");
                SpheneUI.Text.Wrapped("• Your optional note below. Chat content, profile media, secret keys, tokens and mod files are not included.");
            }
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Colored("Privacy", SpheneUI.Colors.TextPrimary);
            SpheneUI.Text.Wrapped("Known UIDs, aliases, character and pair names, credentials and local user paths are pseudonymized or redacted on this client before upload. Staff see a reference code, not your account identity. The server keeps an internal account link only for abuse prevention and rate limiting.");
            SpheneUI.Layout.EndExpander();
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Section);
        if (_supportReportSuccess)
        {
            SpheneUI.Layout.Callout("Report sent successfully. Reference: " + (_supportReportReference ?? "unknown"),
                FontAwesomeIcon.Check, SpheneUI.Colors.Success);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            if (SpheneUI.Controls.PrimaryButton("Done##support-report-done", FontAwesomeIcon.Check))
            {
                CloseSupportReportDialog();
            }
#if SPHENE_UI_WORKBENCH
            WorkbenchLayoutProbeSink.ProbeCurrentItem("support-report-done", "clickable");
#endif
            ImGui.SameLine();
            if (SpheneUI.Controls.Button("Copy Reference##support-report-copy"))
            {
                ImGui.SetClipboardText(_supportReportReference ?? string.Empty);
            }
            return;
        }

        SpheneUI.Controls.InputTextMultiline("##support-report-note", ref _supportReportNote, 1000,
            new Vector2(-1f, 82f * SpheneUI.Scale),
            ImGuiInputTextFlags.None, preferredWidth: -1f);
        SpheneUI.Text.MutedWrapped(isCrashReport
            ? "Optional but very helpful: briefly describe what you were doing when the crash happened. Do not include passwords, secret keys or private chat content."
            : "Optional: describe what happened and when. Do not include passwords, secret keys or private chat content.");
        if (!string.IsNullOrWhiteSpace(_supportReportError))
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.ColoredWrapped("The report could not be sent: " + _supportReportError, SpheneUI.Colors.Danger);
        }
        if (!_apiController.IsConnected)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Muted("Connect to Sphene before sending a support report.");
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        if (SpheneUI.Controls.PrimaryButton(
                _supportReportBusy ? "Sending...##support-report-send" : (isCrashReport ? "Send Crash Report##support-report-send" : "Send Report##support-report-send"),
                FontAwesomeIcon.PaperPlane, enabled: !_supportReportBusy && _apiController.IsConnected))
        {
            _supportReportBusy = true;
            _supportReportError = null;
            var note = _supportReportNote;
            var submittedCrash = crashArtifact;
            _ = Task.Run(async () =>
            {
                var result = await _supportReportService.SubmitAsync(note, submittedCrash).ConfigureAwait(false);
                _supportReportBusy = false;
                if (result.Accepted)
                {
                    _supportReportSuccess = true;
                    _supportReportReference = result.ReferenceCode;
                    if (submittedCrash != null)
                    {
                        Mediator.Publish(new CrashReportSubmittedMessage(submittedCrash.Key));
                    }
                }
                else
                {
                    _supportReportError = result.Error ?? "unknown-error";
                }
            });
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("support-report-send", "clickable");
#endif
        ImGui.SameLine();
        if (!_supportReportBusy && SpheneUI.Controls.Button("Cancel##support-report-cancel"))
        {
            CloseSupportReportDialog();
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("support-report-cancel", "clickable");
#endif
        if (isCrashReport && !_supportReportBusy)
        {
            ImGui.SameLine();
            if (SpheneUI.Controls.SegmentButton("Don't ask again##support-report-dismiss-crash", FontAwesomeIcon.BellSlash))
            {
                Mediator.Publish(new CrashReportDismissedMessage(crashArtifact!.Key));
                CloseSupportReportDialog();
            }
            SpheneUI.AttachTooltip("Dismiss only this detected crash. Future new crash logs can still be reported.");
        }
    }

    private static void SupportReportStep(FontAwesomeIcon icon,
        string title, string description)
    {
        ImGui.AlignTextToFramePadding();
        SpheneUI.Icons.Icon(icon, SpheneUI.Palette.CrystalBlue);
        ImGui.SameLine();
        SpheneUI.Text.Colored(title, SpheneUI.Colors.TextPrimary);
        ImGui.SameLine();
        SpheneUI.Text.Muted("·  " + description);
    }

    private void DrawHubHeaderBand(Vector2 bandMin, float bandHeight, float railRightX, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var bandMax = new Vector2(windowPos.X + windowSize.X, bandMin.Y + bandHeight);
        var railBg = SpheneUI.Layout.NavRailBandColor();
        var railBgU32 = SpheneUI.ColorUtils.ToU32(railBg);

        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));

        ImGui.PushClipRect(windowPos, windowPos + windowSize, false);
        var windowRounding = ImGui.GetStyle().WindowRounding;
        drawList.AddRectFilled(bandMin, bandMax, railBgU32, windowRounding,
            ImDrawFlags.RoundCornersTop);
        DrawHeaderBackdrop(bandMin, bandMax, railRightX, railBg, profile);
        drawList.AddRectFilledMultiColor(
            new Vector2(bandMin.X, bandMax.Y - 1f), bandMax,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.05f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.45f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.45f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.05f)));
        ImGui.PopClipRect();

        var btnSize = HeaderActionButtonSize * scale;
        var btnY = bandMin.Y + (bandHeight - btnSize) * 0.5f;
        var actionsLeftX = HeaderActionsLeftEdge(bandMax.X, scale,
            _hubUpdateInfo?.IsUpdateAvailable == true ? 1 : 0);
        DrawHeaderProfileCard(bandMin, bandHeight, railRightX, profile, accent);
        DrawHeaderNavCluster(new Vector2(railRightX + 12f * scale, btnY),
            btnSize, actionsLeftX);
        DrawHeaderActionsZone(bandMin, bandHeight, bandMax);
    }

    /// <summary>The banner backdrop right of the rail edge inside the header band, shared by the open band and the collapsed strip.</summary>
    private void DrawHeaderBackdrop(Vector2 bandMin, Vector2 bandMax, float railRightX,
        Vector4 railBg, SpheneProfileData profile)
    {
        var backdrop = GetBannerTexture(profile) ?? GetAvatarTexture(profile);
        if (backdrop == null)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var windowMax = ImGui.GetWindowPos() + ImGui.GetWindowSize();
        var style = ImGui.GetStyle();
        var borderSize = MathF.Max(style.WindowBorderSize, 0f);
        var reachesBottom = bandMax.Y >= windowMax.Y - 1f;
        var imgMin = new Vector2(railRightX, bandMin.Y + borderSize);
        var imgMax = new Vector2(bandMax.X - borderSize,
            reachesBottom ? bandMax.Y - borderSize : bandMax.Y);
        var imgCorners = ImDrawFlags.RoundCornersTopRight;
        if (reachesBottom)
        {
            imgCorners |= ImDrawFlags.RoundCornersBottomRight;
        }
        var imgRounding = MathF.Max(0f, style.WindowRounding - borderSize);
        var railBgU32 = SpheneUI.ColorUtils.ToU32(railBg);

        SpheneUI.Media.ImageInRect(drawList, backdrop, imgMin, imgMax,
            ImageFit.Cover, new Vector4(1f, 1f, 1f, 0.85f),
            rounding: imgRounding, corners: imgCorners);
        // The blend overlay stops short of the rounded corner column or it would repaint the notch.
        var overlayMax = new Vector2(imgMax.X - imgRounding,
            reachesBottom ? imgMax.Y - imgRounding : imgMax.Y);
        drawList.AddRectFilledMultiColor(imgMin, overlayMax,
            railBgU32,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(railBg, 0.5f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(railBg, 0.5f)),
            railBgU32);

        if (imgRounding > 0f)
        {
            var edgeColor = SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(railBg, 0.5f));
            if (reachesBottom)
            {
                drawList.AddRectFilledMultiColor(
                    new Vector2(imgMin.X, overlayMax.Y),
                    new Vector2(overlayMax.X, imgMax.Y),
                    railBgU32, edgeColor, edgeColor, railBgU32);
            }
            drawList.AddRectFilled(new Vector2(overlayMax.X, imgMin.Y), imgMax,
                edgeColor, imgRounding, imgCorners);
        }
    }

    /// <summary>User identity card in the band's rail-colored left segment - avatar, name/status; clicking opens the profile page.</summary>
    private void DrawHeaderProfileCard(Vector2 bandMin, float bandHeight, float railRightX,
        SpheneProfileData profile, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var cardMin = new Vector2(bandMin.X + 4f * scale, bandMin.Y + 4f * scale);
        var cardMax = new Vector2(railRightX - 4f * scale, bandMin.Y + bandHeight - 4f * scale);
        var cardW = cardMax.X - cardMin.X;
        var cardH = cardMax.Y - cardMin.Y;
        var cardRadius = MathF.Max(0f, ImGui.GetStyle().WindowRounding - 4f * scale);

        ImGui.SetCursorScreenPos(cardMin);
        var clicked = ImGui.InvisibleButton("##hub-header-profile", new Vector2(cardW, cardH));
        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        if (clicked)
        {
            SetPage(SpheneHubPage.Profile);
        }

        var connected = _apiController.IsConnected;
        var paused = _apiController.IsConnectionPaused;
        var connColor = !connected ? SpheneUI.Palette.NetworkDisconnected
            : paused ? SpheneUI.Palette.NetworkWarning
            : SpheneUI.Palette.NetworkActive;
        var connText = !connected ? "Offline" : paused ? "Paused" : "Online";

        var statusLine = SpheneUI.Profile.StatusLineText(profile, out var statusColor);
        SpheneUI.Profile.IdentityCard(drawList, cardMin, cardMax, 6f * scale,
            new SpheneUI.Profile.IdentityContent(
                GetAvatarTexture(profile),
                SpheneUI.Profile.OwnName(_apiController.OwnDisplayName, _apiController.OwnAlias),
                SpheneUI.Colors.TextPrimary, statusLine, statusColor,
                connColor, connText, _apiController.OwnAlias, accent),
            hovered, cardRadius, ImDrawFlags.RoundCornersAll,
            " · open your profile page");
    }

    private static void DrawHeaderActionPlate(ImDrawListPtr drawList, Vector2 plateMin, Vector2 plateMax, float scale)
    {
        drawList.AddRectFilled(plateMin, plateMax,
            SpheneUI.ColorUtils.ToU32(new Vector4(0f, 0f, 0f, 0.45f)), 8f * scale);
        drawList.AddRect(plateMin, plateMax,
            SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.12f)), 8f * scale);
    }

    private void DrawHeaderNotificationButton(Vector2 pos, float btnSize)
    {
        var scale = SpheneUI.Scale;
        var pending = NotificationInbox.PendingCount(_notificationInbox, _pairManager);
        ImGui.SetCursorScreenPos(pos);
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Bell, btnSize, null, null, btnSize))
        {
            SpheneUI.Popups.ToggleFlyout("hub-inbox");
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("hub-notification-button", "clickable");
#endif
        SpheneUI.AttachTooltip(pending > 0
            ? $"{pending} pending item(s) - open inbox"
            : "Notifications");
        SpheneUI.Chrome.DrawTitleBarButtonBadge(ImGui.GetItemRectMin(), btnSize, pending, scale);

        // Flyout, not Dropdown - the band has no popup stack. ImGui::Begin would dereference a garbage PopupId (native crash).
        if (SpheneUI.Popups.BeginFlyout("hub-inbox", NotificationInbox.Width))
        {
            NotificationInbox.DrawPanel("hub-inbox", _notificationInbox, _pairManager,
                _apiController, Mediator, _spheneProfileManager);
            SpheneUI.Popups.EndFlyout();
        }
    }

    private void DrawCollapsedIdentityPlate(Vector2 plateMin, Vector2 plateMax,
        SpheneProfileData profile, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var avatarSize = HeaderActionButtonSize * scale;
        var avatarPos = new Vector2(plateMin.X + HeaderActionGroupPaddingX * scale,
            plateMin.Y + (plateMax.Y - plateMin.Y - avatarSize) * 0.5f);
        var bellPos = avatarPos + new Vector2(avatarSize + CollapsedIdentityActionGap * scale, 0f);
        var connected = _apiController.IsConnected;
        var paused = _apiController.IsConnectionPaused;
        var connColor = !connected ? SpheneUI.Palette.NetworkDisconnected
            : paused ? SpheneUI.Palette.NetworkWarning
            : SpheneUI.Palette.NetworkActive;
        var connText = !connected ? "Offline" : paused ? "Paused" : "Online";

        using var id = ImRaii.PushId("hub-collapsed-identity");
        ImGui.SetCursorScreenPos(avatarPos);
        var avatarClicked = ImGui.InvisibleButton("##avatar-expand", new Vector2(avatarSize, avatarSize));
        var avatarHovered = ImGui.IsItemHovered();
        if (avatarHovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            SpheneUI.AttachTooltip(connText + " · Expand");
        }
        if (avatarClicked)
        {
            SpheneUI.Chrome.ToggleFold(WindowName);
        }

        drawList.AddCircleFilled(avatarPos + new Vector2(avatarSize * 0.5f),
            avatarSize * 0.5f + 2f * scale,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.30f)), 0);
        ImGui.SetCursorScreenPos(avatarPos);
        SpheneUI.Media.Avatar(GetAvatarTexture(profile), avatarSize);
        SpheneUI.Media.PresenceDot(drawList, avatarPos, avatarSize, connColor);
        DrawHeaderNotificationButton(bellPos, avatarSize);
    }

    private void DrawHeaderActionsZone(Vector2 bandMin, float bandHeight, Vector2 bandMax)
    {
        var scale = SpheneUI.Scale;
        var btnSize = HeaderActionButtonSize * scale;
        var outerMargin = HeaderActionsOuterMargin * scale;
        var utilityGap = HeaderUtilityActionGap * scale;
        var controlGap = HeaderControlActionGap * scale;
        var groupPaddingX = HeaderActionGroupPaddingX * scale;
        var groupPaddingY = HeaderActionGroupPaddingY * scale;
        var groupGap = HeaderActionGroupGap * scale;
        var closeX = bandMax.X - outerMargin - btnSize;
        var foldX = closeX - controlGap - btnSize;
        var burgerX = foldX - controlGap - btnSize;
        var btnY = bandMin.Y + (bandHeight - btnSize) * 0.5f;

        var controlPlateMin = new Vector2(burgerX - groupPaddingX, btnY - groupPaddingY);
        var controlPlateMax = new Vector2(closeX + btnSize + groupPaddingX,
            btnY + btnSize + groupPaddingY);
        var utilityPlateMaxX = controlPlateMin.X - groupGap;
        var bellX = utilityPlateMaxX - groupPaddingX - btnSize;
        var spheneX = bellX - utilityGap - btnSize;
        var patreonX = spheneX - utilityGap - btnSize;
        var discordX = patreonX - utilityGap - btnSize;
        var updateAvailable = _hubUpdateInfo?.IsUpdateAvailable == true;
        var updateX = discordX - utilityGap - btnSize;
        var utilityPlateMin = new Vector2(
            (updateAvailable ? updateX : discordX) - groupPaddingX, btnY - groupPaddingY);
        var utilityPlateMax = new Vector2(utilityPlateMaxX, btnY + btnSize + groupPaddingY);

        var headerDl = ImGui.GetWindowDrawList();
        DrawHeaderActionPlate(headerDl, utilityPlateMin, utilityPlateMax, scale);
        DrawHeaderActionPlate(headerDl, controlPlateMin, controlPlateMax, scale);

        if (updateAvailable)
        {
            var updMin = new Vector2(updateX, btnY);
            ImGui.SetCursorScreenPos(updMin);
            var updClicked = ImGui.InvisibleButton("##hub-update", new Vector2(btnSize));
            var updHover = ImGui.IsItemHovered();
            if (updHover)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            SpheneUI.AttachTooltip(
                $"Update available: {_hubUpdateInfo!.LatestVersion} - open the updater");
#if SPHENE_UI_WORKBENCH
            WorkbenchLayoutProbeSink.ProbeCurrentItem("hub-update-button", "clickable");
#endif
            // Ghost like its neighbors - the update glyph glows only while hovered.
            var green = ImGuiColors.HealerGreen;
            using (SpheneUI.Icons.PushFont())
            {
                var glyph = FontAwesomeIcon.Download.ToIconString();
                var glyphSize = ImGui.CalcTextSize(glyph);
                var glyphPos = updMin + (new Vector2(btnSize) - glyphSize) * 0.5f;
                if (updHover)
                {
                    SpheneUI.Icons.AddGlyphGlow(headerDl, glyphPos, glyph, green, 0.55f);
                }
                headerDl.AddText(glyphPos, SpheneUI.ColorUtils.ToU32(green), glyph);
            }
            if (updClicked)
            {
                Mediator.Publish(new UiToggleMessage(typeof(UpdateNotificationUi)));
            }
            SpheneUI.Chrome.DrawTitleBarButtonBadge(updMin, btnSize, 1, scale);
        }

        ImGui.SetCursorScreenPos(new Vector2(discordX, btnY));
        if (SpheneBrandIcons.IconButton(SpheneBrandIcons.Brand.Discord, "hub-discord",
                btnSize, tooltip: "Open the Sphene Discord community"))
        {
            Util.OpenLink("https://discord.gg/GbnwsP2XsF");
        }
        ImGui.SetCursorScreenPos(new Vector2(patreonX, btnY));
        if (SpheneBrandIcons.OutlinedIconButton(SpheneBrandIcons.Brand.Patreon, "hub-patreon",
                btnSize, Vector4.One, tooltip: "Supporter perks unlock via Patreon - see what it gets you"))
        {
            _supporterStudio.OpenUnlockWindow();
        }
        ImGui.SetCursorScreenPos(new Vector2(spheneX, btnY));
        if (SpheneBrandIcons.IconButton(SpheneBrandIcons.Brand.Sphene, "hub-sphene",
                btnSize, tint: Vector4.One, tooltip: "Open sphene.online"))
        {
            Util.OpenLink("https://sphene.online");
        }

        DrawHeaderNotificationButton(new Vector2(bellX, btnY), btnSize);

        ImGui.SetCursorScreenPos(new Vector2(burgerX, btnY));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Cog, btnSize, null, null, btnSize))
        {
            SpheneUI.Popups.ToggleFlyout("hub-settings-menu");
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("hub-settings-button", "clickable");
#endif
        SpheneUI.AttachTooltip("Settings");

        if (SpheneUI.Popups.BeginFlyout("hub-settings-menu", 232f * scale))
        {
            var menuW = ImGui.GetContentRegionAvail().X;
            SpheneUI.Text.SectionHeader("Settings");
            if (SpheneUI.Controls.SegmentButton("Open Settings###hub-menu-settings",
                    FontAwesomeIcon.Cog, size: new Vector2(menuW, 0f)))
            {
                SetPage(SpheneHubPage.Settings);
                SpheneUI.Popups.CloseFlyout("hub-settings-menu");
            }
            SpheneUI.Layout.Separator();
            var reopenOnStart = _configService.Current.ReopenSpheneHubOnStartup;
            if (SpheneUI.Controls.Toggle("Reopen Hub on startup###hub-menu-reopen",
                    ref reopenOnStart, icon: FontAwesomeIcon.Redo))
            {
                _configService.Current.ReopenSpheneHubOnStartup = reopenOnStart;
                _configService.Save();
            }
            SpheneUI.Popups.EndFlyout();
        }

        var folded = SpheneUI.Chrome.FoldCollapsed(WindowName);
        ImGui.SetCursorScreenPos(new Vector2(foldX, btnY));
        if (SpheneUI.Icons.Button(
                folded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronUp,
                btnSize, null, null, btnSize))
        {
            SpheneUI.Chrome.ToggleFold(WindowName);
        }
        SpheneUI.AttachTooltip(folded ? "Expand" : "Collapse");

        if (ShowCloseButton)
        {
            ImGui.SetCursorScreenPos(new Vector2(closeX, btnY));
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Times, btnSize, null, null, btnSize))
            {
                IsOpen = false;
            }
            SpheneUI.AttachTooltip("Close");
        }
    }

    /// <summary>The folded strip: avatar and notification access left, fold and close right.</summary>
    protected override void DrawCollapsedContent()
    {
        var scale = SpheneUI.Scale;
        var theme = SpheneTheme.Current;
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        var accent = profile.ProfileTheme.Value.AccentColor(theme.AccentCyan);
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var bandH = CollapsedStripHeight;
        var drawList = ImGui.GetWindowDrawList();
        var btnSize = HeaderActionButtonSize * scale;
        var btnY = windowPos.Y + (bandH - btnSize) * 0.5f;
        var outerMargin = HeaderActionsOuterMargin * scale;
        var controlGap = HeaderControlActionGap * scale;
        var groupPaddingX = HeaderActionGroupPaddingX * scale;
        var groupPaddingY = HeaderActionGroupPaddingY * scale;
        var closeX = windowPos.X + windowSize.X - outerMargin - btnSize;
        var foldX = ShowCloseButton ? closeX - controlGap - btnSize : closeX;
        var controlLeftX = ShowCloseButton ? foldX : closeX;
        var controlPlateMin = new Vector2(controlLeftX - groupPaddingX, btnY - groupPaddingY);
        var controlPlateMax = new Vector2(closeX + btnSize + groupPaddingX,
            btnY + btnSize + groupPaddingY);
        var identityPlateMin = new Vector2(windowPos.X + groupPaddingX, controlPlateMin.Y);
        var identityPlateMax = new Vector2(identityPlateMin.X + CollapsedIdentityPlateWidth * scale,
            controlPlateMax.Y);

        ImGui.PushClipRect(windowPos, windowPos + windowSize, false);
        var bandMax = windowPos + windowSize;
        var railBg = SpheneUI.Layout.NavRailBandColor();
        drawList.AddRectFilled(windowPos, bandMax,
            SpheneUI.ColorUtils.ToU32(railBg),
            ImGui.GetStyle().WindowRounding, ImDrawFlags.RoundCornersAll);

        DrawHeaderBackdrop(windowPos, bandMax, identityPlateMax.X, railBg, profile);
        var seamInset = ImGui.GetStyle().WindowRounding;
        drawList.AddRectFilledMultiColor(
            new Vector2(windowPos.X + seamInset, bandMax.Y - 1f),
            new Vector2(bandMax.X - seamInset, bandMax.Y),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.05f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.45f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.45f)),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(accent, 0.05f)));

        DrawHeaderActionPlate(drawList, identityPlateMin, identityPlateMax, scale);
        DrawHeaderActionPlate(drawList, controlPlateMin, controlPlateMax, scale);
        DrawCollapsedIdentityPlate(identityPlateMin, identityPlateMax, profile, accent);

        var folded = SpheneUI.Chrome.FoldCollapsed(WindowName);
        ImGui.SetCursorScreenPos(new Vector2(foldX, btnY));
        if (SpheneUI.Icons.Button(
                folded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronUp,
                btnSize, null, null, btnSize))
        {
            SpheneUI.Chrome.ToggleFold(WindowName);
        }
        SpheneUI.AttachTooltip(folded ? "Expand" : "Collapse");

        if (ShowCloseButton)
        {
            ImGui.SetCursorScreenPos(new Vector2(closeX, btnY));
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Times, btnSize, null, null, btnSize))
            {
                IsOpen = false;
            }
            SpheneUI.AttachTooltip("Close");
        }
        ImGui.PopClipRect();
    }

    /// <summary>Back/forward buttons plus the breadcrumb pill, anchored right of the profile zone's content edge.</summary>
    private void DrawHeaderNavCluster(Vector2 pos, float btnSize, float rightLimitX)
    {
        var scale = SpheneUI.Scale;
        ImGui.SetCursorScreenPos(pos);
        if (SpheneUI.Icons.Button(FontAwesomeIcon.ArrowLeft, btnSize, null, null, btnSize,
                enabled: _navBack.Count > 0))
        {
            NavigateBack();
        }
        SpheneUI.AttachTooltip("Back");

        ImGui.SetCursorScreenPos(pos + new Vector2(btnSize + 4f * scale, 0f));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.ArrowRight, btnSize, null, null, btnSize,
                enabled: _navForward.Count > 0))
        {
            NavigateForward();
        }
        SpheneUI.AttachTooltip("Forward");

        ImGui.SetCursorScreenPos(pos + new Vector2(btnSize * 2f + 8f * scale, 0f));
        using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(
                   CurrentLocation.Page == SpheneHubPage.Home))
        {
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Home, btnSize, null, null, btnSize))
            {
                NavigateTo(new HubLocation(SpheneHubPage.Home, null, null));
            }
        }
        SpheneUI.AttachTooltip("Home");

        var pillH = 26f * scale;
        var crumbX = pos.X + btnSize * 3f + 8f * scale + 10f * scale;
        DrawBreadcrumbPill(new Vector2(crumbX, pos.Y + (btnSize - pillH) * 0.5f),
            MathF.Max(0f, rightLimitX - crumbX - 8f * scale));
    }

    /// <summary>The current location as a pill ("Page > detail"); the parent segment navigates one level up.</summary>
    private void DrawBreadcrumbPill(Vector2 pillMin, float maxWidth)
    {
        string? parentLabel = null;
        var parentTarget = default(HubLocation);
        var currentLabel = PageCrumbLabel(_activePage);
        if (_activePage == SpheneHubPage.ProfileStyle)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Profile);
            parentTarget = new HubLocation(SpheneHubPage.Profile, null, null);
        }
        else if (_activePage == SpheneHubPage.Friends && _viewingFriend != null)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Friends);
            parentTarget = new HubLocation(SpheneHubPage.Friends, null, null);
            currentLabel = _viewingFriend.UserData.AliasOrUID;
        }
        else if (_activePage == SpheneHubPage.Syncshells && GetSelectedGroup() is { } group)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Syncshells);
            parentTarget = new HubLocation(SpheneHubPage.Syncshells, null, null);
            currentLabel = group.GroupAliasOrGID;
        }
        else if (_activePage == SpheneHubPage.News
                 && (_viewingAnnouncementId != null || _announcementEditMode))
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.News);
            parentTarget = new HubLocation(SpheneHubPage.News, null, null);
            currentLabel = _announcementEditMode ? "Editor" : "Article";
        }
        else if (_activePage == SpheneHubPage.Settings)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Settings);
            parentTarget = new HubLocation(SpheneHubPage.Settings, null, null, (int)SettingsUi.SettingsPage.Home);
            currentLabel = _settingsUi.ActiveCrumbLabel;
        }
        else if (_activePage == SpheneHubPage.Supporter
            && _settingsUi.ActiveSettingsPageValue is SettingsUi.SettingsPage.SupporterNameplate
                or SettingsUi.SettingsPage.SupporterListRow)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Supporter);
            parentTarget = new HubLocation(SpheneHubPage.Supporter, null, null, (int)SettingsUi.SettingsPage.Supporter);
            currentLabel = _settingsUi.ActiveCrumbLabel;
        }
        else if (_activePage == SpheneHubPage.ModSharing)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.ModSharing);
            parentTarget = new HubLocation(SpheneHubPage.ModSharing, null, null, (int)ModSharingUi.ModSharingPage.Send);
            currentLabel = _modSharingUi.ActiveCrumbLabel;
        }
        else if (_activePage == SpheneHubPage.CharacterData)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.CharacterData);
            parentTarget = new HubLocation(SpheneHubPage.CharacterData, null, null, (int)CharaDataHubUi.CharaDataPage.GposeTogether);
            currentLabel = _charaDataHubUi.ActiveCrumbLabel;
        }
        else if (_activePage == SpheneHubPage.DataAnalysis)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.DataAnalysis);
            parentTarget = new HubLocation(SpheneHubPage.DataAnalysis, null, null, (int)DataAnalysisUi.DataAnalysisPage.Overview);
            currentLabel = _dataAnalysisUi.ActiveCrumbLabel;
        }
        else if (_activePage == SpheneHubPage.Debug)
        {
            parentLabel = PageCrumbLabel(SpheneHubPage.Debug);
            parentTarget = new HubLocation(SpheneHubPage.Debug, null, null, (int)StatusDebugUi.StatusDebugPage.Summary);
            currentLabel = _statusDebugUi.ActiveCrumbLabel;
        }

        SpheneUI.Chrome.CrumbPill(pillMin, maxWidth, parentLabel, currentLabel,
            parentLabel != null ? () => NavigateTo(parentTarget) : null);
    }

    private static string PageCrumbLabel(SpheneHubPage page) => page switch
    {
        SpheneHubPage.Profile => "My Profile",
        SpheneHubPage.Friends => "Friends",
        SpheneHubPage.Syncshells => "Syncshells",
        SpheneHubPage.CharacterData => "Character Data Legacy",
        SpheneHubPage.DataAnalysis => "Character Data",
        SpheneHubPage.ModSharing => "Mod Sharing",
        SpheneHubPage.Settings => "Settings",
        SpheneHubPage.Debug => "Debug",
        SpheneHubPage.Supporter => "Supporter",
        SpheneHubPage.ProfileStyle => "Style",
        SpheneHubPage.News => "News",
        SpheneHubPage.SupportReport => "Support Report",
        SpheneHubPage.MyReports => "My Reports",
        _ => "Hub",
    };

    private IDalamudTextureWrap? GetAvatarTexture(SpheneProfileData profile)
    {
        var data = profile.ImageData.Value;
        return data.Length == 0 ? null : SpheneUI.Media.Texture(AvatarKey, data);
    }

    private IDalamudTextureWrap? GetBannerTexture(SpheneProfileData profile)
    {
        var data = profile.BannerImageData.Value;
        return data.Length == 0 ? null : SpheneUI.Media.Texture(BannerKey, data);
    }

    /// <summary>Content-aware texture lookup - the media cache swaps on changed bytes.</summary>
    private static IDalamudTextureWrap? GetFriendTexture(string key, byte[] data)
        => data.Length == 0 ? null : SpheneUI.Media.Texture(key, data);

    private static SpheneUI.Media.AnimatedImage? GetFriendRowImage(string uid, byte[] data)
        => data.Length == 0 ? null : SpheneUI.Media.Animated($"friendrow:{uid}", data);

    private static IDalamudTextureWrap? FriendListAvatar(string uid, SpheneProfileData profile)
    {
        var data = profile.ImageData.Value;
        return data.Length == 0 ? null : SpheneUI.Media.Texture($"hubfriend-list:{uid}", data);
    }

    /// <summary>Home world of an online pair; empty while the remote character is not spawned.</summary>
    private static string FriendWorldName(Pair pair) => pair.HomeWorldName;

    private string OwnHeroName()
    {
        var playerName = _dalamudUtilService.GetPlayerName();
        var hasPlayerName = !string.IsNullOrEmpty(playerName)
            && !string.Equals(playerName, "--", StringComparison.Ordinal);
        return !string.IsNullOrWhiteSpace(_apiController.OwnDisplayName)
            ? _apiController.OwnDisplayName
            : !string.IsNullOrWhiteSpace(_apiController.OwnAlias)
                ? _apiController.OwnAlias
                : hasPlayerName ? playerName! : "--";
    }

    private string OwnHeroSubtitle()
    {
        return !string.IsNullOrWhiteSpace(_apiController.OwnAlias)
            ? "@" + _apiController.OwnAlias
            : "--";
    }

    /// <summary>Start page: own community profile hero followed by the editor.</summary>
    /// <summary>Fixed chrome of My Profile - hero banner plus the Profile/Gallery/Blog tab strip, drawn in the fixed zone.</summary>
    private void DrawProfileChrome(Vector4 accent,
        SpheneUI.Profile.HeroHost heroHost)
    {
        var theme = SpheneTheme.Current;
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        var renderProfile = EffectiveProfilePreview(profile);
        var pfpWrap = _profileAvatarBytes != null
            ? GetFriendTexture("hub:profile-draft:avatar", _profileAvatarBytes)
            : GetAvatarTexture(profile);
        var bannerWrap = _profileBannerBytes != null
            ? GetFriendTexture("hub:profile-draft:banner", _profileBannerBytes)
            : GetBannerTexture(profile);
        var profileTheme = renderProfile.ProfileTheme.Value;

        var displayName = OwnHeroName();
        if (_profileNameSet)
        {
            var playerName = _dalamudUtilService.GetPlayerName();
            var hasPlayerName = !string.IsNullOrEmpty(playerName)
                && !string.Equals(playerName, "--", StringComparison.Ordinal);
            displayName = !string.IsNullOrWhiteSpace(_profileName) ? _profileName!
                : !string.IsNullOrWhiteSpace(_apiController.OwnAlias) ? _apiController.OwnAlias
                : hasPlayerName ? playerName! : "--";
        }
        var heroSubtitle = _profileAliasSet
            ? (string.IsNullOrWhiteSpace(_profileAlias) ? "--" : "@" + _profileAlias)
            : OwnHeroSubtitle();
        var stagedIsNsfw = renderProfile.IsNSFW;

        _heroEdit.Enabled = _profileEditMode;
        _heroEdit.OnAvatarClicked = () => PickAndCropImage(PhotoStudioTarget.ProfileAvatar);
        _heroEdit.OnBannerClicked = () => PickAndCropImage(PhotoStudioTarget.ProfileBanner);
        _heroEdit.OnStatusCommitted = v => StageProfilePatch(
            new UserProfileDto(new UserData(_apiController.UID), Disabled: false,
                IsNSFW: null, ProfilePictureBase64: null, Description: null, StatusMessage: v));
        _heroEdit.OnDescriptionCommitted = v => StageProfilePatch(
            new UserProfileDto(new UserData(_apiController.UID), Disabled: false,
                IsNSFW: null, ProfilePictureBase64: null, Description: v));
        _heroEdit.OnTagsCommitted = v => StageProfilePatch(
            new UserProfileDto(new UserData(_apiController.UID), Disabled: false,
                IsNSFW: null, ProfilePictureBase64: null, Description: null, Tags: v));
        _heroEdit.OnNsfwToggled = v => StageProfilePatch(
            new UserProfileDto(new UserData(_apiController.UID), Disabled: false,
                IsNSFW: v, ProfilePictureBase64: null, Description: null));
        _heroEdit.DisplayNameMaxLength = Constants.DisplayNameMaxLength;
        _heroEdit.HandleMaxLength = Constants.AliasMaxLength;
        _heroEdit.OnDisplayNameCommitted = v =>
        {
            var normalized = v.Trim();
            var committedName = _apiController.OwnDisplayName ?? string.Empty;
            _profileNameSet = !string.Equals(normalized, committedName, StringComparison.Ordinal);
            _profileName = normalized.Length == 0 ? null : normalized;
            _heroEdit.Feedback = normalized.Length == 0
                ? "Display name cleared · pending apply."
                : "Display name staged · pending apply.";
            _heroEdit.FeedbackColor = SpheneUI.Palette.Success;
        };
        var renameAt = _apiController.AliasChangeAvailableAt;
        var renameLocked = renameAt.HasValue && renameAt.Value > DateTime.UtcNow;
        _heroEdit.HandleLocked = renameLocked;
        _heroEdit.HandleHint = renameLocked
            ? $"Renames possible once every {Constants.AliasRenameCooldownDays} days · next rename {renameAt!.Value.ToLocalTime():g}."
            : $"Handle · used for pair requests and profile lookup. Click to rename (once every {Constants.AliasRenameCooldownDays} days).";
        _heroEdit.OnHandleCommitted = string.IsNullOrWhiteSpace(_apiController.OwnAlias)
            ? null
            : v =>
            {
                var trimmed = v.Trim();
                _profileAliasSet = !string.Equals(trimmed, _apiController.OwnAlias ?? string.Empty, StringComparison.Ordinal);
                _profileAlias = trimmed;
                _heroEdit.Feedback = "Handle staged · pending apply.";
                _heroEdit.FeedbackColor = SpheneUI.Palette.Success;
            };
        _heroEdit.DisplayNameCurrent = _profileNameSet ? _profileName : _apiController.OwnDisplayName;
        _heroEdit.HandleCurrent = _profileAliasSet ? _profileAlias : _apiController.OwnAlias;
        _editProfileUi.CommitOverride = StageProfilePatch;
        _heroEdit.HandleConfirmDetail =
            $"Handles identify you for pair requests and profile lookup · renaming starts the {Constants.AliasRenameCooldownDays}-day cooldown.";

        var heroActions = new List<SpheneUI.Profile.HeroAction>
        {
            new(FontAwesomeIcon.Swatchbook, "Style",
                "Accent, banner gradient and list row effects · opens the style page",
                () => NavigateTo(new HubLocation(SpheneHubPage.ProfileStyle, null, null))),
        };
        heroActions.Add(new SpheneUI.Profile.HeroAction(
            _profileEditMode ? FontAwesomeIcon.Check : FontAwesomeIcon.Pen,
            _profileEditMode ? "Done" : "Edit",
            _profileEditMode
                ? "Finish editing your profile"
                : "Edit your profile · click avatar/banner to change, edit status, tags and description inline",
            () =>
            {
                if (_profileEditMode)
                {
                    FlushHeroDescriptionEdit();
                }
                _profileEditMode = !_profileEditMode;
                _heroEdit.AddingTag = false;
                _heroEdit.EditingDisplayName = false;
                _heroEdit.EditingHandle = false;
                if (_profileEditMode)
                {
                    SeedHeroEditBuffers(profile);
                }
                else
                {
                    _styleSeeded = false;
                }
            },
            Tint: _profileEditMode ? SpheneUI.Palette.Success : null));

        SpheneUI.Profile.Hero(displayName, heroSubtitle, renderProfile,
            pfpWrap, bannerWrap, profileTheme, accent, theme.AccentBlue,
            isNsfw: stagedIsNsfw, watermark: SpheneBrandIcons.SpheneLogo(),
            actions: heroActions,
            drawStats: renderProfile.FollowerCount is { } selfFollowers
                ? _ => DrawFollowStats(selfFollowers, renderProfile.FollowingCount ?? 0)
                : null,
            edit: _heroEdit, host: heroHost);

        // Sub-pages: Profile / Gallery / Blog with the aether-trace strip + slide-in ease.
        _profileTabItems.Clear();
        _profileTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.IdCard, "Profile"));
        _profileTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.Images, "Gallery"));
        _profileTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.FeatherAlt, "Chronicles"));
        _profilePageTab = Math.Clamp(_profilePageTab, 0, _profileTabItems.Count - 1);
        var stripMin = ImGui.GetCursorScreenPos();
        var stripRight = stripMin.X + ImGui.GetContentRegionAvail().X;
        var clickedTab = SpheneUI.Controls.TabBar("##profile-tabs", _profileTabItems,
            _profilePageTab, accent);
        if (clickedTab >= 0 && clickedTab != _profilePageTab)
        {
            FlushHeroDescriptionEdit();
            _profilePageTab = clickedTab;
            _profileTabSwitchT = 0f;
            CloseEmbeddedViewers();
        }
        DrawProfileVisibilityStrip(stripMin, stripRight, renderProfile);
    }

    /// <summary>Scrollable body of My Profile - active tab content plus unsaved-changes toast and image viewer overlay.</summary>
    private void DrawProfilePage(Vector4 accent)
    {
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        var renderProfile = EffectiveProfilePreview(profile);
        _profileTabSwitchT = MathF.Min(1f, _profileTabSwitchT + ImGui.GetIO().DeltaTime / 0.16f);
        var tabEase = 1f - MathF.Pow(1f - _profileTabSwitchT, 3f);
        var tabIndent = (1f - tabEase) * 14f * SpheneUI.Scale;
        if (tabIndent > 0.01f)
        {
            ImGui.Indent(tabIndent);
        }
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.35f + 0.65f * tabEase);
        switch (_profilePageTab)
        {
            case 1:
                DrawOwnProfileGallery(accent);
                break;
            case 2:
                DrawOwnProfileBlog(accent);
                break;
            default:
                if (_profileEditMode)
                {
                    DrawProfileAboutMe(renderProfile, accent, canEdit: true);
                    _editProfileUi.DrawEmbedded(renderProfile);
                }
                else
                {
                    DrawOwnProfileOverview(renderProfile, accent);
                }
                break;
        }
        ImGui.PopStyleVar();
        if (tabIndent > 0.01f)
        {
            ImGui.Unindent(tabIndent);
        }

        var toastPos = ImGui.GetWindowPos();
        var toastSize = ImGui.GetWindowSize();
        _profileToast.DrawWithDetails(ProfileDraftDirty(), "You have unsaved profile changes",
            ProfileDraftToastDetails(),
            toastPos.X + toastSize.X * 0.5f,
            toastPos.Y + toastSize.Y - 6f * SpheneUI.Scale,
            MathF.Min(toastSize.X - 48f * SpheneUI.Scale, 680f * SpheneUI.Scale),
            new UnsavedChangesToast.Button("Reset", FontAwesomeIcon.Undo,
                SpheneUI.Colors.Accent, true,
                "Drop the staged changes.", ResetProfileEdits),
            new UnsavedChangesToast.Button("Apply", FontAwesomeIcon.Check,
                SpheneUI.Palette.LuminousGold, true,
                "Publish the staged profile changes.", () => _ = ApplyProfileDraftAsync(),
                Solid: true));

        DrawProfileViewerOverlay();
    }

    /// <summary>Profile with staged patch fields applied so pending edits preview before Apply.</summary>
    private SpheneProfileData EffectiveProfilePreview(SpheneProfileData profile)
    {
        var p = _profilePatch;
        if (p == null)
        {
            return profile;
        }
        return profile with
        {
            IsNSFW = p.IsNSFW ?? profile.IsNSFW,
            Description = p.Description ?? profile.Description,
            StatusMessage = p.StatusMessage ?? profile.StatusMessage,
            Tags = p.Tags ?? profile.Tags,
            Theme = p.Theme ?? profile.Theme,
            Visibility = p.Visibility ?? profile.Visibility,
            Links = p.Links ?? profile.Links,
            Base64RowImage = p.RowImageBase64 ?? profile.Base64RowImage,
            PublicProfile = p.PublicProfile ?? profile.PublicProfile,
            Audience = p.Audience ?? profile.Audience,
        };
    }

    private static void DrawOwnProfileLinks(SpheneProfileData profile, Vector4 accent)
    {
        var links = profile.Links?.Where(l => !string.IsNullOrWhiteSpace(l.Url)).ToList();
        if (links == null || links.Count == 0)
        {
            return;
        }
        SyncshellCommunityView.Widget("profile-links", "Links",
            FontAwesomeIcon.Link, links.Count, accent, () =>
            {
                SpheneUI.Layout.CardGrid(links, 170f * SpheneUI.Scale, (link, i) =>
                    SyncshellCommunityView.DrawLinkCard(link.Label, link.Url, link.Icon, accent, i));
            });
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    /// <summary>Own Profile overview - recent Chronicles, recent photos, links.</summary>
    private void DrawOwnProfileOverview(SpheneProfileData renderProfile, Vector4 accent)
    {
        var me = new UserData(_apiController.UID);
        var extras = _spheneProfileManager.GetProfileExtras(me);
        void DrawChronicles()
        {
            DrawChroniclePreviewSection(extras, accent, isOwn: true,
                () => NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null,
                    SubPage: 2)),
                id => NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null,
                    SubPage: 2, ChroniclePostId: id)));
        }
        if (HasVisibleBio(renderProfile))
        {
            using var cols = SpheneUI.Layout.BeginCardColumns("##own-overview-cols", 2);
            if (cols.Success)
            {
                ImGui.TableSetupColumn("chronicles", ImGuiTableColumnFlags.WidthStretch, 1.5f);
                ImGui.TableSetupColumn("aboutme", ImGuiTableColumnFlags.WidthStretch, 1f);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                DrawChronicles();
                ImGui.TableSetColumnIndex(1);
                DrawProfileAboutMe(renderProfile, accent, canEdit: true);
            }
        }
        else
        {
            DrawChronicles();
        }
        DrawPhotoPreviewSection(extras, _apiController.UID, $"own:{me.UID}",
            accent, isOwn: true,
            () => NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null,
                SubPage: 1)));
        DrawOwnProfileLinks(renderProfile, accent);
        SpheneUI.Controls.HelpText(
            "This is how your profile looks to others · hit Edit in the banner to restyle it, or add photos and Chronicles on the other tabs.");
    }

    /// <summary>(flag, label) pairs for the audience-controlled profile sections.</summary>
    private static readonly (ProfileVisibility Flag, string Label)[]
        ProfileAudienceSections =
    [
        (ProfileVisibility.HideProfilePicture, "profile picture"),
        (ProfileVisibility.HideBanner, "banner"),
        (ProfileVisibility.HideDescription, "about me"),
        (ProfileVisibility.HideStatusMessage, "status"),
        (ProfileVisibility.HideTags, "tags"),
        (ProfileVisibility.HideGallery, "gallery"),
        (ProfileVisibility.HideBlog, "chronicles"),
        (ProfileVisibility.HideLinks, "links"),
    ];

    private static string AudienceSummary(SpheneProfileData profile,
        bool listingSupported)
    {
        List<string> everyone = [], friends = [], onlyMe = [];
        foreach (var (flag, label) in ProfileAudienceSections)
        {
            switch (ProfileAudience.GetTier(profile.Visibility,
                profile.Audience, flag))
            {
                case ProfileAudienceTier.Everyone:
                    everyone.Add(label);
                    break;
                case ProfileAudienceTier.Private:
                    onlyMe.Add(label);
                    break;
                default:
                    friends.Add(label);
                    break;
            }
        }
        static string Join(List<string> labels) => labels.Count switch
        {
            0 => "nothing",
            <= 4 => string.Join(", ", labels),
            _ => string.Join(", ", labels.Take(3)) + $" +{labels.Count - 3} more",
        };
        if (listingSupported && profile.PublicProfile)
        {
            return $"Strangers see {Join(everyone)} · friends additionally " +
                $"{Join(friends)} · only you see {Join(onlyMe)}.";
        }
        return $"Friends see {Join(everyone.Concat(friends).ToList())} · " +
            $"only you see {Join(onlyMe)}." +
            (listingSupported ? " Not listed for strangers." : "");
    }

    /// <summary>
    /// Visibility controls docked at the tab strip's right edge:
    /// a Public/Private pill staging the listing flip plus a gear for the per-section audience flyout.
    /// </summary>
    private void DrawProfileVisibilityStrip(Vector2 stripMin, float stripRight,
        SpheneProfileData profile)
    {
        if (!_apiController.ServerInfo.PublicProfilesEnabled)
        {
            return;
        }
        var scale = SpheneUI.Scale;
        var listed = profile.PublicProfile;
        var stripH = ImGui.GetFrameHeight() + 8f * scale;
        var restore = ImGui.GetCursorScreenPos();
        var gap = 6f * scale;
        var gearSize = stripH - 6f * scale;
        var pillText = listed ? "Public" : "Private";
        var pillW = SpheneUI.Layout.BadgeWidth(pillText);
        var pillH = SpheneUI.Layout.BadgeHeight;

        ImGui.SetCursorScreenPos(new Vector2(
            stripRight - gearSize - gap - pillW,
            stripMin.Y + (stripH - pillH) * 0.5f));
        SpheneUI.Layout.Badge(pillText,
            listed ? SpheneUI.Palette.NetworkActive : SpheneUI.Colors.TextMuted);
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("profile-visibility-pill",
            "clickable");
#endif
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            SpheneUI.AttachTooltip((listed
                ? "Listed in the Community Hub · strangers reach the Everyone sections. Click to go private."
                : "Only friends can reach this profile. Click to list it publicly.")
                + "--SEP--" + AudienceSummary(profile,
                    _apiController.ServerInfo.PublicProfilesEnabled));
        }
        if (ImGui.IsItemClicked())
        {
            StageProfilePatch(new UserProfileDto(new UserData(_apiController.UID),
                Disabled: false, IsNSFW: null, ProfilePictureBase64: null,
                Description: null, PublicProfile: !listed));
        }

        ImGui.SetCursorScreenPos(new Vector2(stripRight - gearSize,
            stripMin.Y + (stripH - gearSize) * 0.5f));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.SlidersH, gearSize,
                null, null, gearSize))
        {
            SpheneUI.Popups.ToggleFlyout("profile-visibility");
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("profile-visibility-settings",
            "clickable");
#endif
        SpheneUI.AttachTooltip("Per-section visibility");

        if (SpheneUI.Popups.BeginFlyout("profile-visibility",
                VisibilityFlyoutWidth()))
        {
            SpheneUI.Text.SectionHeader("Profile visibility");
            SpheneUI.Text.MutedWrapped(listed
                ? "Listed in the Community Hub · strangers reach the Everyone sections."
                : "Not listed · only paired friends reach this profile.");
            SpheneUI.Layout.Separator();
            _editProfileUi.DrawAudienceRows(profile);
            SpheneUI.Layout.Separator();
            SpheneUI.Text.MutedWrapped(
                "Everyone = any signed-in user · Friends = pairs only · Only me = hidden.");
            SpheneUI.Popups.EndFlyout();
        }
        ImGui.SetCursorScreenPos(restore);
    }

    /// <summary>Flyout width fitting the longest section label plus the 3-option segment bar.</summary>
    private static float VisibilityFlyoutWidth()
    {
        var barW = SpheneUI.Controls.SegmentedWidth(
            EditProfileUi.AudienceTierLabels);
        var labelW = ImGui.CalcTextSize("Status message").X;
        return barW + labelW + 40f * SpheneUI.Scale;
    }

    private static bool HasVisibleBio(SpheneProfileData? profile)
    {
        var bio = profile?.Description;
        return !string.IsNullOrWhiteSpace(bio)
            && !string.Equals(bio, SpheneProfileManager.NoDescriptionPlaceholder,
                StringComparison.Ordinal);
    }

    /// <summary>About-me card - bio as markdown; in edit mode it hosts the bio input itself.</summary>
    private void DrawProfileAboutMe(SpheneProfileData? profile, Vector4 accent,
        bool canEdit)
    {
        var bio = profile?.Description;
        var hasBio = !string.IsNullOrWhiteSpace(bio)
            && !string.Equals(bio, SpheneProfileManager.NoDescriptionPlaceholder,
                StringComparison.Ordinal);
        var editing = canEdit && _profileEditMode && profile is { IsFlagged: false };
        if (!hasBio && !editing)
        {
            return;
        }
        var actions = canEdit && !_profileEditMode && profile is { IsFlagged: false }
            ? new (FontAwesomeIcon, string, Action)?[]
            { (FontAwesomeIcon.Pen, "Edit your bio", EnterProfileEditMode) }
            : [];
        SyncshellCommunityView.Widget("profile-about-me", "About me",
            FontAwesomeIcon.User, null, accent, () =>
            {
                if (editing)
                {
                    // Every keystroke stages the draft - the unsaved-changes toast appears while editing
                    // and its Apply replaces the Done flow.
                    var edit = _heroEdit;
                    if (edit.EmojiQueue.ConsumeRefocus())
                    {
                        ImGui.SetKeyboardFocusHere();
                    }
                    var scale = SpheneUI.Scale;
                    var emojiHook = SpheneUI.EmojiPickerHook;
                    var availW = ImGui.GetContentRegionAvail().X;
                    var descW = availW - (emojiHook != null
                        ? ImGui.GetFrameHeight() + 4f * scale : 0f);
                    var descBuf = edit.DescriptionBuffer;
                    var bioEdited = SpheneUI.Controls.InputTextMultiline("##profile-bio-edit",
                        ref descBuf, 2000,
                        new Vector2(descW, ImGui.GetTextLineHeight() * 5f + 8f * scale),
                        ImGuiInputTextFlags.CallbackAlways,
                        Helpers.Emoji.EmojiEditQueue.OnCallback, ref edit.EmojiQueue);
                    if (emojiHook != null)
                    {
                        ImGui.SameLine(0f, 4f * scale);
                        emojiHook.TriggerButton("profile-bio-emoji",
                            edit.EmojiQueue.Enqueue);
                    }
                    if (descBuf.Length == 0 && !ImGui.IsItemActive())
                    {
                        ImGui.GetWindowDrawList().AddText(ImGui.GetItemRectMin()
                                + ImGui.GetStyle().FramePadding + new Vector2(1f, 1f),
                            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted),
                            "Your bio · tell others about yourself...");
                    }
                    edit.DescriptionBuffer = descBuf;
                    if (bioEdited || ImGui.IsItemDeactivatedAfterEdit())
                    {
                        edit.OnDescriptionCommitted?.Invoke(descBuf.Trim());
                    }
                }
                else if (hasBio)
                {
                    MarkdownRenderer.RenderMarkdown(bio!);
                }
            }, null, actions);
    }

    /// <summary>Up to two recent Chronicles as compact nav rows landing on the full tab.</summary>
    private static void DrawChroniclePreviewSection(UserProfileExtrasDto? extras,
        Vector4 accent, bool isOwn, Action onViewAll, Action<long> onOpenPost)
    {
        var blog = extras?.Blog;
        if (!isOwn && extras != null && blog is not { Count: > 0 })
        {
            return;
        }
        SyncshellCommunityView.Widget("profile-recent-chronicles",
            "Recent Chronicles", FontAwesomeIcon.FeatherAlt, null, accent, () =>
            {
                if (extras == null)
                {
                    SpheneUI.Fx.SkeletonLine();
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    SpheneUI.Fx.SkeletonLine(0.6f);
                }
                else if (blog is not { Count: > 0 })
                {
                    SpheneUI.Text.MutedWrapped(
                        "No Chronicles yet · the first entry could be a story hook or just a hello.");
                }
                else
                {
                    var shown = Math.Min(2, blog.Count);
                    for (var i = 0; i < shown; i++)
                    {
                        if (i > 0)
                        {
                            SpheneUI.Layout.Separator();
                        }
                        var post = blog[i];
                        var title = string.IsNullOrWhiteSpace(post.Title)
                            ? "Untitled Chronicle"
                            : post.Title;
                        SpheneUI.Rows.Nav(title,
                            SpheneUI.Text.FormatDate(post.CreatedAt),
                            () => onOpenPost(post.Id), FontAwesomeIcon.FeatherAlt);
                    }
                }
            }, null,
            (FontAwesomeIcon.ArrowRight, "View all Chronicles", onViewAll));
    }

    /// <summary>Up to three recent photos; click opens the shared viewer on the full gallery at the clicked index.</summary>
    private void DrawPhotoPreviewSection(UserProfileExtrasDto? extras,
        string gridGid, string ownerKey, Vector4 accent, bool isOwn,
        Action onViewAll)
    {
        var gallery = extras?.Gallery;
        if (!isOwn && extras != null && gallery is not { Count: > 0 })
        {
            return;
        }
        SyncshellCommunityView.Widget("profile-recent-photos", "Recent photos",
            FontAwesomeIcon.Images, null, accent, () =>
            {
                if (extras == null)
                {
                    SpheneUI.Fx.SkeletonLine(1f, 88f * SpheneUI.Scale);
                }
                else if (gallery is not { Count: > 0 })
                {
                    SpheneUI.Text.MutedWrapped(
                        "No photos yet · venue shots, glamours or event posters make a profile come alive.");
                }
                else
                {
                    var top = gallery.OrderByDescending(g => g.CreatedAt)
                        .Take(3).ToList();
                    ToViewerImages(top, _overviewGridScratch, ownerKey);
                    SyncshellCommunityView.DrawGalleryGrid(_overviewGridScratch,
                        "hubov:", gridGid, onClick: i =>
                        {
                            var img = top[i];
                            ToViewerImages(gallery, _overviewViewerScratch,
                                ownerKey);
                            var idx = gallery.FindIndex(g => g.Id == img.Id);
                            OpenProfileViewer(_overviewViewerScratch,
                                Math.Max(0, idx), ownerKey);
                        });
                }
            }, null,
            (FontAwesomeIcon.ArrowRight, "Open gallery", onViewAll));
    }

    private void EnterProfileEditMode()
    {
        _profileEditMode = true;
        _heroEdit.AddingTag = false;
        _heroEdit.EditingDisplayName = false;
        _heroEdit.EditingHandle = false;
        SeedHeroEditBuffers(_spheneProfileManager.GetSpheneProfile(
            new UserData(_apiController.UID)));
    }

    /// <summary>
    /// Commits the bio buffer on every path that stops drawing the input - Done, tab switch,
    /// navigation. IsItemDeactivatedAfterEdit cannot fire for a widget that is no longer drawn.
    /// </summary>
    private void FlushHeroDescriptionEdit()
    {
        if (!_profileEditMode) return;
        _heroEdit.OnDescriptionCommitted?.Invoke(_heroEdit.DescriptionBuffer.Trim());
    }

    private void SeedStyleBuffers(SpheneProfileTheme theme)
    {
        _styleBaseTheme = theme;
        _styleUseAccent = theme.Accent.HasValue;
        _styleUseTop = theme.BannerTop.HasValue;
        _styleUseBottom = theme.BannerBottom.HasValue;
        _styleTopOver = theme.BannerTopOver;
        _styleBottomOver = theme.BannerBottomOver;
        if (theme.Accent.HasValue) _styleAccent = SpheneProfileTheme.ToVector4(theme.Accent.Value);
        if (theme.BannerTop.HasValue) _styleTop = SpheneProfileTheme.ToVector4(theme.BannerTop.Value);
        if (theme.BannerBottom.HasValue) _styleBottom = SpheneProfileTheme.ToVector4(theme.BannerBottom.Value);
    }

    /// <summary>Style buffers projected as a live-preview theme; fields the editor no longer owns ride through so saving cannot wipe them.</summary>
    private SpheneProfileTheme PreviewStyleTheme() => _styleBaseTheme with
    {
        Accent = _styleUseAccent ? SpheneProfileTheme.FromVector4(_styleAccent) : null,
        BannerTop = _styleUseTop ? SpheneProfileTheme.FromVector4(_styleTop) : null,
        BannerBottom = _styleUseBottom ? SpheneProfileTheme.FromVector4(_styleBottom) : null,
        BannerTopOver = _styleTopOver,
        BannerBottomOver = _styleBottomOver,
    };

    /// <summary>Style page - tab strip + live preview pinned under the header, settings cards scroll; Save/Reset persist and return.</summary>
    /// <summary>Scrollable body of the style editor - staged-theme cards plus the unsaved-changes toast.</summary>
    private void DrawStylePage(Vector4 pageAccent)
    {
        var accent = PreviewStyleTheme().AccentColor(pageAccent);
        SpheneUI.Layout.SectionCard(() =>
        {
            SpheneUI.Profile.ThemeColorRow("Custom accent color",
                ref _styleUseAccent, ref _styleAccent);
            SpheneUI.Profile.ThemeColorRow("Custom banner top color",
                ref _styleUseTop, ref _styleTop);
            if (_styleUseTop)
            {
                SpheneUI.Controls.Toggle("Over banner image##topover", ref _styleTopOver,
                    indented: true);
                SpheneUI.AttachTooltip("Blend the top color over your banner image instead of replacing it");
            }
            SpheneUI.Profile.ThemeColorRow("Custom banner bottom color",
                ref _styleUseBottom, ref _styleBottom);
            if (_styleUseBottom)
            {
                SpheneUI.Controls.Toggle("Over banner image##bottomover",
                    ref _styleBottomOver, indented: true);
                SpheneUI.AttachTooltip("Blend the bottom color over your banner image instead of replacing it");
            }
        }, "Appearance", accent,
            "Colors and banner blending your profile card shows to you and paired users.",
            icon: FontAwesomeIcon.Palette);

        var toastPos = ImGui.GetWindowPos();
        var toastSize = ImGui.GetWindowSize();
        _profileToast.DrawWithDetails(ProfileDraftDirty(), "You have unsaved profile changes",
            ProfileDraftToastDetails(),
            toastPos.X + toastSize.X * 0.5f,
            toastPos.Y + toastSize.Y - 6f * SpheneUI.Scale,
            MathF.Min(toastSize.X - 48f * SpheneUI.Scale, 680f * SpheneUI.Scale),
            new UnsavedChangesToast.Button("Reset", FontAwesomeIcon.Undo,
                SpheneUI.Colors.Accent, true,
                "Drop the staged changes.", ResetProfileEdits),
            new UnsavedChangesToast.Button("Apply", FontAwesomeIcon.Check,
                SpheneUI.Palette.LuminousGold, true,
                "Publish the staged profile changes.", () => _ = ApplyProfileDraftAsync(),
                Solid: true));
    }

    /// <summary>Fixed chrome of the style editor - preview tab strip with Save/Reset plus the live preview.</summary>
    private void DrawStyleChrome(Vector4 pageAccent)
    {
        var scale = SpheneUI.Scale;
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        var previewProfile = EffectiveProfilePreview(profile);
        if (!_styleSeeded)
        {
            SeedStyleBuffers(profile.ProfileTheme.Value);
            _styleSeeded = true;
        }
        var displayName = OwnHeroName();

        var previewTheme = PreviewStyleTheme();

        var pfpWrap = _profileAvatarBytes != null
            ? GetFriendTexture("hub:profile-draft:avatar", _profileAvatarBytes)
            : GetAvatarTexture(previewProfile);
        var bannerWrap = _profileBannerBytes != null
            ? GetFriendTexture("hub:profile-draft:banner", _profileBannerBytes)
            : GetBannerTexture(previewProfile);

        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var actionWidth = SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.Save, "Save style")
            + SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.Undo, "Reset") + spacing;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX()
            + MathF.Max(0f, ImGui.GetContentRegionAvail().X - actionWidth));
        if (SpheneUI.Controls.PrimaryButton("Save style", FontAwesomeIcon.Save))
        {
            var theme = PreviewStyleTheme();
            _ = _apiController.UserSetProfile(new UserProfileDto(new UserData(_apiController.UID),
                Disabled: false, IsNSFW: null, ProfilePictureBase64: null, Description: null,
                Theme: theme.Serialize()));
            _styleSeeded = false;
            LeaveStylePage();
        }
        ImGui.SameLine();
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Undo, "Reset"))
        {
            _ = _apiController.UserSetProfile(new UserProfileDto(new UserData(_apiController.UID),
                Disabled: false, IsNSFW: null, ProfilePictureBase64: null, Description: null,
                Theme: ""));
            _styleSeeded = false;
            LeaveStylePage();
        }
        // The complete profile surface live-bound to the unsaved buffers, bounded to the preview column.
        var previewMin = ImGui.GetCursorScreenPos();
        SpheneUI.Profile.Hero(displayName, OwnHeroSubtitle(), previewProfile,
            pfpWrap, bannerWrap, previewTheme,
            pageAccent, SpheneTheme.Current.AccentBlue,
            isNsfw: previewProfile.IsNSFW, watermark: SpheneBrandIcons.SpheneLogo(),
            host: new SpheneUI.Profile.HeroHost(previewMin,
                previewMin + new Vector2(ImGui.GetContentRegionAvail().X, 0f)));
        ImGui.Dummy(new Vector2(0f, 8f * scale));
    }

    private void LeaveStylePage()
    {
        if (_navBack.Count > 0)
        {
            NavigateBack();
        }
        else
        {
            SetPage(SpheneHubPage.Profile);
        }
    }

    private void SeedHeroEditBuffers(SpheneProfileData profile)
    {
        _heroEdit.StatusBuffer = _profilePatch?.StatusMessage ?? profile.StatusMessage ?? string.Empty;
        var stagedDesc = _profilePatch?.Description;
        _heroEdit.DescriptionBuffer = stagedDesc != null ? stagedDesc
            : string.Equals(profile.Description, SpheneProfileManager.NoDescriptionPlaceholder,
                StringComparison.Ordinal)
                ? string.Empty
                : profile.Description;
        _heroEdit.DisplayNameBuffer = _profileNameSet ? _profileName ?? string.Empty
            : _apiController.OwnDisplayName ?? string.Empty;
        _heroEdit.HandleBuffer = _profileAliasSet ? _profileAlias ?? string.Empty
            : _apiController.OwnAlias ?? string.Empty;
        _heroEdit.EditingDisplayName = false;
        _heroEdit.EditingHandle = false;
        _heroEdit.AddingTag = false;
        _heroEdit.NewTagBuffer = string.Empty;
        _heroEdit.TagInputFocusPending = false;
        _heroEdit.Feedback = null;
    }

    /// <summary>Stages a UserProfileDto patch - nothing reaches the server until the toast's Apply flushes one UserSetProfile.</summary>
    private void StageProfilePatch(UserProfileDto patch)
    {
        _profilePatch = _profilePatch == null ? patch : _profilePatch with
        {
            IsNSFW = patch.IsNSFW ?? _profilePatch.IsNSFW,
            ProfilePictureBase64 = patch.ProfilePictureBase64 ?? _profilePatch.ProfilePictureBase64,
            Description = patch.Description ?? _profilePatch.Description,
            StatusMessage = patch.StatusMessage ?? _profilePatch.StatusMessage,
            Tags = patch.Tags ?? _profilePatch.Tags,
            BannerImageBase64 = patch.BannerImageBase64 ?? _profilePatch.BannerImageBase64,
            Theme = patch.Theme ?? _profilePatch.Theme,
            Visibility = patch.Visibility ?? _profilePatch.Visibility,
            RowImageBase64 = patch.RowImageBase64 ?? _profilePatch.RowImageBase64,
            Links = patch.Links ?? _profilePatch.Links,
            PublicProfile = patch.PublicProfile ?? _profilePatch.PublicProfile,
            Audience = patch.Audience ?? _profilePatch.Audience,
        };
        PruneNoOpProfilePatch();
    }

    /// <summary>Complete-value fields must not keep the draft alive when returned to committed state.</summary>
    private void PruneNoOpProfilePatch()
    {
        if (_profilePatch is not { } patch) return;
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        static bool TextSame(string? a, string? b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
        static bool LinksSame(List<UserProfileLinkDto>? a, List<UserProfileLinkDto>? b)
            => a == null ? b == null : b != null && a.SequenceEqual(b);
        var committedDescription = string.Equals(profile.Description, SpheneProfileManager.NoDescriptionPlaceholder, StringComparison.Ordinal)
            ? string.Empty : profile.Description;
        var pruned = patch with
        {
            IsNSFW = patch.IsNSFW == profile.IsNSFW ? null : patch.IsNSFW,
            ProfilePictureBase64 = patch.ProfilePictureBase64 != null && TextSame(patch.ProfilePictureBase64, profile.Base64ProfilePicture) ? null : patch.ProfilePictureBase64,
            Description = patch.Description != null && TextSame(patch.Description, committedDescription) ? null : patch.Description,
            StatusMessage = patch.StatusMessage != null && TextSame(patch.StatusMessage, profile.StatusMessage) ? null : patch.StatusMessage,
            Tags = patch.Tags != null && TextSame(patch.Tags, profile.Tags) ? null : patch.Tags,
            BannerImageBase64 = patch.BannerImageBase64 != null && TextSame(patch.BannerImageBase64, profile.Base64BannerImage) ? null : patch.BannerImageBase64,
            Theme = patch.Theme != null && TextSame(patch.Theme, profile.Theme) ? null : patch.Theme,
            Visibility = patch.Visibility == profile.Visibility ? null : patch.Visibility,
            RowImageBase64 = patch.RowImageBase64 != null && TextSame(patch.RowImageBase64, profile.Base64RowImage) ? null : patch.RowImageBase64,
            Links = patch.Links != null && LinksSame(patch.Links, profile.Links) ? null : patch.Links,
            PublicProfile = patch.PublicProfile == profile.PublicProfile ? null : patch.PublicProfile,
            Audience = patch.Audience == profile.Audience ? null : patch.Audience,
        };
        _profilePatch = ProfilePatchEmpty(pruned) ? null : pruned;
    }

    private static bool ProfilePatchEmpty(UserProfileDto patch)
        => patch.IsNSFW == null
            && patch.ProfilePictureBase64 == null
            && patch.Description == null
            && patch.StatusMessage == null
            && patch.Tags == null
            && patch.BannerImageBase64 == null
            && patch.Theme == null
            && patch.Visibility == null
            && patch.RowImageBase64 == null
            && patch.Links == null
            && patch.PublicProfile == null
            && patch.Audience == null;

    private bool ProfileDraftDirty()
        => _profilePatch != null || _profileNameSet || _profileAliasSet;

    /// <summary>Drops every staged change and resets the edit buffers to committed state.</summary>
    private void ResetProfileEdits()
    {
        ClearProfileDraftState();
        SeedHeroEditBuffers(_spheneProfileManager.GetSpheneProfile(
            new UserData(_apiController.UID)));
        _editProfileUi.ResetDraftState();
    }

    /// <summary>Clears only the draft - Apply uses this after publishing.</summary>
    private void ClearProfileDraftState()
    {
        _profilePatch = null;
        _profileNameSet = false;
        _profileName = null;
        _profileAliasSet = false;
        _profileAlias = null;
        _profileAvatarBytes = null;
        _profileBannerBytes = null;
        SpheneUI.Media.Evict("hub:profile-draft:avatar");
        SpheneUI.Media.Evict("hub:profile-draft:banner");
    }

    private IReadOnlyList<string> ProfileDraftToastDetails()
    {
        var details = new List<string>(3);
        if (_profileNameSet)
        {
            details.Add(string.IsNullOrWhiteSpace(_profileName)
                ? "Display name will be removed."
                : "Display name changed.");
        }
        if (_profileAliasSet)
        {
            details.Add($"Handle will change to \"@{_profileAlias}\".");
        }
        var privacyChanges = StagedPrivacyChangeCount();
        if (privacyChanges > 0)
        {
            details.Add(privacyChanges == 1
                ? "1 privacy setting changed."
                : $"{privacyChanges} privacy settings changed.");
        }
        return details;
    }

    private int StagedPrivacyChangeCount()
    {
        if (_profilePatch is not { } patch) return 0;
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));
        var count = 0;
        // A tier change can move both masks at once - count changed sections, not changed bits.
        if (patch.Visibility != null || patch.Audience != null)
        {
            count += ProfileAudience.TierChangeCount(profile.Visibility,
                profile.Audience, patch.Visibility ?? profile.Visibility,
                patch.Audience ?? profile.Audience);
        }
        if (patch.PublicProfile is bool publicProfile
            && publicProfile != profile.PublicProfile)
        {
            count++;
        }
        return count;
    }

    /// <summary>
    /// Commits staged edits: alias rename and display name via their endpoints, then one merged UserSetProfile;
    /// a failed rename keeps the draft.
    /// </summary>
    private async Task ApplyProfileDraftAsync()
    {
        try
        {
            if (_profileAliasSet && !string.IsNullOrWhiteSpace(_profileAlias))
            {
                var result = await _apiController.UserRenameAlias(_profileAlias)
                    .ConfigureAwait(false);
                if (result != SetAliasResult.Success)
                {
                    _heroEdit.Feedback = result switch
                    {
                        SetAliasResult.Taken => "This alias is already taken.",
                        SetAliasResult.Cooldown => $"Renames are limited to once every {Constants.AliasRenameCooldownDays} days.",
                        _ => "Invalid alias · use 5-15 characters: letters, digits, . _ -",
                    };
                    _heroEdit.FeedbackColor = SpheneUI.Colors.Danger;
                    return;
                }
            }
            if (_profileNameSet)
            {
                await _apiController.UserSetDisplayName(_profileName).ConfigureAwait(false);
            }
            if (_profilePatch != null)
            {
                if (_profilePatch.ProfilePictureBase64 is { Length: > 0 })
                {
                    // The server derives the media hash from the base64 - only the
                    // bytes must reach community/media so discovery rows resolve.
                    await _communityMedia.UploadBase64ImageAsync(
                        _profilePatch.ProfilePictureBase64, "image/png").ConfigureAwait(false);
                }
                await _apiController.UserSetProfile(_profilePatch).ConfigureAwait(false);
            }
            ClearProfileDraftState();
            // Apply is the Done flow - a published draft leaves edit mode.
            _profileEditMode = false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply staged profile edits");
        }
    }

    /// <summary>Opens the photo studio for avatar/banner - the render uploads as the profile image.</summary>
    private void PickAndCropImage(PhotoStudioTarget target)
    {
        Mediator.Publish(new OpenPhotoStudioMessage(null, target, prepared =>
        {
            var isAvatar = target == PhotoStudioTarget.ProfileAvatar;
            StageProfilePatch(new UserProfileDto(
                new UserData(_apiController.UID), Disabled: false, IsNSFW: null,
                ProfilePictureBase64: isAvatar ? prepared.Base64 : null,
                Description: null,
                BannerImageBase64: isAvatar ? null : prepared.Base64));
            if (isAvatar)
            {
                _profileAvatarBytes = prepared.Bytes;
            }
            else
            {
                _profileBannerBytes = prepared.Bytes;
            }
        }));
    }

    /// <summary>Friends list of paired users; selecting one shows their themed profile inline.</summary>
    /// <summary>Landing page: banner hero, live stats, quick access into every section, community/news area and the supporter promo.</summary>
    private static float RailFooterHeight => 58f * SpheneUI.Scale;

    private void DrawHomePage(Vector4 accent)
    {
        var profile = _spheneProfileManager.GetSpheneProfile(new UserData(_apiController.UID));

        SpheneUI.Layout.RegisterPageHelp("home", HomeHelpContent);
        DrawHomeHero(profile, accent);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.CardGap);

        using (var cols = SpheneUI.Layout.BeginCardColumns("##home-cols", 2))
        {
            if (cols.Success)
            {
                ImGui.TableSetupColumn("main", ImGuiTableColumnFlags.WidthStretch, 1.6f);
                ImGui.TableSetupColumn("side", ImGuiTableColumnFlags.WidthStretch, 1f);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                DrawHomeFeedCard(accent);
                ImGui.TableSetColumnIndex(1);
                DrawHomeGlanceCard(accent);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.CardGap);
                DrawHomeDiscoverCard(accent);
            }
        }
    }

    /// <summary>Consolidated "Overview" card - online friends, joined shells, pending items and news status as clickable deep-link rows.</summary>
    private void DrawHomeGlanceCard(Vector4 accent)
    {
        var online = 0;
        foreach (var p in _pairManager.DirectPairs)
        {
            if (p.IsOnline) online++;
        }
        var shells = _pairManager.GroupPairs.Keys.Count;
        var pending = NotificationInbox.PendingCount(_notificationInbox, _pairManager);

        _announcements.EnsureRequested();
        var announcements = _announcements.Items;
        var updatePending = false;
        foreach (var inboxItem in _notificationInbox.GetItems())
        {
            if (inboxItem.Kind == InboxKind.Update)
            {
                updatePending = true;
                break;
            }
        }
        var newsValue = updatePending
            ? "Update!"
            : _announcements.IsLoading
                ? "..."
                : _apiController.IsConnected ? announcements.Count.ToString() : "-";
        var newsTint = updatePending ? SpheneUI.Palette.NetworkActive : SpheneUI.Palette.SpheneGold;

        SpheneUI.Layout.SectionCard(() =>
        {
            DrawGlanceRow("friends", FontAwesomeIcon.UserFriends,
                SpheneUI.Palette.SpheneViolet, "Friends online", online.ToString(),
                () => SetPage(SpheneHubPage.Friends));
            DrawGlanceRow("syncshells", FontAwesomeIcon.Users,
                SpheneUI.Palette.CrystalBlue, "Syncshells", shells.ToString(),
                () => SetPage(SpheneHubPage.Syncshells));
            DrawGlanceRow("pending", FontAwesomeIcon.Clock,
                SpheneUI.Palette.NetworkWarning, "Pending", pending.ToString(),
                () => SpheneUI.Popups.ToggleFlyout("hub-inbox"));
            DrawGlanceRow("news", FontAwesomeIcon.Bullhorn, newsTint,
                "News & Updates", newsValue, () => SetPage(SpheneHubPage.News));

        }, title: "Overview", icon: FontAwesomeIcon.ChartBar, accentColor: accent);
    }

    private static void DrawGlanceRow(string key, FontAwesomeIcon icon, Vector4 tint,
        string label, string value, Action onClick)
    {
        var scale = SpheneUI.Scale;
        var w = ImGui.GetContentRegionAvail().X;
        var plate = 24f * scale;
        var rowH = plate + 6f * scale;
        ImGui.PushID("home-glance-" + key);
        var clicked = ImGui.InvisibleButton("##row", new Vector2(w, rowH));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.PopID();
        if (clicked)
        {
            onClick();
        }
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        var dl = ImGui.GetWindowDrawList();
        if (hovered)
        {
            dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(tint, 0.08f)), SpheneUI.Metrics.ButtonRadius);
        }
        var cy = min.Y + rowH * 0.5f;
        SpheneUI.Layout.SlotIcon(dl, new Vector2(min.X, cy - plate * 0.5f), plate,
            icon, SpheneUI.ColorUtils.WithAlpha(tint, hovered ? 1f : 0.8f));
        var textX = min.X + plate + SpheneUI.Spacing.Row.Scaled;
        dl.AddText(new Vector2(textX, cy - ImGui.GetTextLineHeight() * 0.5f),
            SpheneUI.ColorUtils.ToU32(
                hovered ? SpheneUI.Colors.TextPrimary : SpheneUI.Colors.TextMuted), label);
        var valueW = ImGui.CalcTextSize(value).X;
        dl.AddText(new Vector2(max.X - valueW, cy - ImGui.GetTextLineHeight() * 0.5f),
            SpheneUI.ColorUtils.ToU32(
                hovered ? tint : SpheneUI.Colors.TextPrimary), value);
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("home-glance-" + key, "clickable");
#endif
    }

    /// <summary>
    /// Community activity feed - latest 10 rows in an internal scroll viewport above a "Community overview" footer link;
    /// rows deep-link into owning shells.
    /// </summary>
    private void DrawHomeFeedCard(Vector4 accent)
    {
        _communityFeed.EnsureRequested();
        (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] feedActions =
        [
            (FontAwesomeIcon.ArrowRight, "Open the full community overview",
                () => NavigateTo(new HubLocation(SpheneHubPage.Community, null, null,
                    SubPage: 0))),
            (_communityFeed.IsLoading ? FontAwesomeIcon.Spinner : FontAwesomeIcon.SyncAlt,
                "Refresh feed",
                () =>
                {
                    if (!_communityFeed.IsLoading)
                    {
                        _ = _communityFeed.Refresh();
                    }
                })
        ];
        SpheneUI.Layout.SectionCard(() =>
        {
            var items = _communityFeed.Items;
            if (_communityFeed.IsLoading && items.Count == 0)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
            }
            else if (items.Count == 0 && _communityFeed.RefreshFailed)
            {
                // First-page outage - an honest error state with manual retry instead of a misleading empty card.
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                    "Couldn't load the feed",
                    "The community feed could not be reached - it retries on its own, or try again now.",
                    "Retry",
                    () => _ = _communityFeed.Refresh(),
                    FontAwesomeIcon.SyncAlt, accent);
            }
            else if (items.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper,
                    "Nothing new yet",
                    "News, events and photos from your joined and followed syncshells land here.",
                    "Discover communities",
                    () => SetPage(SpheneHubPage.Syncshells),
                    FontAwesomeIcon.Compass, accent);
            }
            else
            {
                // The inner viewport fills to the page bottom like the community overview's stream - scrolling happens inside the card.
                // The reserve is the card's bottom padding plus two ItemSpacing: one hair above the baseline,
                // one trailing spacing ImGui counts after the last widget (unreserved = phantom scroll range).
                var footerReserve = SpheneUI.Spacing.CardPadding.Scaled
                    + ImGui.GetStyle().ItemSpacing.Y * 2f;
                var feedH = SpheneUI.Layout.FillToViewBottomHeight(footerReserve);
                if (SpheneUI.Layout.BeginScrollArea("home-feed-scroll",
                        new Vector2(0f, feedH), contentPadding: Vector2.Zero))
                {
                    var shown = 0;
                    var any = false;
                    foreach (var raw in items)
                    {
                        // Activity-on-your-content rows live in the Activity tab, never in a feed.
                        if (raw.Kind is SyncshellFeedItemKind.Comment
                            or SyncshellFeedItemKind.Reaction or SyncshellFeedItemKind.Rsvp)
                        {
                            continue;
                        }
                        if (shown >= 10) break;
                        if (any)
                        {
                            SpheneUI.Layout.ItemSeparator();
                        }
                        var item = _publicProfiles.RedactIfNsfw(raw);
                        if (FeedItemRow.Draw($"feed-{item.Kind}-{item.Id}-{item.ActorUid}", item, "hub:",
                                fallbackAccent: accent, onActorClick: NavigateToAuthor,
                                profileFor: ProfileForUid, shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                        {
                            NavigateFeedItem(item);
                        }
                        shown++;
                        any = true;
                    }
                    if (any)
                    {
                        SpheneUI.Layout.ItemSeparator();
                    }
                    if (SpheneUI.Text.Link("More →", accent))
                    {
                        NavigateTo(new HubLocation(SpheneHubPage.Community, null, null,
                            SubPage: 0));
                    }
                    SpheneUI.AttachTooltip("Open the full community overview");
                }
                SpheneUI.Layout.EndScrollArea(scrollHints: false);
            }
        }, title: "Community feed", icon: FontAwesomeIcon.Newspaper,
            accentColor: accent, actions: feedActions);
        // No trailing space after a fill-height card - it would leak phantom page scroll.
    }

    /// <summary>
    /// Deep-link routing for feed rows: section-tagged rows land on the owning shell's community tab;
    /// chronicle rows route via the TARGET owner's profile.
    /// </summary>
    private bool IsCommunityMember(string gid)
        => _pairManager.GroupPairs.Keys.Any(group => string.Equals(group.Group.GID, gid, StringComparison.Ordinal));

    private void MarkChronicleViewed(string ownerUid, long postId)
    {
        if (string.Equals(ownerUid, _apiController.UID, StringComparison.Ordinal)) return;
        if (!_chronicleViewsMarked.Add(ownerUid + ":" + postId)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.UserMarkBlogPostViewed(postId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to mark chronicle {Id} viewed", postId);
            }
        });
    }

    private void OpenFeedComments(SyncshellCommunityFeedItemDto item) => NavigateFeedItem(item, openDiscussion: true);

    private void NavigateFeedItem(SyncshellCommunityFeedItemDto item, bool openDiscussion = false)
    {
        if (item.Section != null && !string.IsNullOrEmpty(item.GroupGID))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, item.GroupGID, null,
                SubPage: (int)SyncshellDetailTab.Community,
                CommunitySection: item.Section, CommunityItemId: item.ItemId ?? item.Id,
                FocusCommentId: item.SubItemId, OpenDiscussion: openDiscussion));
            return;
        }
        if (FeedItemSemantics.ChronicleTarget(item) is { } target)
        {
            Mediator.Publish(new OpenSpheneHubMessage(
                ChronicleOwnerUid: target.Owner,
                ChroniclePostId: target.PostId,
                FocusCommentId: item.SubItemId, OpenDiscussion: openDiscussion));
            return;
        }
        // Shell-less photo rows are followed users' gallery photos - the row deep-links to the owner's profile.
        if (item.Kind == SyncshellFeedItemKind.Photo)
        {
            NavigateToAuthor(item.TargetOwnerUid ?? item.ActorUid ?? string.Empty);
            return;
        }
        if (!string.IsNullOrEmpty(item.GroupGID))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, item.GroupGID, null));
        }
    }

    /// <summary>Opens the report dialog for a prefilled target - the submit op wraps
    /// the shared ReportContent hub call so every surface files through one path.</summary>
    private void OpenContentReport(ReportCreateDto template)
    {
        Mediator.Publish(new OpenContentReportPopupMessage(template,
            dto => Task.Run(async () =>
            {
                try
                {
                    return await _apiController.ReportContent(dto).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Content report submission failed");
                    return false;
                }
            })));
    }

    /// <summary>Feed-row report gate - only other people's concrete targets get the flag;
    /// self-authored rows carry no actor and stay unreportable here.</summary>
    private Action? FeedItemReportTemplate(SyncshellCommunityFeedItemDto item)
    {
        var own = _apiController.UID;
        if (item.ActorUid == null
            || string.Equals(item.ActorUid, own, StringComparison.Ordinal))
        {
            return null;
        }
        var snapshot = ReportSnapshot.FeedItem(item);
        ReportCreateDto? template = item.Kind switch
        {
            SyncshellFeedItemKind.News when !string.IsNullOrEmpty(item.GroupGID) =>
                new ReportCreateDto(ReportTargetKind.News, item.ItemId ?? item.Id,
                    ReportReason.Spam, Group: new GroupData(item.GroupGID),
                    ContentSnapshotJson: snapshot),
            SyncshellFeedItemKind.Event when !string.IsNullOrEmpty(item.GroupGID) =>
                new ReportCreateDto(ReportTargetKind.Event, item.ItemId ?? item.Id,
                    ReportReason.Spam, Group: new GroupData(item.GroupGID),
                    ContentSnapshotJson: snapshot),
            SyncshellFeedItemKind.Blog =>
                new ReportCreateDto(ReportTargetKind.Blog, item.ItemId ?? item.Id,
                    ReportReason.Spam, OwnerUid: item.ActorUid,
                    ContentSnapshotJson: snapshot),
            SyncshellFeedItemKind.Comment when item.SubItemId != null =>
                new ReportCreateDto(ReportTargetKind.Comment, item.SubItemId.Value,
                    ReportReason.Spam, OwnerUid: item.TargetOwnerUid,
                    Group: !string.IsNullOrEmpty(item.GroupGID)
                        ? new GroupData(item.GroupGID) : null,
                    ContentSnapshotJson: snapshot),
            _ => null,
        };
        return template != null ? () => OpenContentReport(template) : null;
    }

    /// <summary>Chat message report - the decrypted body rides inside the JSON
    /// snapshot, never as wire cipher.</summary>
    private void ReportChatMessage(Services.ChatEntry entry)
    {
        var template = new ReportCreateDto(ReportTargetKind.ChatMessage, 0,
            ReportReason.Spam, TargetUid: entry.Dto.Sender.UID,
            TargetMessageId: entry.Dto.Id,
            ContentSnapshotJson: ReportSnapshot.ChatMessage(entry.Dto, entry.Text));
        OpenContentReport(template);
    }

    private Pair? FindPairByUid(string uid)
    {
        foreach (var p in _pairManager.DirectPairs)
        {
            if (string.Equals(p.UserData.UID, uid, StringComparison.Ordinal)) return p;
        }
        foreach (var kv in _pairManager.GroupPairs)
        {
            foreach (var p in kv.Value)
            {
                if (string.Equals(p.UserData.UID, uid, StringComparison.Ordinal)) return p;
            }
        }
        return null;
    }

    /// <summary>Discover card - up to four publicly listed unjoined shells; rows open the public community preview.</summary>
    private void DrawHomeDiscoverCard(Vector4 accent)
    {
        EnsureDirectoryLoaded();
        var entries = _discover.Entries;
        if (entries == null || entries.Count == 0)
        {
            return;
        }
        var joinedGids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in _pairManager.GroupPairs)
        {
            if (kv.Key.Group != null)
            {
                joinedGids.Add(kv.Key.Group.GID);
            }
        }
        var listed = entries
            .Where(e => !joinedGids.Contains(e.GroupGID) && !e.CallerIsMember).Take(4).ToList();
        if (listed.Count == 0)
        {
            return;
        }

        (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] discoverActions =
        [
            (FontAwesomeIcon.ArrowRight, "Browse all communities",
                () => NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null,
                    SubPage: (int)SyncshellHubSubPage.Discover)))
        ];
        SpheneUI.Layout.SectionCard(() =>
        {
            var rowW = ImGui.GetContentRegionAvail().X;
            var first = true;
            foreach (var entry in listed)
            {
                if (!first)
                {
                    SpheneUI.Layout.ItemSeparator();
                }
                first = false;
                var entryAccent = SyncshellCommunityView.ParseAccent(entry.AccentColor)
                    ?? SpheneUI.Palette.CrystalBlue;
                var cta = entry.EffectiveJoinPolicy == SyncshellJoinPolicy.Public ? "Join"
                    : entry.EffectiveJoinPolicy == SyncshellJoinPolicy.ApprovalRequired ? "Apply"
                    : "Open";
                var ctaTint = entry.EffectiveJoinPolicy == SyncshellJoinPolicy.Public
                    ? SpheneUI.Palette.Success
                    : entry.EffectiveJoinPolicy == SyncshellJoinPolicy.ApprovalRequired
                        ? SpheneUI.Palette.SpheneGold
                        : SpheneUI.Colors.TextMuted;
                if (SyncshellCard.Row($"home-dir-{entry.GroupGID}", rowW,
                        DirectoryCover(entry), FontAwesomeIcon.Users, entryAccent,
                        entry.GroupAlias ?? entry.GroupGID,
                        $"{entry.MemberCount} members", cta, ctaTint))
                {
                    OpenPublicCommunity(entry);
                }
#if SPHENE_UI_WORKBENCH
                WorkbenchLayoutProbeSink.ProbeCurrentItem($"home-discover-{entry.GroupGID}", "clickable");
#endif
            }
            SpheneUI.Layout.ItemSeparator();
            if (SpheneUI.Text.Link("Browse all communities →", accent))
            {
                NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null,
                    SubPage: (int)SyncshellHubSubPage.Discover));
            }
#if SPHENE_UI_WORKBENCH
            WorkbenchLayoutProbeSink.ProbeCurrentItem("home-browse-all", "clickable");
#endif
        }, title: "Discover", icon: FontAwesomeIcon.Compass,
            accentColor: accent, actions: discoverActions);
    }

    /// <summary>Random public profiles next to community discovery - the same suggestion pool as the People tab, three rows max.</summary>
    /// <summary>Muted "N followers · N following" stat line under the own hero identity block.</summary>
    private static void DrawFollowStats(int followers, int following)
    {
        SpheneUI.Icons.Icon(FontAwesomeIcon.Users, SpheneUI.Colors.TextMuted);
        ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
        SpheneUI.Text.Muted($"{followers} follower{(followers == 1 ? string.Empty : "s")} · {following} following");
    }

    private void DrawCommunityPeopleCard(Vector4 accent)
    {
        if (!_publicProfiles.Enabled)
        {
            return;
        }
        _publicProfiles.EnsureSuggestionsRequested();
        var suggestions = _publicProfiles.Suggestions;
        var take = Math.Min(3, suggestions.Count);
        if (take == 0 && !_publicProfiles.SuggestionsLoading)
        {
            return;
        }

        (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] peopleActions =
        [
            (FontAwesomeIcon.ArrowRight, "Find people",
                () => NavigateTo(new HubLocation(SpheneHubPage.Community, null, null, 7)))
        ];
        SpheneUI.Layout.SectionCard(() =>
        {
            if (take == 0)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
            }
            else
            {
                for (var i = 0; i < take; i++)
                {
                    var hit = _publicProfiles.RedactIfNsfw(suggestions[i]);
                    if (i > 0)
                    {
                        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    }
                    DrawPeopleSearchRow(hit);
                }
            }
            SpheneUI.Layout.ItemSeparator();
            if (SpheneUI.Text.Link("Find people →", accent))
            {
                NavigateTo(new HubLocation(SpheneHubPage.Community, null, null, 7));
            }
#if SPHENE_UI_WORKBENCH
            WorkbenchLayoutProbeSink.ProbeCurrentItem("community-people-browse", "clickable");
#endif
        }, title: "People to discover", icon: FontAwesomeIcon.UserPlus,
            accentColor: accent, actions: peopleActions);
    }

    /// <summary>The landing hero - own banner bleeds across the card, avatar + presence dot carry greeting and status.</summary>
    private void DrawHomeHero(SpheneProfileData profile, Vector4 accent)
    {
        var avatar = GetAvatarTexture(profile);
        var supporter = _apiController.IsSupporterEffective;
        var gold = SpheneUI.Palette.SpheneGold;
        SpheneUI.Layout.AccentCard(() =>
        {
            var scale = SpheneUI.Scale;
            var drawList = ImGui.GetWindowDrawList();
            var ringPad = 3f * scale;
            var avatarSize = 58f * scale;
            var avatarPos = ImGui.GetCursorScreenPos() + new Vector2(ringPad, ringPad);

            var connected = _apiController.IsConnected;
            var paused = _apiController.IsConnectionPaused;
            var connColor = !connected ? SpheneUI.Palette.NetworkDisconnected
                : paused ? SpheneUI.Palette.NetworkWarning
                : SpheneUI.Palette.NetworkActive;
            var connText = !connected ? "Offline" : paused ? "Paused" : "Online";

            var avatarCenter = avatarPos + new Vector2(avatarSize * 0.5f);
            var ringRadius = avatarSize * 0.5f + 2.5f * scale;
            drawList.AddCircleFilled(avatarCenter, ringRadius,
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                    supporter ? gold : accent, supporter ? 0.55f : 0.35f)));
            if (supporter)
            {
                drawList.AddCircle(avatarCenter, ringRadius,
                    SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(gold, 0.9f)),
                    0, 1.2f * scale);
            }
            ImGui.SetCursorScreenPos(avatarPos);
            SpheneUI.Media.Avatar(avatar, avatarSize);
            SpheneUI.Media.PresenceDot(drawList, avatarPos, avatarSize, connColor);

            var lineH = ImGui.GetTextLineHeight();
            var textX = avatarPos.X + avatarSize + 14f * scale;
            var statusLine = SpheneUI.Profile.StatusLineText(profile, out _);

            // Card's inner right edge measured from the content region so pinned controls never overhang.
            var rightX = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;

            var titleY = avatarPos.Y;
            ImGui.SetCursorScreenPos(new Vector2(textX, titleY));
            var ctaW = supporter ? 0f : 230f * scale;
            var supporterExtraW = supporter
                ? SpheneUI.Layout.BadgeWidth("SUPPORTER") + 28f * scale : 0f;
            var greetMaxW = MathF.Max(60f * scale,
                rightX - textX - ctaW - 14f * scale - supporterExtraW);
            using (SpheneUI.DisplayFont.Push())
            {
                SpheneUI.Text.Colored(
                    $"Welcome back, {SpheneUI.Text.Ellipsize(SpheneUI.Profile.OwnName(
                        _apiController.OwnDisplayName, _apiController.OwnAlias), greetMaxW)}",
                    SpheneUI.Colors.TextPrimary);
            }
            var titleMax = ImGui.GetItemRectMax();
            if (supporter)
            {
                var iconY = titleMax.Y - lineH - 2f * scale;
                ImGui.SetCursorScreenPos(new Vector2(titleMax.X + 8f * scale, iconY));
                SpheneUI.Icons.Icon(FontAwesomeIcon.Crown, gold);
                var crownMax = ImGui.GetItemRectMax();
                ImGui.SetCursorScreenPos(new Vector2(crownMax.X + 6f * scale,
                    titleMax.Y - SpheneUI.Layout.BadgeHeight - 2f * scale));
                SpheneUI.Layout.Badge("SUPPORTER", gold, solid: true);
            }

            ImGui.SetCursorScreenPos(new Vector2(textX, titleMax.Y + 4f * scale));
            SpheneUI.Text.Colored($"\u25CF {connText}", connColor);
            ImGui.SameLine();
            var statusMaxW = rightX - ImGui.GetCursorScreenPos().X - ctaW - 14f * scale;
            SpheneUI.Text.Muted($"· {SpheneUI.Text.Ellipsize(statusLine, MathF.Max(40f * scale, statusMaxW))}");
            var statusMax = ImGui.GetItemRectMax();

            // Right-pinned CTA - Patreon|perks split plus a plain Ko-fi tip link for non-supporters.
            var frameH = 30f * scale;
            var ctaY = avatarPos.Y + (avatarSize - frameH) * 0.5f;
            var rightBottom = ctaY + frameH;
            if (!supporter)
            {
                ImGui.SetCursorScreenPos(new Vector2(rightX - ctaW, ctaY));
                var splitW = ctaW - frameH - 8f * scale;
                var split = SpheneBrandIcons.PatreonPerksSplit(splitW, frameH);
                if (split.patreon)
                {
                    Util.OpenLink("https://www.patreon.com/Sphene");
                }
                if (split.perks)
                {
                    _supporterStudio.OpenUnlockWindow();
                }

                ImGui.SetCursorScreenPos(new Vector2(rightX - ctaW + splitW + 8f * scale, ctaY));
                if (SpheneBrandIcons.IconButton(SpheneBrandIcons.Brand.Kofi, "hero-kofi",
                        frameH, tooltip: "Buy us a coffee - Ko-fi tips support development, no perks attached"))
                {
                    Util.OpenLink("https://ko-fi.com/sphenedev");
                }
            }

            var stripY = MathF.Max(avatarPos.Y + avatarSize,
                MathF.Max(statusMax.Y, rightBottom)) + 12f * scale;
            var stripLeft = avatarPos.X - ringPad;
            drawList.AddLine(new Vector2(stripLeft, stripY - 6f * scale),
                new Vector2(rightX, stripY - 6f * scale),
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                    SpheneUI.Colors.TextPrimary, 0.08f)), 1f);
            ImGui.SetCursorScreenPos(new Vector2(stripLeft, stripY));
            DrawHeroFriendsStrip(rightX);
        }, accentColor: supporter ? gold : accent, id: "home-hero");
    }

    /// <summary>Online friends woven into the hero: avatar cluster, online count and a right-pinned "View all" link.</summary>
    private void DrawHeroFriendsStrip(float rightX)
    {
        var scale = SpheneUI.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var rowTop = ImGui.GetCursorScreenPos();
        var online = 0;
        for (var i = 0; i < _pairManager.DirectPairs.Count; i++)
        {
            if (_pairManager.DirectPairs[i].IsOnline)
            {
                online++;
            }
        }

        var avatarSize = 26f * scale;
        var gap = 5f * scale;
        var clusterMaxW = rightX - rowTop.X;

        if (online == 0)
        {
            var emptyText = _pairManager.DirectPairs.Count == 0
                ? "No paired users yet · pair with someone to build your circle."
                : "No friends online right now.";
            var textY = rowTop.Y + (avatarSize - ImGui.GetTextLineHeight()) * 0.5f;
            DrawHeroTextLink(new Vector2(rowTop.X, textY), emptyText,
                "Open your friends list", () => SetPage(SpheneHubPage.Friends));
            ImGui.SetCursorScreenPos(new Vector2(rowTop.X, rowTop.Y + avatarSize));
            return;
        }

        var chipW = 30f * scale;
        var maxAvatars = Math.Max(1, Math.Min(10,
            (int)((clusterMaxW - chipW) / (avatarSize + gap))));
        var drawn = 0;
        for (var i = 0; i < _pairManager.DirectPairs.Count && drawn < maxAvatars; i++)
        {
            var pair = _pairManager.DirectPairs[i];
            if (!pair.IsOnline)
            {
                continue;
            }
            var pos = rowTop + new Vector2(drawn * (avatarSize + gap), 0f);
            ImGui.SetCursorScreenPos(pos);
            var clicked = ImGui.InvisibleButton(
                $"##home-friend-{pair.UserData.UID}", new Vector2(avatarSize, avatarSize));
            var hovered = ImGui.IsItemHovered();
            ImGui.SetCursorScreenPos(pos);
            var fProfile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
            SpheneUI.Media.Avatar(FriendListAvatar(pair.UserData.UID, fProfile), avatarSize);
            SpheneUI.Media.PresenceDot(drawList, pos, avatarSize,
                SpheneUI.Palette.NetworkActive);
            if (hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                drawList.AddCircle(pos + new Vector2(avatarSize * 0.5f),
                    avatarSize * 0.5f - 0.5f,
                    SpheneUI.ColorUtils.ToU32(CommunityAccent), 0, 1.5f * scale);
                SpheneUI.AttachTooltip($"{pair.UserData.AliasOrUID} · online");
            }
            if (clicked)
            {
                NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair, SubPage: 0));
                return;
            }
            drawn++;
        }

        var textX = rowTop.X + drawn * (avatarSize + gap);
        var rest = online - drawn;
        if (rest > 0)
        {
            ImGui.SetCursorScreenPos(new Vector2(textX,
                rowTop.Y + (avatarSize - SpheneUI.Layout.BadgeHeight) * 0.5f));
            SpheneUI.Layout.Badge($"+{rest}", SpheneUI.Colors.TextMuted);
            textX += chipW;
        }
        var countText = online == 1 ? "1 friend online" : $"{online} friends online";
        DrawHeroTextLink(new Vector2(textX,
                rowTop.Y + (avatarSize - ImGui.GetTextLineHeight()) * 0.5f),
            countText, "Open your friends list", () => SetPage(SpheneHubPage.Friends));
        ImGui.SetCursorScreenPos(new Vector2(rowTop.X, rowTop.Y + avatarSize));
    }

    /// <summary>Muted inline text with a text-width-only invisible button.</summary>
    private static void DrawHeroTextLink(Vector2 pos, string text, string tooltip, Action onClick)
    {
        var scale = SpheneUI.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var textSize = ImGui.CalcTextSize(text);
        var pad = new Vector2(4f * scale, 1f * scale);
        ImGui.SetCursorScreenPos(pos - new Vector2(pad.X, pad.Y));
        var clicked = ImGui.InvisibleButton($"##hero-link-{text}",
            textSize + pad * 2f);
        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            drawList.AddRectFilled(pos - pad, pos + textSize + pad,
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                    SpheneUI.Colors.TextPrimary, 0.07f)), 4f * scale);
        }
        ImGui.SetCursorScreenPos(pos);
        SpheneUI.Text.Colored(text, hovered
            ? SpheneUI.Colors.TextSecondary
            : SpheneUI.Colors.TextMuted);
        SpheneUI.AttachTooltip(tooltip);
        if (clicked)
        {
            onClick();
        }
    }

    private static Vector4 CommunityAccent => SpheneUI.Theme.Current.AccentBlue;

    /// <summary>Page help shared by the rail's "?" dock and the page's own registration.</summary>
    private static void HomeHelpContent()
    {
        SpheneUI.Text.Colored("Home", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped(
            "Your profile at a glance - connection status, presence and news. " +
            "Everything else lives in the rail on the left.",
            ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
    }

    /// <summary>See <see cref="HomeHelpContent"/> · Friends flyout.</summary>
    private static void FriendsHelpContent()
    {
        SpheneUI.Text.Colored("Friends", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped(
            "Stay connected with your friends across Eorzea.",
            ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
    }

    /// <summary>See <see cref="HomeHelpContent"/> · News flyout.</summary>
    private static void NewsHelpContent()
    {
        SpheneUI.Text.Colored("News & Updates", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped(
            "Latest information, announcements and community news about Sphene.",
            ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
    }

    /// <summary>See <see cref="HomeHelpContent"/> · My Reports flyout.</summary>
    private static void MyReportsHelpContent()
    {
        SpheneUI.Text.Colored("My Reports", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped(
            "Every report you file lands here - content flags, crash and bug reports.\n\n" +
            "Track the status, review the captured evidence and reply to the " +
            "moderation team - a reply on a closed ticket reopens it.",
            ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
    }

    /// <summary>See <see cref="HomeHelpContent"/> · Syncshells flyout.</summary>
    private static void SyncshellsHelpContent()
    {
        SpheneUI.Text.Colored("Syncshells", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped(
            "Syncshells keep your appearance synchronized with a whole group - " +
            "everyone inside sees each other's mods automatically.\n\n" +
            "Managed by you - shells you own or moderate.\n" +
            "Member of - shells you joined.\n" +
            "Area-bound - join automatically inside their location.\n" +
            "Discover - public communities you can join.",
            ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
    }

    private void DrawFriendsPage(Vector4 accent)
    {
        if (_viewingFriend != null && !IsStillPaired(_viewingFriend))
        {
            ApplyLocation(new HubLocation(SpheneHubPage.Friends, null, null));
        }
        if (_viewingFriend is { } friend)
        {
            DrawFriendView(friend, accent);
            return;
        }
        SpheneUI.Layout.RegisterPageHelp("friends", FriendsHelpContent);

        var scale = SpheneUI.Scale;
        if (_friendsTab == 1)
        {
            DrawFriendRequestCards(_friendsIncoming, accent);
            return;
        }
        if (_friendsTab == 2)
        {
            DrawPendingOutCards(_friendsOutgoing);
            return;
        }
        if (_friendsTab == 3)
        {
            DrawBlockedList();
            return;
        }
        if (_friendsTab == 4)
        {
            DrawFriendsNotesPage(accent);
            return;
        }
        if (_friendsTab == 5)
        {
            DrawFriendsWhitelistPage(accent);
            return;
        }

        if (_friendsIncoming.Count > 0)
        {
            DrawFriendRequestCards(_friendsIncoming, accent, cap: 3);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }

        if (_friendsDirect.Count == 0 && _friendsGroupOnly.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.UserFriends,
                "No friends yet",
                "Pair with someone and they will show up here with live presence.",
                "Pair requests", () => Mediator.Publish(new OpenPairRequestsUiMessage()),
                FontAwesomeIcon.UserPlus, accent);
            return;
        }

        var filter = _friendSearch.Trim();
        var rowGap = 2f * scale;
        var drawnAny = DrawFriendSection("Directly Paired", rowGap,
            _friendsDirect, filter);
        drawnAny |= DrawFriendSection("Via Syncshells", rowGap,
            _friendsGroupOnly.OrderBy(p => p.UserData.AliasOrUID,
                StringComparer.OrdinalIgnoreCase), filter);
        if (!drawnAny)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Search,
                "No matches", $"Nobody in your list matches \"{filter}\".");
        }
    }

    /// <summary>Fixed toolbar of the Friends list - search + Add Friend row and section chips.</summary>
    private void DrawFriendsToolbar(Vector4 accent)
    {
        _friendsIncoming = _pairManager.GetInboundIndividualPairRequestsSnapshot();
        _friendsOutgoing = _pairManager.GetOutboundIndividualPairRequestsSnapshot();
        var blocked = _configService.Current.BlockedUserUids;
        if (!_blockedSynced)
        {
            _blockedSynced = true;
            _ = SyncBlockedAsync();
        }
        _friendsDirect = _pairManager.DirectPairs;

        var scale = SpheneUI.Scale;
        var addW = 130f * scale;
        var searchW = SpheneUI.Controls.BoundedAvailX() - addW
            - SpheneUI.Spacing.X8.Scaled;
        var avail = ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(MathF.Min(searchW, avail - addW
            - SpheneUI.Spacing.X8.Scaled));
        ImGui.InputTextWithHint("##friendsearch", "Search friends by name...",
            ref _friendSearch, 64);
        ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        if (SpheneUI.Controls.SegmentButton("Add Friend##addfr",
                icon: FontAwesomeIcon.UserPlus,
                size: new Vector2(addW, ImGui.GetFrameHeight()), accent: accent,
                active: true))
        {
            Mediator.Publish(new OpenPairRequestsUiMessage());
        }
        SpheneUI.AttachTooltip("Open pair requests to add a friend");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        _friendsGroupOnly.Clear();
        foreach (var p in _pairManager.PairsWithGroups.Keys)
        {
            if (!p.IsDirectlyPaired)
            {
                _friendsGroupOnly.Add(p);
            }
        }
        var whitelistCount = _playerPerformanceConfigService.Current.UIDsToIgnore.Count;
        var chipDefs = new (FontAwesomeIcon Icon, string Label, int Tab)[]
        {
            (FontAwesomeIcon.UserFriends, $"Friends ({_friendsDirect.Count + _friendsGroupOnly.Count})", 0),
            (FontAwesomeIcon.UserPlus, $"Requests ({_friendsIncoming.Count})", 1),
            (FontAwesomeIcon.HourglassHalf, $"Pending ({_friendsOutgoing.Count})", 2),
            (FontAwesomeIcon.Ban, $"Blocked ({blocked.Count})", 3),
            (FontAwesomeIcon.StickyNote, "Notes", 4),
            (FontAwesomeIcon.CheckCircle, $"Whitelist ({whitelistCount})", 5),
        };
        var chipGap = SpheneUI.Spacing.X8.Scaled;
        var chipH = ImGui.GetFrameHeight() + 2f * scale;
        var chipsRight = ImGui.GetCursorPosX() + SpheneUI.Controls.BoundedAvailX();
        for (var i = 0; i < chipDefs.Length; i++)
        {
            var (icon, label, tab) = chipDefs[i];
            if (i > 0
                && ImGui.GetCursorPosX()
                    + SpheneUI.Controls.SegAutoWidth(label, icon, chipH) <= chipsRight)
            {
                ImGui.SameLine(0f, chipGap);
            }
            var active = _friendsTab == tab;
            if (SpheneUI.Controls.SegmentButton($"{label}##ftab{i}",
                    icon: icon, size: new Vector2(0, chipH),
                    accent: accent, active: active))
            {
                _friendsTab = tab;
            }
        }
    }

    private int _friendsTab;
    private IReadOnlyList<Pair> _friendsIncoming = [];
    private IReadOnlyList<Pair> _friendsOutgoing = [];
    private IReadOnlyList<Pair> _friendsDirect = [];
    private readonly List<Pair> _friendsGroupOnly = [];
    private string _friendSearch = string.Empty;
    private bool? _notesSuccessfullyApplied;
    private bool _notesOverwriteExistingLabels;
    private string _friendWhitelistUid = string.Empty;

    /// <summary>Notes sub-page - pair-note backup transfer plus note-popup defaults.</summary>
    private void DrawFriendsNotesPage(Vector4 accent)
    {
        SpheneUI.Layout.SectionCard(() =>
        {
            var overwrite = _notesOverwriteExistingLabels;
            if (SpheneUI.Controls.PrimaryButton("Export Notes", FontAwesomeIcon.FileExport))
            {
                ImGui.SetClipboardText(UiSharedService.GetNotes(
                    _pairManager.DirectPairs.UnionBy(
                        _pairManager.GroupPairs.SelectMany(p => p.Value),
                        p => p.UserData,
                        UserDataComparer.Instance).ToList()));
            }
            ImGui.SameLine();
            if (SpheneUI.Controls.PrimaryButton("Import Notes", FontAwesomeIcon.FileImport))
            {
                _notesSuccessfullyApplied = null;
                var notes = ImGui.GetClipboardText();
                _notesSuccessfullyApplied = _uiShared.ApplyNotesFromClipboard(notes, overwrite);
            }
            ImGui.SameLine();
            PeopleNotesOptionBlock.DrawOverwriteExistingLabelsOption(ref overwrite, _uiShared,
                "FriendsNotesOverwriteExistingLabels");
            _notesOverwriteExistingLabels = overwrite;

            if (_notesSuccessfullyApplied is not null)
            {
                SpheneUI.Layout.VerticalSpace();
                if (_notesSuccessfullyApplied.Value)
                {
                    SpheneUI.Text.Colored("Notes successfully applied.", ImGuiColors.ParsedGreen);
                }
                else
                {
                    SpheneUI.Text.Colored("Failed to apply notes.", ImGuiColors.DalamudRed);
                }
            }
        }, "Note Transfer", accent,
            "Copy pair notes between clients or restore a backup - the export goes to your clipboard.",
            icon: FontAwesomeIcon.FileExport);

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.SectionCard(() =>
        {
            PeopleNotesOptionBlock.DrawOpenNotesPopupOnUserAdditionOption(_configService, _uiShared,
                "FriendsNotesOpenNotesPopupOnUserAddition");
            PeopleNotesOptionBlock.DrawAutoPopulateNotesUsingPlayerNamesOption(_configService, _uiShared,
                "FriendsNotesAutoPopulateNotesUsingPlayerNames");
        }, "Labels & Popups", accent, icon: FontAwesomeIcon.Tags);
    }

    /// <summary>Whitelist sub-page - the raw handle list behind the per-friend shield toggle.</summary>
    private void DrawFriendsWhitelistPage(Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        SpheneUI.Layout.SectionCard(() =>
        {
            var addUidTrailing = SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.Plus, "Add handle to whitelist")
                + ImGui.GetStyle().ItemSpacing.X + SpheneUI.Icons.Size(FontAwesomeIcon.QuestionCircle).X
                + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SetNextItemWidth(SpheneUI.Controls.BoundedAvailX() - addUidTrailing);
            SpheneUI.Controls.InputText("##friendwhitelistuid", ref _friendWhitelistUid, 20);
            ImGui.SameLine();
            using (ImRaii.Disabled(string.IsNullOrEmpty(_friendWhitelistUid)))
            {
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Plus, "Add handle to whitelist"))
                {
                    if (!_playerPerformanceConfigService.Current.UIDsToIgnore.Contains(
                            _friendWhitelistUid, StringComparer.Ordinal))
                    {
                        _playerPerformanceConfigService.Current.UIDsToIgnore.Add(_friendWhitelistUid);
                        _playerPerformanceConfigService.Save();
                    }
                    _friendWhitelistUid = string.Empty;
                }
            }
            SpheneUI.Controls.HelpText("Hint: handles are case sensitive.");
            var playerList = _playerPerformanceConfigService.Current.UIDsToIgnore;
            if (playerList.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.CheckCircle,
                    "Whitelist empty",
                    "Toggle the gauge on a friend row or add a handle above - whitelisted users are ignored for performance warnings and auto-pause.");
                return;
            }
            var filter = _friendSearch.Trim();
            var rowGap = 2f * scale;
            var drawn = 0;
            for (var i = 0; i < playerList.Count; i++)
            {
                var entry = playerList[i];
                if (filter.Length > 0 && !HandleEntryMatches(entry, filter))
                {
                    continue;
                }
                DrawWhitelistRow(entry, rowGap);
                drawn++;
            }
            if (drawn == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Search,
                    "No matches", $"Nobody on the whitelist matches \"{filter}\".");
            }
        }, "Performance Whitelist", accent,
            "Whitelisted users are ignored for performance warnings and auto-pause - toggle a friend directly from their row or manage handles here.",
            icon: FontAwesomeIcon.ShieldAlt);
    }

    private Pair? ResolvePairByHandle(string entry)
    {
        var pair = _pairManager.GetPairByUID(entry);
        if (pair != null)
        {
            return pair;
        }
        foreach (var candidate in _pairManager.PairsWithGroups.Keys)
        {
            if (string.Equals(candidate.UserData.Alias, entry,
                    StringComparison.Ordinal))
            {
                return candidate;
            }
        }
        return null;
    }

    private bool HandleEntryMatches(string entry, string filter)
    {
        if (entry.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var pair = ResolvePairByHandle(entry);
        return pair != null
            && (pair.UserData.AliasOrUID.Contains(filter,
                    StringComparison.OrdinalIgnoreCase)
                || (pair.PlayerName?.Contains(filter,
                    StringComparison.OrdinalIgnoreCase) ?? false));
    }

    /// <summary>One whitelist entry as a player row - FriendRow renderer with pair presence or raw-handle fallback.</summary>
    private void DrawWhitelistRow(string entry, float rowGap)
        => DrawUserHandleRow(entry, ResolvePairByHandle(entry),
            "Whitelisted · not in your pairs", FontAwesomeIcon.Trash,
            $"Remove {entry} from the performance whitelist",
            () =>
            {
                _playerPerformanceConfigService.Current.UIDsToIgnore
                    .RemoveAll(u => string.Equals(u, entry, StringComparison.Ordinal));
                _playerPerformanceConfigService.Save();
            },
            rowGap, navigateOnClick: true);

    private void DrawBlockedRow(string uid, float rowGap)
        => DrawUserHandleRow(uid, ResolvePairByHandle(uid), "Blocked",
            FontAwesomeIcon.Unlock,
            $"Unblock {uid}",
            () =>
            {
                _configService.Current.BlockedUserUids.Remove(uid);
                _configService.Save();
                _ = _apiController.UserUnblock(new UserDto(new UserData(uid)));
            },
            rowGap, navigateOnClick: false);

    /// <summary>Shared player-row renderer for handle-based lists - avatar, resolved name/presence, one trailing action.</summary>
    private void DrawUserHandleRow(string entry, Pair? pair, string unresolvedPresence,
        FontAwesomeIcon actionIcon, string actionTooltip, Action onAction,
        float rowGap, bool navigateOnClick)
    {
        var scale = SpheneUI.Scale;
        var rowH = 46f * scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();

        var actPad = 10f * scale;
        var actBtn = ImGui.GetFrameHeight();
        var actionsW = actPad + actBtn;

        var userData = pair?.UserData ?? new UserData(entry);
        var rowKey = userData.UID;

        ImGui.SetCursorScreenPos(pos);
        var rowId = ImGui.GetID($"##handle-row-{rowKey}");
        var clicked = ImGui.InvisibleButton($"##handle-row-{rowKey}",
            new Vector2(width - actionsW, rowH));
        var hovered = ImGui.IsItemHovered();
        var t = SpheneUI.Fx.HoverT(rowId, hovered);
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        var profile = _spheneProfileManager.GetSpheneProfile(userData);
        var accent = profile.ProfileTheme.Value.AccentColor(SpheneUI.Palette.SpheneGold);
        var rowAnim = userData.IsSupporter && profile.RowImageData.Value.Length > 0
            ? GetFriendRowImage(rowKey, profile.RowImageData.Value)
            : null;

        string presence;
        Vector4 presenceColor;
        string? statusMessage = profile.StatusMessage;
        if (pair != null)
        {
            presenceColor = pair.IsMutuallyVisible || pair.IsOnline
                ? SpheneUI.Palette.NetworkActive : SpheneUI.Colors.TextMuted;
            presence = $"\u25CF {(pair.IsMutuallyVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline")}";
            var worldName = FriendWorldName(pair);
            if (worldName.Length > 0)
            {
                presence += " · " + worldName;
            }
            var note = pair.GetNote();
            if (!string.IsNullOrEmpty(note))
            {
                statusMessage = note;
            }
        }
        else
        {
            presence = unresolvedPresence;
            presenceColor = SpheneUI.Colors.TextMuted;
        }

        SpheneUI.Profile.FriendRow(drawList, pos, width, rowH,
            new SpheneUI.Profile.FriendRowContent(
                FriendListAvatar(rowKey, profile),
                pair?.UserData.PreferredName ?? entry,
                presence, presenceColor, statusMessage, profile.IsNSFW),
            accent, hovered, t, profile.ProfileTheme.Value, rowAnim,
            8f * scale);

        if (clicked && navigateOnClick && pair != null)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair, SubPage: 0));
        }

        ImGui.SetCursorScreenPos(new Vector2(pos.X + width - actPad - actBtn,
            pos.Y + (rowH - actBtn) * 0.5f));
        // Icons.Button seeds its widget id from the glyph alone -
        // the button runs under the row's own scope so rows do not collide.
        using var handleActionScope = ImRaii.PushId($"handle-actions-{rowKey}");
        if (SpheneUI.Icons.Button(actionIcon, height: actBtn, width: actBtn))
        {
            onAction();
        }
        SpheneUI.AttachTooltip(actionTooltip);
        ImGui.SetCursorScreenPos(pos + new Vector2(0f, rowH + rowGap));
    }


    private void DrawFriendRequestCards(IReadOnlyList<Pair> incoming,
        Vector4 accent, int cap = 0)
    {
        var shown = new List<Pair>(cap > 0 ? cap : incoming.Count);
        foreach (var p in incoming)
        {
            if (!IsBlocked(p.UserData.UID))
            {
                shown.Add(p);
            }
            if (cap > 0 && shown.Count == cap)
            {
                break;
            }
        }
        if (shown.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.UserCheck,
                "No requests", "Incoming pair requests land here.");
            return;
        }
        SpheneUI.Text.SectionHeader($"Friend Requests ({incoming.Count})");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Layout.CardGrid(shown, 190f * SpheneUI.Scale,
            (pair, cellW) => DrawRequestCard(pair, cellW, accent));
    }

    private void DrawRequestCard(Pair pair, float cellW, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var pad = SpheneUI.Spacing.X8.Scaled;
        var avatarSz = 44f * scale;
        var btnH = ImGui.GetFrameHeight() + 2f * scale;
        var cardH = pad * 2 + avatarSz + pad + ImGui.GetTextLineHeight() * 3
            + pad + btnH;
        var pos = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        // The card button must not cover the accept/decline strip - the first-submitted widget would claim the hover id.
        var clicked = ImGui.InvisibleButton($"##req{pair.UserData.UID}",
            new Vector2(cellW, cardH - pad - btnH - 2f * scale));
        var hovered = ImGui.IsItemHovered();
        var min = pos;
        var max = pos + new Vector2(cellW, cardH);

        dl.AddRectFilled(min, max,
            SpheneUI.ColorUtils.ToU32(SpheneUI.Layout.NavRailBandColor()),
            10f * scale);
        SpheneUI.Fx.HoverLift(dl, min, max,
            SpheneUI.Fx.HoverLiftT(ImGui.GetID($"##reqcard{pair.UserData.UID}"), min, max),
            10f * scale, accent);
        dl.AddRect(min, max,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                hovered ? accent : SpheneUI.Colors.Border, 0.4f)), 10f * scale);

        var profile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
        var avatarPos = new Vector2(min.X + (cellW - avatarSz) * 0.5f,
            min.Y + pad);
        ImGui.SetCursorScreenPos(avatarPos);
        SpheneUI.Media.Avatar(
            FriendListAvatar(pair.UserData.UID, profile), avatarSz);
        if (pair.UserData.IsSupporter)
        {
            dl.AddText(new Vector2(avatarPos.X + avatarSz - 10f * scale,
                    avatarPos.Y - 4f * scale),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Palette.SpheneGold),
                FontAwesomeIcon.Crown.ToIconString());
        }

        var name = !string.IsNullOrEmpty(pair.PlayerName)
            ? pair.PlayerName : pair.UserData.AliasOrUID;
        var nameW = ImGui.CalcTextSize(name).X;
        dl.AddText(new Vector2(min.X + (cellW - nameW) * 0.5f,
                avatarPos.Y + avatarSz + 6f * scale),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary), name);
        var sub = FriendWorldName(pair);
        if (sub.Length == 0)
        {
            sub = pair.UserData.AliasOrUID;
        }
        var subW = ImGui.CalcTextSize(sub).X;
        dl.AddText(new Vector2(min.X + (cellW - subW) * 0.5f,
                avatarPos.Y + avatarSz + 6f * scale + ImGui.GetTextLineHeight()),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), sub);
        var cardMsg = profile.StatusMessage;
        if (!string.IsNullOrWhiteSpace(cardMsg))
        {
            var msg = SpheneUI.Text.Ellipsize("“" + cardMsg + "”", cellW - pad * 2);
            var msgW = ImGui.CalcTextSize(msg).X;
            dl.AddText(new Vector2(min.X + (cellW - msgW) * 0.5f,
                    avatarPos.Y + avatarSz + 6f * scale
                    + ImGui.GetTextLineHeight() * 2),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), msg);
        }

        var half = (cellW - pad * 2 - SpheneUI.Spacing.X4.Scaled) * 0.5f;
        var btnY = max.Y - pad - btnH;
        ImGui.SetCursorScreenPos(new Vector2(min.X + pad, btnY));
        if (SpheneUI.Controls.SegmentButton($"Accept##acc{pair.UserData.UID}",
                size: new Vector2(half, btnH), accent: accent, active: true))
        {
            _pairManager.MarkInboundIndividualPairRequestSeen(pair.UserData.UID);
            _ = _apiController.UserAddPair(new(pair.UserData));
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X + pad + half
            + SpheneUI.Spacing.X4.Scaled, btnY));
        if (SpheneUI.Controls.SegmentButton($"Decline##dec{pair.UserData.UID}",
                size: new Vector2(half, btnH)))
        {
            _pairManager.DeclineInboundIndividualPairRequest(pair.UserData.UID);
        }
        if (clicked && !ImGui.IsItemHovered()) { /* card click opens profile */ }
        ImGui.SetCursorScreenPos(new Vector2(pos.X, max.Y));
    }

    /// <summary>Blocked UIDs - hidden elsewhere; Unblock restores them.</summary>
    private void DrawBlockedList()
    {
        var blocked = _configService.Current.BlockedUserUids;
        SpheneUI.Text.SectionHeader($"Blocked ({blocked.Count})");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (blocked.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Ban, "Nobody blocked",
                "Block someone from their friend row and they land here.");
            return;
        }
        var filter = _friendSearch.Trim();
        var rowGap = 2f * SpheneUI.Scale;
        var drawn = 0;
        for (var i = blocked.Count - 1; i >= 0; i--)
        {
            var uid = blocked[i];
            if (filter.Length > 0 && !HandleEntryMatches(uid, filter))
            {
                continue;
            }
            DrawBlockedRow(uid, rowGap);
            drawn++;
        }
        if (drawn == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Search,
                "No matches", $"Nobody on the blocked list matches \"{filter}\".");
        }
    }

    private void DrawPendingOutCards(IReadOnlyList<Pair> outgoing)
    {
        SpheneUI.Text.SectionHeader($"Pending ({outgoing.Count})");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (outgoing.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Clock,
                "Nothing pending", "Requests you sent land here while unanswered.");
            return;
        }
        foreach (var pair in outgoing)
        {
            DrawFriendRow(pair, 2f * SpheneUI.Scale);
        }
    }

    private bool DrawFriendSection(string title, float rowGap,
        IEnumerable<Pair> pairs, string filter = "")
    {
        var any = false;
        foreach (var onlinePass in new[] { true, false })
        {
            foreach (var pair in pairs)
            {
                if (pair.IsOnline != onlinePass)
                {
                    continue;
                }
                if (filter.Length > 0
                    && !pair.UserData.AliasOrUID.Contains(filter,
                        StringComparison.OrdinalIgnoreCase)
                    && !(pair.PlayerName?.Contains(filter,
                        StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }
                if (!any)
                {
                    SpheneUI.Text.Muted(title);
                    any = true;
                }
                DrawFriendRow(pair, rowGap);
            }
        }
        return any;
    }

    private bool _blockedSynced;

    private async Task SyncBlockedAsync()
    {
        try
        {
            var remote = await _apiController.UserGetBlockedUsers()
                .ConfigureAwait(false);
            var list = _configService.Current.BlockedUserUids;
            foreach (var dto in remote)
            {
                if (!list.Contains(dto.User.UID, StringComparer.Ordinal))
                {
                    list.Add(dto.User.UID);
                }
            }
            _configService.Save();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Blocked-user sync failed");
        }
    }

    private bool IsBlocked(string uid)
        => _configService.Current.BlockedUserUids.Contains(uid,
            StringComparer.Ordinal);

    /// <summary>Toggles the server-side block for any uid - pairs and
    /// public-profile contacts share the same list and the Blocked tab.</summary>
    private void ToggleBlock(string uid)
    {
        var list = _configService.Current.BlockedUserUids;
        if (list.Remove(uid))
        {
            _configService.Save();
            _ = _apiController.UserUnblock(new UserDto(new UserData(uid)));
            return;
        }
        list.Add(uid);
        _configService.Save();
        _ = _apiController.UserBlock(new UserDto(new UserData(uid)));
    }

    private void DrawFriendRow(Pair pair, float rowGap)
    {
        if (IsBlocked(pair.UserData.UID))
        {
            return;
        }
        var scale = SpheneUI.Scale;
        var rowH = 46f * scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();

        // The row button stops short of the action strip - an InvisibleButton submitted first would claim the hover id.
        var actPad = 10f * scale;
        var actGap = 6f * scale;
        var actBtn = ImGui.GetFrameHeight();
        var actionCount = pair.IsDirectlyPaired ? 4 : 3;
        var actionsW = actPad + actBtn * actionCount + actGap * (actionCount - 1f);

        ImGui.SetCursorScreenPos(pos);
        var rowId = ImGui.GetID($"##friend-{pair.UserData.UID}");
        var clicked = ImGui.InvisibleButton($"##friend-{pair.UserData.UID}",
            new Vector2(width - actionsW, rowH));
        var hovered = ImGui.IsItemHovered();
        var t = SpheneUI.Fx.HoverT(rowId, hovered);

        var profile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
        var friendAccent = profile.ProfileTheme.Value.AccentColor(SpheneUI.Palette.SpheneGold);

        // The full friends-list row via the shared renderer.
        var friendRowAnim = pair.UserData.IsSupporter && profile.RowImageData.Value.Length > 0
            ? GetFriendRowImage(pair.UserData.UID, profile.RowImageData.Value)
            : null;
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        var statusColor = pair.IsMutuallyVisible || pair.IsOnline
            ? SpheneUI.Palette.NetworkActive : SpheneUI.Colors.TextMuted;
        var worldName = FriendWorldName(pair);
        var statusText = pair.IsMutuallyVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline";
        if (worldName.Length > 0)
        {
            statusText += " · " + worldName;
        }
        SpheneUI.Profile.FriendRow(drawList, pos, width, rowH,
            new SpheneUI.Profile.FriendRowContent(
                FriendListAvatar(pair.UserData.UID, profile), pair.UserData.PreferredName,
                $"\u25CF {statusText}", statusColor, profile.StatusMessage, profile.IsNSFW),
            friendAccent, hovered, t, profile.ProfileTheme.Value, friendRowAnim,
            8f * scale, rightInset: actionsW, showChevron: false);

        if (clicked)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair, SubPage: 0));
        }
        // DM shortcut first, accent dot marks unread. The strip runs under the friend's UID scope so button ids do not collide
        // across rows.
        var hasUnreadChat = _chatService.HasUnread(pair.UserData.UID);
        float ActionX(int indexFromRight) => pos.X + width - actPad
            - actBtn * indexFromRight - actGap * (indexFromRight - 1f);
        using var actionScope = ImRaii.PushId($"friend-actions-{pair.UserData.UID}");
        ImGui.SetCursorScreenPos(new Vector2(ActionX(actionCount),
            pos.Y + (rowH - actBtn) * 0.5f));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.CommentDots,
                height: actBtn, width: actBtn))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair,
                (int)FriendHubSubPage.Chat));
        }
        SpheneUI.AttachTooltip(hasUnreadChat
            ? $"Unread messages from {pair.UserData.PreferredName} - open chat"
            : $"Message {pair.UserData.PreferredName}");
        if (hasUnreadChat)
        {
            var chatBtnMax = ImGui.GetItemRectMax();
            var pipR = 3f * scale;
            drawList.AddCircleFilled(
                new Vector2(chatBtnMax.X - pipR - 1f * scale,
                    chatBtnMax.Y - pipR * 2f), pipR,
                SpheneUI.ColorUtils.ToU32(SpheneUI.Palette.SpheneGold));
        }

        // Whitelist + block actions overlaid at the row's right edge.
        var banH = actBtn;
        var uidsToIgnore = _playerPerformanceConfigService.Current.UIDsToIgnore;
        var whitelisted = uidsToIgnore.Contains(pair.UserData.UID, StringComparer.Ordinal)
            || (!string.IsNullOrEmpty(pair.UserData.Alias)
                && uidsToIgnore.Contains(pair.UserData.Alias!, StringComparer.Ordinal));
        ImGui.SetCursorScreenPos(new Vector2(
            ActionX(pair.IsDirectlyPaired ? 3 : 2),
            pos.Y + (rowH - banH) * 0.5f));
        if (SpheneUI.Controls.GhostIconButton($"##friendwl{pair.UserData.UID}",
                FontAwesomeIcon.TachometerAlt, size: banH,
                stateColor: whitelisted ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed,
                active: whitelisted, mirrorIcon: !whitelisted))
        {
            if (whitelisted)
            {
                uidsToIgnore.RemoveAll(u =>
                    string.Equals(u, pair.UserData.Alias, StringComparison.Ordinal)
                    || string.Equals(u, pair.UserData.UID, StringComparison.Ordinal));
            }
            else
            {
                uidsToIgnore.Add(!string.IsNullOrEmpty(pair.UserData.Alias)
                    ? pair.UserData.Alias! : pair.UserData.UID);
            }
            _playerPerformanceConfigService.Save();
        }
        SpheneUI.AttachTooltip(whitelisted
            ? $"Remove {pair.UserData.AliasOrUID} from the performance whitelist"
            : $"Whitelist {pair.UserData.AliasOrUID} - ignores performance warnings and auto-pause");
        ImGui.SetCursorScreenPos(new Vector2(
            ActionX(pair.IsDirectlyPaired ? 2 : 1),
            pos.Y + (rowH - banH) * 0.5f));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Ban,
                height: actBtn, width: actBtn))
        {
            _configService.Current.BlockedUserUids.Add(pair.UserData.UID);
            _configService.Save();
            _ = _apiController.UserBlock(new UserDto(pair.UserData));
        }
        SpheneUI.AttachTooltip($"Block {pair.UserData.AliasOrUID}");

        if (pair.IsDirectlyPaired)
        {
            ImGui.SetCursorScreenPos(new Vector2(ActionX(1),
                pos.Y + (rowH - actBtn) * 0.5f));
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Trash,
                    height: actBtn, width: actBtn,
                    styleKey: ButtonStyleKeys.Pair_Remove)
                && UiSharedService.CtrlPressed())
            {
                _pairManager.SuppressFutureInboundPairRequests(pair.UserData.UID);
                _ = _apiController.UserRemovePair(new UserDto(pair.UserData));
            }
#if SPHENE_UI_WORKBENCH
            WorkbenchLayoutProbeSink.ProbeCurrentItem(
                $"friend-unpair-{pair.UserData.UID}", "clickable");
#endif
            SpheneUI.AttachTooltip(UiSharedService.CtrlPressed()
                ? $"Unpair {pair.UserData.AliasOrUID}"
                : "Hold CTRL while clicking to unpair " + pair.UserData.AliasOrUID);
        }
        ImGui.SetCursorScreenPos(pos + new Vector2(0f, rowH + rowGap));
    }

    private int _newsFilter;
    private long? _viewingAnnouncementId;
    private bool _announcementEditMode;

    private long _editorSeededId = long.MinValue;
    private string _editorTitle = string.Empty;
    private int _editorCategory;
    private string _editorSummary = string.Empty;
    private string _editorBody = string.Empty;
    private string _editorBanner = string.Empty;
    private string _editorLink = string.Empty;
    private bool _editorPinned;
    private bool _editorDraft = true;
    private bool _editorBusy;
    private bool _editorSuccess;
    private string? _editorError;
    private readonly SpheneUI.Popups.ConfirmDialog _announcementDeleteConfirm = new();
    private readonly Components.MarkdownComposer _announcementComposer = new("ann-body");
    private Task<byte[]?>? _bannerPickTask;

    private static readonly string[] AnnouncementCategories =
        ["news", "event", "maintenance", "patch"];
    private static readonly string[] AnnouncementCategoryLabels =
        ["News", "Event", "Maintenance", "Patch"];

    /// <summary>News &amp; Updates - announcements, releases and feed highlights as media cards.</summary>
    /// <summary>Fixed chrome of News &amp; Updates - release hero banner plus kind filter chips and the staff create chip.</summary>
    private void DrawNewsChrome(Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var isStaff = _apiController.IsAdmin || _apiController.IsModerator;
        EnsureNewsChangelogRequested();

        SpheneUI.Layout.RegisterPageHelp("news", NewsHelpContent);

        // Hero banner - newest release art with the page identity overlaid.
        var heroUrl = _newsChangelog?.FirstOrDefault(
            e => !string.IsNullOrWhiteSpace(e.Banner))?.Banner;
        var heroBytes = heroUrl != null
            ? _changelogService.GetCachedImage(heroUrl) : null;
        var heroWrap = heroBytes != null
            ? SpheneUI.Media.Texture($"clb:{heroUrl}", () => heroBytes) : null;
        if (heroWrap != null)
        {
            var dl0 = ImGui.GetWindowDrawList();
            var bw = ImGui.GetContentRegionAvail().X;
            var bh = MathF.Min(bw * 0.20f, 120f * scale);
            ImGui.Dummy(new Vector2(bw, bh));
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var rnd = 10f * scale;
            SpheneUI.Media.ImageInRect(dl0, heroWrap, min, max, ImageFit.Cover,
                rounding: rnd);
            var darkL = new Vector4(0f, 0f, 0f, 0.85f);
            var clear = new Vector4(0f, 0f, 0f, 0f);
            SpheneUI.Media.FillRoundedGradient(dl0, min,
                new Vector2(min.X + bw * 0.7f, max.Y), darkL, clear, clear, darkL,
                rnd, ImDrawFlags.RoundCornersLeft);
            dl0.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(accent, 0.35f)), rnd);

            var pad2 = 16f * scale;
            var lineH0 = ImGui.GetTextLineHeight();
            var font = ImGui.GetFont();
            var titleSize = lineH0 * 1.7f;
            var chip = titleSize * 1.3f;
            var blockH = titleSize + lineH0 * 1.5f;
            var ty = min.Y + (bh - blockH) * 0.55f;
            var chipMin = new Vector2(min.X + pad2, ty + (titleSize - chip) * 0.5f);
            SpheneUI.Layout.SlotIcon(dl0, chipMin, chip,
                FontAwesomeIcon.Bullhorn, new Vector4(1f, 1f, 1f, 0.92f));
            var tx0 = chipMin.X + chip + 12f * scale;
            dl0.AddText(font, titleSize, new Vector2(tx0, ty),
                SpheneUI.ColorUtils.ToU32(Vector4.One), "News & Updates");
            dl0.AddText(new Vector2(tx0, ty + titleSize + lineH0 * 0.4f),
                SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.82f)),
                "Latest information, announcements and community news about Sphene.");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }

        // Filter chips sized to content (labels never clip).
        (string Label, FontAwesomeIcon Icon)[] chips =
        [
            ("All", FontAwesomeIcon.LayerGroup),
            ("Plugin Updates", FontAwesomeIcon.SyncAlt),
            ("Announcements", FontAwesomeIcon.Bullhorn),
        ];
        for (var i = 0; i < chips.Length; i++)
        {
            if (SpheneUI.Controls.SegmentButton(chips[i].Label + $"##nf{i}",
                    chips[i].Icon, accent: accent, active: _newsFilter == i))
            {
                _newsFilter = i;
            }
            if (i + 1 < chips.Length)
            {
                ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            }
        }

        if (isStaff)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Controls.SegmentButton("+ New##ann-new",
                    FontAwesomeIcon.Plus, accent: accent))
            {
                NavigateTo(new HubLocation(SpheneHubPage.News, null, null,
                    AnnouncementId: -1L, AnnouncementEdit: true));
            }
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
    }

    private void DrawNewsPage(Vector4 accent)
    {
        _communityFeed.EnsureRequested();
        _announcements.EnsureRequested();
        var isStaff = _apiController.IsAdmin || _apiController.IsModerator;
        if (isStaff)
        {
            _announcements.EnsureStaffRequested();
        }

        // Reader/editor replace the feed so back/forward lands on the article.
        if (_announcementEditMode && (_apiController.IsAdmin || _apiController.IsModerator))
        {
            DrawAnnouncementEditor(accent);
            _announcementDeleteConfirm.Draw("announcement-delete",
                "Delete announcement?",
                "This removes the article for every client. Draft or published, it cannot be restored.",
                confirmLabel: "Delete", danger: true,
                icon: FontAwesomeIcon.TrashAlt);
            return;
        }
        if (_viewingAnnouncementId is { } readingId)
        {
            DrawAnnouncementReader(readingId, accent);
            return;
        }

        var logoWrap = SpheneBrandIcons.SpheneLogo();

        var cards = new List<NewsCardData>(16);
        foreach (var rel in _newsChangelog ?? [])
        {
            var date = DateTime.TryParse(rel.Date, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var d)
                ? (DateTime?)d.ToUniversalTime() : null;
            var desc = !string.IsNullOrWhiteSpace(rel.Description)
                ? rel.Description
                : rel.Changes.Count > 0 ? rel.Changes[0].Text : null;
            var thumb = logoWrap;
            if (!string.IsNullOrWhiteSpace(rel.Banner))
            {
                var b = _changelogService.GetCachedImage(rel.Banner);
                if (b != null)
                {
                    var u = rel.Banner;
                    thumb = SpheneUI.Media.Texture($"clb:{u}", () => b);
                }
            }
            cards.Add(new NewsCardData(1, "Plugin Update", accent,
                date ?? DateTime.MinValue,
                !string.IsNullOrWhiteSpace(rel.Title)
                    ? rel.Title : $"Sphene {rel.Version} installed",
                desc, date, thumb,
                () => NavigateTo(new HubLocation(SpheneHubPage.Settings, null,
                    null, (int)SettingsUi.SettingsPage.ReleaseNotes,
                    ReleaseVersion: rel.Version))));
        }
        var announcementSource = isStaff && _announcements.StaffItems.Count > 0
            ? _announcements.StaffItems
            : _announcements.Items;
        foreach (var ann in announcementSource)
        {
            var annId = ann.Id;
            var isDraft = ann.IsDraft;
            IDalamudTextureWrap? annThumb = logoWrap;
            if (!string.IsNullOrWhiteSpace(ann.BannerImageUrl))
            {
                var b = _announcements.GetCachedImage(ann.BannerImageUrl);
                if (b != null)
                {
                    var key = $"ann:{annId}";
                    annThumb = SpheneUI.Media.Texture(key, () => b);
                }
            }
            var badgeColor = isDraft
                ? SpheneUI.Colors.TextMuted
                : AnnouncementBadgeColor(ann.Category);
            var badge = isDraft
                ? "Draft"
                : string.IsNullOrWhiteSpace(ann.Category)
                    ? "News"
                    : char.ToUpperInvariant(ann.Category[0]) + ann.Category[1..];
            cards.Add(new NewsCardData(2, badge, badgeColor,
                ann.PublishedAt.ToUniversalTime(), ann.Title, ann.Summary,
                ann.PublishedAt.ToUniversalTime(), annThumb,
                () => NavigateTo(new HubLocation(SpheneHubPage.News, null, null,
                    AnnouncementId: annId, AnnouncementEdit: isDraft)),
                ann.IsPinned));
        }
        cards.Sort(static (a, b) =>
        {
            var pinned = b.Pinned.CompareTo(a.Pinned);
            return pinned != 0 ? pinned : b.SortDate.CompareTo(a.SortDate);
        });

        var any = false;
        foreach (var card in cards)
        {
            if (_newsFilter != 0 && card.FilterIndex != _newsFilter)
            {
                continue;
            }
            DrawNewsCard(card.Badge, card.BadgeColor, card.Title,
                card.Desc, card.DisplayDate, card.Thumb, accent, card.OnClick,
                fallbackIcon: FontAwesomeIcon.Bullhorn,
                id: $"{card.FilterIndex}:{card.Title}:{card.SortDate.Ticks}");
            any = true;
        }
        if (!any)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper,
                "Nothing in this filter",
                "Plugin updates, announcements and community posts land here.");
        }
    }

    private const int NewsChangelogRetrySeconds = 30;
    private List<ReleaseChangelogViewEntry>? _newsChangelog;
    private bool _newsChangelogLoading;
    private DateTime _newsChangelogRetryAfterUtc;

    private void EnsureNewsChangelogRequested()
    {
        if (_newsChangelog != null
            || _newsChangelogLoading
            || DateTime.UtcNow < _newsChangelogRetryAfterUtc)
        {
            return;
        }
        _newsChangelogLoading = true;
        _ = LoadChangelogAsync();
    }

    private async Task LoadChangelogAsync()
    {
        try
        {
            _newsChangelog = await _changelogService
                .GetChangelogEntriesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "News page changelog fetch failed");
            _newsChangelog = null;
            _newsChangelogRetryAfterUtc = DateTime.UtcNow.AddSeconds(NewsChangelogRetrySeconds);
        }
        finally
        {
            _newsChangelogLoading = false;
        }
    }

    private sealed record NewsCardData(int FilterIndex, string Badge,
        Vector4 BadgeColor, DateTime SortDate, string Title, string? Desc,
        DateTime? DisplayDate, IDalamudTextureWrap? Thumb, Action? OnClick,
        bool Pinned = false);

    private static Vector4 AnnouncementBadgeColor(string? category)
        => category switch
        {
            "event" => SpheneUI.Palette.SpheneGold,
            "maintenance" => SpheneUI.Palette.NetworkWarning,
            "patch" => SpheneUI.Palette.EtherealPurple,
            _ => SpheneUI.Palette.CrystalBlue,
        };

    /// <summary>Announcement reader - the release-detail hero language applied to the persisted article.</summary>
    private void DrawAnnouncementReader(long id, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var dl = ImGui.GetWindowDrawList();
        var ann = FindAnnouncementAnywhere(id);
        if (ann == null)
        {
            if (_announcements.IsLoading)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
                return;
            }
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper,
                "Announcement unavailable",
                "This article was removed or is not published yet.");
            if (SpheneUI.Controls.SegmentButton("Back to News##ann-gone",
                    FontAwesomeIcon.ArrowLeft, accent: accent))
            {
                NavigateBack();
            }
            return;
        }

        if (_apiController.IsAdmin || _apiController.IsModerator)
        {
            if (SpheneUI.Controls.SegmentButton("Edit##ann-edit-entry",
                    FontAwesomeIcon.Edit, accent: accent))
            {
                NavigateTo(new HubLocation(SpheneHubPage.News, null, null,
                    AnnouncementId: id, AnnouncementEdit: true));
            }
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }

        var badgeColor = ann.IsDraft
            ? SpheneUI.Colors.TextMuted
            : AnnouncementBadgeColor(ann.Category);
        var badge = ann.IsDraft
            ? "Draft"
            : string.IsNullOrWhiteSpace(ann.Category)
                ? "News"
                : char.ToUpperInvariant(ann.Category[0]) + ann.Category[1..];

        var bannerBytes = _announcements.GetCachedImage(ann.BannerImageUrl);
        var wrap = bannerBytes != null
            ? SpheneUI.Media.Texture($"ann:{id}", () => bannerBytes) : null;
        var articleHelpId = $"announcement-{id}";
        void DrawArticleHelp()
        {
            SpheneUI.Text.Colored(badge, badgeColor);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
            SpheneUI.Text.Muted(
                $"{SpheneUI.Text.FormatDate(ann.PublishedAt)}  ·  {ann.AuthorDisplay}");
        }
        SpheneUI.Layout.RegisterPageHelp(articleHelpId, DrawArticleHelp);
        var titleRowMin = ImGui.GetCursorScreenPos();
        SpheneUI.Controls.DockToCardEdge(SpheneUI.Metrics.ControlHeight);
        var helpPos = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(titleRowMin);
        if (wrap != null)
        {
            var bw = ImGui.GetContentRegionAvail().X;
            var bh = MathF.Min(bw * 0.30f, 190f * scale);
            ImGui.Dummy(new Vector2(bw, bh));
            DrawAnnouncementHero(dl, ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
                wrap, badge, badgeColor, ann.Title,
                $"{SpheneUI.Text.FormatDate(ann.PublishedAt)}  ·  {ann.AuthorDisplay}");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }
        else
        {
            SpheneUI.Text.SectionHeader(ann.Title);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }
        var afterTitle = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(helpPos);
        SpheneUI.Layout.PageHelp(articleHelpId, DrawArticleHelp);
        ImGui.SetCursorScreenPos(afterTitle);

        SpheneUI.Layout.SectionCard(() =>
        {
            MarkdownRenderer.RenderMarkdown(ann.Body,
                ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X,
                url => url.StartsWith("media:", StringComparison.Ordinal)
                    ? MarkdownComposer.MediaImageSource(url) : Task.FromResult<byte[]?>(_announcements.GetCachedImage(url)));
            EntityChipList.Draw(ann.Body);
        }, title: "Announcement", icon: FontAwesomeIcon.Bullhorn);

        if (!string.IsNullOrWhiteSpace(ann.LinkUrl)
            && SpheneUI.Controls.SegmentButton("Read more##ann-link",
                FontAwesomeIcon.ExternalLinkAlt, accent: accent))
        {
            Util.OpenLink(ann.LinkUrl);
        }
    }

    /// <summary>Announcement hero shared by the reader and the editor preview.</summary>
    private static void DrawAnnouncementHero(ImDrawListPtr dl, Vector2 min, Vector2 max,
        IDalamudTextureWrap wrap, string badge, Vector4 badgeColor, string title,
        string meta)
    {
        var scale = SpheneUI.Scale;
        var lineH = ImGui.GetTextLineHeight();
        var bw = max.X - min.X;
        var bh = max.Y - min.Y;
        var rnd = 10f * scale;
        SpheneUI.Media.ImageInRect(dl, wrap, min, max, ImageFit.Cover,
            rounding: rnd);

        var darkL = new Vector4(0f, 0f, 0f, 0.88f);
        var darkL32 = SpheneUI.ColorUtils.ToU32(darkL);
        var darkB = new Vector4(0f, 0f, 0f, 0.55f);
        var clear = new Vector4(0f, 0f, 0f, 0f);
        SpheneUI.Media.FillRoundedGradient(dl, min,
            new Vector2(min.X + bw * 0.34f, max.Y), darkL, darkL, darkL, darkL,
            rnd, ImDrawFlags.RoundCornersLeft);
        dl.AddRectFilledMultiColor(
            new Vector2(min.X + bw * 0.34f, min.Y),
            new Vector2(min.X + bw * 0.78f, max.Y),
            darkL32, 0u, 0u, darkL32);
        SpheneUI.Media.FillRoundedGradient(dl,
            new Vector2(min.X, min.Y + bh * 0.6f), max,
            clear, clear, darkB, darkB, rnd, ImDrawFlags.RoundCornersBottom);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.35f)), rnd);

        var pad = 16f * scale;
        var white = SpheneUI.ColorUtils.ToU32(Vector4.One);
        var subWhite = SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.82f));
        var font = ImGui.GetFont();
        var titleSize = lineH * 1.5f;
        var blockH = lineH * 1.35f + titleSize + lineH * 0.6f + lineH;
        var ty = min.Y + (bh - blockH) * 0.56f;
        var tx = min.X + pad;

        var bw2 = ImGui.CalcTextSize(badge).X + 16f * scale;
        var bh2 = lineH * 1.35f;
        dl.AddRectFilled(new Vector2(tx, ty),
            new Vector2(tx + bw2, ty + bh2),
            SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.85f)),
            bh2 * 0.5f);
        dl.AddText(new Vector2(tx + 8f * scale, ty + (bh2 - lineH) * 0.5f),
            white, badge);
        dl.AddText(new Vector2(tx + bw2 + 12f * scale,
                ty + (bh2 - lineH) * 0.5f), subWhite, meta);

        var titleY = ty + bh2 + lineH * 0.45f;
        var titleW = MathF.Min(ImGui.CalcTextSize(title).X
            * (titleSize / lineH), bw * 0.72f);
        var displayTitle = title;
        while (displayTitle.Length > 4
               && ImGui.CalcTextSize(displayTitle).X * (titleSize / lineH) > titleW)
        {
            displayTitle = displayTitle[..^1];
        }
        if (displayTitle.Length != title.Length)
        {
            displayTitle = displayTitle.TrimEnd() + "...";
        }
        dl.AddText(font, titleSize, new Vector2(tx, titleY), white, displayTitle);
    }

    /// <summary>Admin announcement editor - create (id -1) or update; fields seed once per target, Publish/Delete run on a task.</summary>
    private void DrawAnnouncementEditor(Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var editing = _viewingAnnouncementId.GetValueOrDefault(-1);
        var isNew = editing <= 0;

        // Never seed buffers from a miss - an empty form would clobber the row on save.
        if (!isNew && FindAnnouncementAnywhere(editing) == null)
        {
            if (_announcements.IsLoading)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
                return;
            }
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper,
                "Announcement unavailable",
                "This article was removed or is not published yet.");
            if (SpheneUI.Controls.SegmentButton("Back to News##ann-edit-gone",
                    FontAwesomeIcon.ArrowLeft, accent: accent))
            {
                NavigateBack();
            }
            return;
        }
        SeedAnnouncementEditor(editing);

        if (_editorSuccess)
        {
            _editorSuccess = false;
            _editorSeededId = long.MinValue;
            NavigateBack();
            return;
        }

        _announcementComposer.MentionProvider ??= AnnouncementMentionCandidates;

        SpheneUI.Layout.PageHeader(isNew ? "New Announcement" : "Edit Announcement",
            "announcement-editor", () =>
        {
            SpheneUI.Text.Colored(
                isNew ? "New Announcement" : "Edit Announcement",
                SpheneUI.Colors.TextPrimary);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
            SpheneUI.Text.MutedWrapped(
                "The body toolbar covers bold, italic, spoilers, callouts, tables, lists, links, sizes, colors, emoji, image uploads and @mentions. Banner art can upload straight into the media store via the Image Studio.",
                ImGui.GetCursorPosX() + 360f * scale);
        });

        var availW = ImGui.GetContentRegionAvail().X;
        if (availW >= 620f * scale)
        {
            using var columns = SpheneUI.Layout.BeginWeightedCardColumns(
                "##ann-editor-cols", [0.58f, 0.42f]);
            if (columns)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                DrawAnnouncementEditorForm();
                ImGui.TableSetColumnIndex(1);
                DrawAnnouncementEditorPreview(accent);
            }
        }
        else
        {
            DrawAnnouncementEditorForm();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawAnnouncementEditorPreview(accent);
        }

        if (_editorError is { } editorError)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Colored(editorError, SpheneUI.Colors.Danger);
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        var busy = _editorBusy;
        var submitLabel = isNew
            ? (_editorDraft ? "Save draft" : "Publish")
            : "Save";
        if (SpheneUI.Controls.PrimaryButton(
                $"{submitLabel}##ann-submit",
                FontAwesomeIcon.Upload, accent: accent, enabled: !busy))
        {
            SubmitAnnouncementEditor(editing);
        }
        ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        if (SpheneUI.Controls.SegmentButton("Cancel##ann-submit",
                enabled: !busy))
        {
            NavigateBack();
        }
        if (!isNew)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            var deleting = editing;
            if (SpheneUI.Controls.Button("Delete##ann-submit", danger: true)
                && !busy)
            {
                _announcementDeleteConfirm.Open(() => DeleteAnnouncement(deleting));
            }
        }
        if (busy)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            SpheneUI.Text.Muted("Saving...");
        }
    }

    /// <summary>Left editor column - the content card plus the publishing card.</summary>
    private void DrawAnnouncementEditorForm()
    {
        var scale = SpheneUI.Scale;
        SpheneUI.Layout.SectionCard(() =>
        {
            SpheneUI.Text.Muted("Title");
            SpheneUI.Controls.InputText("##ann-title", ref _editorTitle, 200);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Muted("Category");
            SpheneUI.Controls.Segmented("##ann-category", ref _editorCategory,
                AnnouncementCategoryLabels);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Muted("Summary · shown on the news card");
            SpheneUI.Controls.InputText("##ann-summary", ref _editorSummary, 500);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Muted("Body");
            var composerError = _announcementComposer.Draw("##ann-body",
                ref _editorBody, 16000, 260f * scale);
            if (!string.IsNullOrEmpty(composerError))
            {
                SpheneUI.Text.Colored(composerError, SpheneUI.Colors.Danger);
            }
        }, title: "Content", icon: FontAwesomeIcon.Edit,
            description: "Markdown body with toolbar, uploads, mentions and preview.");

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.SectionCard(() =>
        {
            SpheneUI.Text.Muted("Banner image · https URL or uploaded media");
            var iconW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Image).X
                + SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Times).X
                + SpheneUI.Spacing.X4.Scaled;
            _ = SpheneUI.Controls.InputTextWithHint("##ann-banner",
                "https:// or media:hash", ref _editorBanner, 500,
                trailingWidth: iconW,
                preferredWidth: MathF.Max(140f * scale,
                    SpheneUI.Controls.BoundedAvailX() - iconW - SpheneUI.Spacing.X4.Scaled));
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Image))
            {
                PickAnnouncementBanner();
            }
            SpheneUI.AttachTooltip("Pick in the Image Studio - uploads to the media store");
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            using (ImRaii.Disabled(string.IsNullOrEmpty(_editorBanner)))
            {
                if (SpheneUI.Icons.Button(FontAwesomeIcon.Times))
                {
                    _editorBanner = string.Empty;
                }
            }
            SpheneUI.AttachTooltip("Clear banner");

            var bannerBytes = _announcements.GetCachedImage(_editorBanner);
            if (bannerBytes != null)
            {
                var wrap = SpheneUI.Media.Texture("ann-editor-banner", bannerBytes);
                if (wrap != null)
                {
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    var bw = SpheneUI.Controls.BoundedAvailX();
                    var bh = MathF.Min(bw * 0.30f, 90f * scale);
                    ImGui.Dummy(new Vector2(bw, bh));
                    SpheneUI.Media.ImageInRect(ImGui.GetWindowDrawList(), wrap,
                        ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), ImageFit.Cover,
                        rounding: 8f * scale);
                }
            }
            else if (!string.IsNullOrWhiteSpace(_editorBanner))
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
                SpheneUI.Text.Muted("Resolving banner image...");
            }

            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.Muted("Read-more link URL · optional");
            SpheneUI.Controls.InputText("##ann-link", ref _editorLink, 500);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Controls.Toggle("Pin to top##ann-field", ref _editorPinned);
            SpheneUI.Controls.Toggle("Keep as draft##ann-field", ref _editorDraft);
        }, title: "Publishing", icon: FontAwesomeIcon.PaperPlane,
            description: "Hero art, outbound link and publish state.");
    }

    /// <summary>Right column - live article preview via the reader's hero and shared markdown pipeline.</summary>
    private void DrawAnnouncementEditorPreview(Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        SpheneUI.Layout.SectionCard(() =>
        {
            var previewTitle = string.IsNullOrWhiteSpace(_editorTitle)
                ? "Untitled announcement" : _editorTitle;
            var badge = _editorDraft ? "Draft"
                : AnnouncementCategoryLabels[_editorCategory];
            var badgeColor = _editorDraft
                ? SpheneUI.Colors.TextMuted
                : AnnouncementBadgeColor(AnnouncementCategories[_editorCategory]);

            var bannerBytes = _announcements.GetCachedImage(_editorBanner);
            var wrap = bannerBytes != null
                ? SpheneUI.Media.Texture("ann-editor-banner", bannerBytes) : null;
            if (wrap != null)
            {
                var dl = ImGui.GetWindowDrawList();
                var bw = ImGui.GetContentRegionAvail().X;
                var bh = MathF.Min(bw * 0.30f, 120f * scale);
                ImGui.Dummy(new Vector2(bw, bh));
                DrawAnnouncementHero(dl, ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
                    wrap, badge, badgeColor, previewTitle, "Preview");
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            }
            else
            {
                SpheneUI.Text.Colored(badge, badgeColor);
                SpheneUI.Text.SectionHeader(previewTitle);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            }

            if (string.IsNullOrWhiteSpace(_editorBody))
            {
                SpheneUI.Text.Muted("Start writing to see the article preview.");
            }
            else
            {
                MarkdownRenderer.RenderMarkdown(_editorBody,
                    ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X,
                    url => url.StartsWith("media:", StringComparison.Ordinal)
                        ? MarkdownComposer.MediaImageSource(url)
                        : Task.FromResult<byte[]?>(_announcements.GetCachedImage(url)));
                EntityChipList.Draw(_editorBody);
            }

            if (!string.IsNullOrWhiteSpace(_editorLink))
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                if (SpheneUI.Controls.SegmentButton("Read more##ann-preview-link",
                        FontAwesomeIcon.ExternalLinkAlt, accent: accent))
                {
                    Util.OpenLink(_editorLink);
                }
            }
        }, title: "Preview", icon: FontAwesomeIcon.Eye,
            description: "Exactly what readers get - hero, body and link.");
    }

    /// <summary>Studio pick + media-store upload for the hero banner (announcement-banner crop: 3:1, 1200w).</summary>
    private void PickAnnouncementBanner()
    {
        if (_bannerPickTask is { IsCompleted: false }
            || Components.MarkdownComposer.StudioPicker is not { } picker)
        {
            return;
        }
        _bannerPickTask = picker(PhotoStudioTarget.AnnouncementBanner);
        _ = Task.Run(async () =>
        {
            var bytes = await _bannerPickTask.ConfigureAwait(false);
            _bannerPickTask = null;
            if (bytes == null)
            {
                return;
            }
            var hash = await _communityMedia
                .UploadImageAsync(bytes, "image/png", CancellationToken.None)
                .ConfigureAwait(false);
            if (hash == null)
            {
                _editorError = "Banner upload to the media store failed.";
                return;
            }
            _editorBanner = $"media:{hash}";
        });
    }

    /// <summary>Mention typeahead candidates - the paired friend list.</summary>
    private IEnumerable<MarkdownComposer.MentionCandidate> AnnouncementMentionCandidates()
        => _pairManager.DirectPairs.Select(p
            => new MarkdownComposer.MentionCandidate(p.UserData.UID,
                p.UserData.AliasOrUID, "Friend"));

    /// <summary>Seeds the editor buffers once per target (-1 = blank create).</summary>
    private void SeedAnnouncementEditor(long editing)
    {
        if (_editorSeededId == editing)
        {
            return;
        }
        _editorSeededId = editing;
        _editorError = null;
        _editorSuccess = false;
        AnnouncementDto? src = editing > 0
            ? FindAnnouncementAnywhere(editing)
            : null;
        _editorTitle = src?.Title ?? string.Empty;
        _editorSummary = src?.Summary ?? string.Empty;
        _editorBody = src?.Body ?? string.Empty;
        _editorBanner = src?.BannerImageUrl ?? string.Empty;
        _editorLink = src?.LinkUrl ?? string.Empty;
        _editorPinned = src?.IsPinned ?? false;
        _editorDraft = src?.IsDraft ?? editing <= 0;
        _editorCategory = 0;
        if (src?.Category is { } cat)
        {
            for (var i = 0; i < AnnouncementCategories.Length; i++)
            {
                if (string.Equals(AnnouncementCategories[i], cat,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _editorCategory = i;
                    break;
                }
            }
        }
    }

    /// <summary>Announcement lookup across the public list and the draft-inclusive admin list.</summary>
    private AnnouncementDto? FindAnnouncementAnywhere(long id)
    {
        foreach (var a in _announcements.Items)
        {
            if (a.Id == id)
            {
                return a;
            }
        }
        foreach (var a in _announcements.StaffItems)
        {
            if (a.Id == id)
            {
                return a;
            }
        }
        return null;
    }

    /// <summary>Client-side mirror of the server guards · errors land inline.</summary>
    private string? ValidateAnnouncementEditor()
    {
        if (string.IsNullOrWhiteSpace(_editorTitle) || _editorTitle.Length > 200)
        {
            return "A title of up to 200 characters is required.";
        }
        if (_editorBody.Length > 16000)
        {
            return $"The body is {_editorBody.Length - 16000} characters over the 16000 limit.";
        }
        if (!IsValidBannerRef(_editorBanner))
        {
            return "Banner must be an https:// or http:// URL, an uploaded media: reference, or stay empty.";
        }
        if (!IsHttpUrl(_editorLink))
        {
            return "Link URL must start with https:// or http:// (or stay empty).";
        }
        return null;
    }

    private static bool IsHttpUrl(string? url)
        => string.IsNullOrWhiteSpace(url)
           || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Client mirror of the server rule - banner refs additionally accept media-store images: media:{40-hex}.</summary>
    private static bool IsValidBannerRef(string? url)
    {
        if (IsHttpUrl(url)) return true;
        if (url == null || url.Length != 46
            || !url.StartsWith("media:", StringComparison.Ordinal))
        {
            return false;
        }
        for (var i = 6; i < url.Length; i++)
        {
            var c = url[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return true;
    }

    private void SubmitAnnouncementEditor(long editing)
    {
        _editorError = ValidateAnnouncementEditor();
        if (_editorError != null)
        {
            return;
        }
        _editorBusy = true;
        var dto = new AnnouncementUpsertDto(editing <= 0 ? 0 : editing,
            _editorTitle.Trim(), _editorSummary.Trim(), _editorBody,
            AnnouncementCategories[_editorCategory],
            string.IsNullOrWhiteSpace(_editorBanner) ? null : _editorBanner.Trim(),
            string.IsNullOrWhiteSpace(_editorLink) ? null : _editorLink.Trim(),
            _editorPinned, _editorDraft);
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = editing <= 0
                    ? await _apiController.AdminCreateAnnouncement(dto)
                        .ConfigureAwait(false) is > 0
                    : await _apiController.AdminUpdateAnnouncement(dto)
                        .ConfigureAwait(false);
                if (ok)
                {
                    await _announcements.Refresh().ConfigureAwait(false);
                    await _announcements.RefreshStaff().ConfigureAwait(false);
                    _editorSuccess = true;
                }
                else
                {
                    _editorError = "The server rejected the announcement.";
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Announcement save failed");
                _editorError = "Save failed - see log for details.";
            }
            finally
            {
                _editorBusy = false;
            }
        });
    }

    private void DeleteAnnouncement(long id)
    {
        _editorBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await _apiController.AdminDeleteAnnouncement(id)
                        .ConfigureAwait(false))
                {
                    await _announcements.Refresh().ConfigureAwait(false);
                    await _announcements.RefreshStaff().ConfigureAwait(false);
                    _editorSuccess = true;
                }
                else
                {
                    _editorError = "The server rejected the delete.";
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Announcement delete failed");
                _editorError = "Delete failed - see log for details.";
            }
            finally
            {
                _editorBusy = false;
            }
        });
    }

    private const int CommunityPeopleTabIndex = 7;
    /// <summary>Warm-listing revalidation for the Discover directory while its surface is open.</summary>
    private static readonly TimeSpan DirectoryRevalidation = TimeSpan.FromSeconds(60);
    private int _communityTab;
    private bool _peopleSurfaceActive;
    private readonly List<SpheneUI.Controls.TabItem> _communityTabItems = [];
    private readonly List<SyncshellCommunityFeedItemDto> _communityFeedScratch = [];

    /// <summary>Fixed page chrome drawn above the scroll child; returns the consumed height (0 for pages without fixed chrome).</summary>
    private float PageFixedChrome(Vector2 contentMin, Vector4 accentMe,
        Vector4 accentCommunity)
    {
        var pad = SpheneUI.Spacing.PagePadding.Scaled;
        ImGui.SetCursorScreenPos(contentMin + new Vector2(pad, pad));
        var heroHost = new SpheneUI.Profile.HeroHost(contentMin,
            new Vector2(ImGui.GetWindowPos().X + ImGui.GetWindowSize().X,
                contentMin.Y));
        // Re-anchor the line origin to the content edge - wrapped lines and TabBar would snap back under the rail.
        var chromeIndent = SpheneUI.Layout.FlowIndentTo(contentMin.X + pad);
        switch (_activePage)
        {
            case SpheneHubPage.Community:
                DrawCommunityBanner(accentCommunity, heroHost);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                DrawCommunityTabs(accentCommunity);
                break;
            case SpheneHubPage.PublicProfile:
                DrawPublicProfileChrome(accentCommunity, heroHost);
                break;
            case SpheneHubPage.Profile:
                DrawProfileChrome(accentMe, heroHost);
                break;
            case SpheneHubPage.Friends:
                if (_viewingFriend is { } friendPair)
                {
                    DrawFriendChrome(friendPair, accentCommunity, heroHost);
                }
                else
                {
                    DrawFriendsToolbar(accentCommunity);
                }
                break;
            case SpheneHubPage.News:
                if (_viewingAnnouncementId == null && !_announcementEditMode)
                {
                    DrawNewsChrome(accentMe);
                }
                break;
            case SpheneHubPage.ProfileStyle:
                DrawStyleChrome(accentMe);
                break;
            default:
                SpheneUI.Layout.FlowUnindent(chromeIndent);
                return 0f;
        }
        var fixedBottom = ImGui.GetCursorScreenPos().Y;
        SpheneUI.Layout.FlowUnindent(chromeIndent);
        return fixedBottom - contentMin.Y;
    }

    /// <summary>Community - the hub where syncshell content lands: identity banner, tab strip, feed underneath.</summary>
    private void DrawCommunityPage(Vector4 accent)
    {
        _communityFeed.EnsureRequested();
        DrawCommunityMainColumn(_communityFeed.Items, accent);
    }

    private readonly List<(GroupFullInfoDto Group, List<Pair> Members, int Online)> _communityShells = [];

    private void DrawCommunityGathering(Vector4 accent)
    {
        if (!_apiController.IsConnected) return;

        SpheneUI.Layout.SectionCard(() =>
        {
            _communityShells.Clear();
            foreach (var entry in _pairManager.GroupPairs)
            {
                if (entry.Key.Group != null)
                {
                    _communityShells.Add((entry.Key, entry.Value, ShellPresence(entry.Key, entry.Value).Online));
                }
            }
            if (_communityShells.Count == 0)
            {
                if (SpheneUI.Layout.FeatureTile("community-discover", FontAwesomeIcon.Compass, accent,
                        "Discover communities", "Browse the public directory"))
                {
                    NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null));
                }
                return;
            }
            _communityShells.Sort(static (a, b) =>
            {
                var order = b.Online.CompareTo(a.Online);
                if (order != 0) return order;
                order = StringComparer.OrdinalIgnoreCase.Compare(a.Group.GroupAliasOrGID, b.Group.GroupAliasOrGID);
                return order != 0 ? order : StringComparer.Ordinal.Compare(a.Group.Group.GID, b.Group.Group.GID);
            });

            var width = SpheneUI.Controls.BoundedAvailX();
            var gap = SpheneUI.Spacing.Inline.Scaled;
            var columns = Math.Clamp((int)((width + gap) / (SpheneUI.Metrics.GridMinCell + gap)), 1, 2);
            var shown = Math.Min(columns, _communityShells.Count);
            var cellWidth = MathF.Max(1f, (width - gap * (shown - 1)) / shown);
            for (var i = 0; i < shown; i++)
            {
                if (i > 0) ImGui.SameLine(0f, gap);
                var shell = _communityShells[i];
                DrawShellRow(shell.Group, shell.Members, cellWidth, areaBound: false);
            }
        }, title: "Your communities", icon: FontAwesomeIcon.Users, accentColor: accent,
            actions: (FontAwesomeIcon.ArrowRight, "View all syncshells",
                () => NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null))));

    }

    private void OpenCommunityComposer()
    {
        if (!EditingOwnChronicle) StartNewChronicle();
        NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null, SubPage: 2));
    }

    private int _overviewFeedTab;
    private static readonly SpheneUI.Controls.TabItem[] OverviewFeedTabs =
    [
        new(FontAwesomeIcon.Clock, "Recent Activity"),
        new(FontAwesomeIcon.WandMagicSparkles, "For You")
    ];

    private int _communityActivityTab;
    private static readonly SpheneUI.Controls.TabItem[] CommunityActivityTabs =
    [
        new(FontAwesomeIcon.Bolt, "All"),
        new(FontAwesomeIcon.Comments, "Comments"),
        new(FontAwesomeIcon.Heart, "Reactions"),
        new(FontAwesomeIcon.CalendarCheck, "Sign-ups")
    ];

    private void DrawCommunityOverview(IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent)
    {
        var bodyBottom = ImGui.GetCursorScreenPos().Y + ImGui.GetContentRegionAvail().Y;
        if (SpheneUI.Controls.BoundedAvailX() < 740f * SpheneUI.Scale)
        {
            DrawRecentActivity(items, accent, bodyBottom);
            return;
        }

        using var columns = SpheneUI.Layout.BeginCardColumns("##community-overview-columns", 2);
        if (!columns) return;
        ImGui.TableSetupColumn("Activity", ImGuiTableColumnFlags.WidthStretch, 3f);
        ImGui.TableSetupColumn("Communities", ImGuiTableColumnFlags.WidthStretch, 2f);
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        DrawRecentActivity(items, accent, bodyBottom);
        ImGui.TableSetColumnIndex(1);
        DrawCommunityGathering(accent);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.CardGap);
        DrawCommunityPeopleCard(accent);
    }

    private void DrawRecentActivity(IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent, float bodyBottom)
    {
        var composeLabel = EditingOwnChronicle ? "Continue your Chronicle" : "Write a Chronicle";
        (FontAwesomeIcon, string, Action) communities = (FontAwesomeIcon.Users, "Your communities",
            () => NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null)));
        SpheneUI.Layout.SectionCard(() =>
        {
            var selected = SpheneUI.Controls.TabBar("overview-stream", OverviewFeedTabs, _overviewFeedTab, accent);
            if (selected >= 0) _overviewFeedTab = selected;
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

            var activity = _overviewFeedTab == 0;
            var height = MathF.Max(1f, bodyBottom - ImGui.GetCursorScreenPos().Y
                - SpheneUI.Spacing.CardPadding.Scaled - ImGui.GetStyle().ItemSpacing.Y);
            var scrollId = activity ? "##overview-activity-scroll" : "##overview-foryou-scroll";
            if (SpheneUI.Layout.BeginScrollArea(scrollId, new Vector2(0f, height),
                    contentPadding: Vector2.Zero, chainWheel: false))
            {
                if (activity)
                {
                    DrawCommunityCardFeed(items, accent, only: null);
                    DrawCommunityLoadMore(accent);
                }
                else
                {
                    DrawForYouFeed(accent);
                }
            }
            SpheneUI.Layout.EndScrollArea();
        }, title: "Community feed", icon: FontAwesomeIcon.Newspaper, accentColor: accent,
            actions: _apiController.IsConnected
                ? [communities, (FontAwesomeIcon.FeatherAlt, composeLabel, OpenCommunityComposer)]
                : [communities]);
    }

    /// <summary>Left column: Highlights + heading + the tab's feed layout + cursor paging.</summary>
    private void DrawCommunityMainColumn(
        IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent)
    {
        switch (_communityTab)
        {
            case 0:
                DrawCommunityOverview(items, accent);
                return;
            case 2:
                SpheneUI.Layout.SectionCard(() =>
                        DrawCommunityPhotos(items, accent),
                    title: "Photos", icon: FontAwesomeIcon.Images,
                    accentColor: accent);
                break;
            case 3:
                SpheneUI.Layout.SectionCard(() =>
                        DrawCommunityEvents(items, accent),
                    title: "Upcoming events", icon: FontAwesomeIcon.CalendarAlt,
                    accentColor: accent);
                break;
            case 5:
                SpheneUI.Layout.SectionCard(() =>
                        DrawCommunityActivity(items, accent),
                    title: "Activity", icon: FontAwesomeIcon.Bolt,
                    accentColor: accent);
                break;
            case 6:
                DrawFollowingFeed(accent);
                return;
            case 7:
                DrawPeopleSearch(accent);
                return;
            default:
                var only = CommunityTabKind(_communityTab);
                var isBlog = only == SyncshellFeedItemKind.Blog;
                SpheneUI.Layout.SectionCard(() =>
                        DrawCommunityCardFeed(items, accent, only),
                    title: isBlog ? "Latest Chronicles" : "Latest news",
                    icon: isBlog ? FontAwesomeIcon.BookOpen : FontAwesomeIcon.Bullhorn,
                    accentColor: accent);
                break;
        }

        DrawCommunityLoadMore(accent);
    }

    /// <summary>
    /// Cursor-paged stream tail - sentinel auto-loads the next page; loading hint in flight,
    /// failed page shows warning + retry (no auto-retry loop).
    /// </summary>
    private static void DrawFeedLoadTail(string id, bool hasMore, bool loading,
        bool failed, Func<Task> load, Vector4 accent)
    {
        if (!hasMore) return;
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        // Fixed-height tail so the scroll range never oscillates - a shrinking range clamps ScrollY (the "list snaps back" jump).
        if (failed)
        {
            SpheneUI.Text.Colored("Couldn't load more.", SpheneUI.Palette.Warning);
            ImGui.SameLine(0f, SpheneUI.Spacing.X4);
            using var pushId = ImRaii.PushId(id);
            if (SpheneUI.Text.Link("Retry", accent))
            {
                _ = load();
            }
            return;
        }
        if (loading)
        {
            SpheneUI.Loading.Inline(SpheneLoadingTheme.Community, "Loading more community memories");
            return;
        }
        ImGui.Dummy(new Vector2(1f, ImGui.GetTextLineHeightWithSpacing()));
        var remain = ImGui.GetScrollMaxY() - ImGui.GetScrollY();
        if (remain <= ImGui.GetWindowHeight() * 1.3f)
        {
            _ = load();
        }
    }

    private void DrawCommunityLoadMore(Vector4 accent)
        => DrawFeedLoadTail("commmore", _communityFeed.HasMore,
            _communityFeed.IsLoading, _communityFeed.PageFailed,
            _communityFeed.LoadMoreAsync, accent);

    /// <summary>Content type per card-feed tab; own-layout tabs map to null.</summary>
    private static SyncshellFeedItemKind? CommunityTabKind(int tab) => tab switch
    {
        1 => SyncshellFeedItemKind.News,
        4 => SyncshellFeedItemKind.Blog,
        _ => null,
    };

    /// <summary>Community identity and live membership totals, with feed and discovery actions on the title row.</summary>
    private void DrawCommunityBanner(Vector4 accent,
        SpheneUI.Profile.HeroHost host)
    {
        var scale = SpheneUI.Scale;
        var dl = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var w = SpheneUI.Controls.BoundedAvailX();
        var pad = SpheneUI.Spacing.PagePadding.Scaled;
        var lineH = ImGui.GetTextLineHeight();
        var plate = 32f * scale;

        var bannerH = pad + plate + 6f * scale + lineH + pad;
        // Reserve only the height below the cursor or the flow gains phantom pad under the hairline.
        ImGui.Dummy(new Vector2(w, bannerH - pad));

        var bMin = host.Min;
        var bMax = new Vector2(host.Max.X, host.Min.Y + bannerH);
        var surface = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
        var (deep, hi) = SpheneUI.Colors.AccentRamp(accent);
        SpheneUI.Media.FillRoundedGradient(dl, bMin, bMax,
            SpheneUI.ColorUtils.WithAlpha(deep, 0.16f),
            SpheneUI.ColorUtils.WithAlpha(hi, 0.09f),
            surface, surface, 0f);
        var fadeH = bannerH * 0.45f;
        SpheneUI.Media.FillRoundedGradient(dl,
            new Vector2(bMin.X, bMax.Y - fadeH), bMax,
            SpheneUI.ColorUtils.WithAlpha(surface, 0f),
            SpheneUI.ColorUtils.WithAlpha(surface, 0f),
            surface, surface, 0f);
        dl.AddLine(new Vector2(bMin.X, bMax.Y), bMax,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                SpheneUI.Colors.Border, 0.4f)));

        var tx = min.X;
        var ty = min.Y;
        SpheneUI.Layout.SlotIcon(dl, new Vector2(tx, ty), plate,
            FontAwesomeIcon.Users, new Vector4(1f, 1f, 1f, 0.92f));
        using (SpheneUI.DisplayFont.Push())
        {
            var titleH = ImGui.CalcTextSize("Community").Y;
            dl.AddText(new Vector2(tx + plate + 10f * scale, ty + (plate - titleH) * 0.5f),
                SpheneUI.ColorUtils.ToU32(Vector4.One), "Community");
        }
        var (shells, members, online) = CommunityStats();
        var presence = $"{shells} {(shells == 1 ? "community" : "communities")} · {members} {(members == 1 ? "member" : "members")} · {online} online";
        dl.AddText(new Vector2(tx, ty + plate + 6f * scale),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextSecondary),
            SpheneUI.Text.Ellipsize(presence, w));

        // Last-refresh stamp under the action buttons - the same spot the removed
        // tab-row button used to occupy, but passive: relative time from the feed
        // store's first-page apply, "refreshing..." while a fetch is in flight.
        var lastUtc = _communityFeed.LastRefreshedUtc;
        var stamp = _communityFeed.IsLoading
            ? "refreshing..."
            : lastUtc == DateTime.MinValue
                ? null
                : $"updated {FeedItemRow.RelativeTime(lastUtc, withSeconds: true)}";
        if (stamp != null)
        {
            var stampW = ImGui.CalcTextSize(stamp).X;
            dl.AddText(new Vector2(bMax.X - pad - stampW, ty + plate + 6f * scale),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextSecondary), stamp);
        }

        var refreshW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.SyncAlt).X;
        var discoverW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Compass).X;
        var gap = SpheneUI.Spacing.Inline.Scaled;
        var buttonsX = bMax.X - pad - refreshW - gap - discoverW;
        ImGui.SetCursorScreenPos(new Vector2(buttonsX, min.Y));
        using (ImRaii.Disabled(_communityFeed.IsLoading))
        {
            if (SpheneUI.Icons.Button(FontAwesomeIcon.SyncAlt))
            {
                // Union of the old banner+tab-row buttons: mark both stores stale
                // (ForYou refetches lazily on its next render) and kick the visible
                // main feed's first-page fetch right away.
                _communityFeed.Invalidate();
                _ = _communityFeed.Refresh();
            }
        }
        SpheneUI.AttachTooltip("Refresh feed");
        ImGui.SameLine(0f, gap);
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Compass))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null));
        }
        SpheneUI.AttachTooltip("Discover communities");
        ImGui.SetCursorScreenPos(min + new Vector2(0f, bannerH));
    }

    /// <summary>Content-type filter strip - labels collapse to icon-only before clipping; tab switches ride HubLocation sub-state.</summary>
    private void DrawCommunityTabs(Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        Span<(FontAwesomeIcon Icon, string Label)> tabs =
        [
            (FontAwesomeIcon.Home, "Overview"),
            (FontAwesomeIcon.Bullhorn, "News"),
            (FontAwesomeIcon.Images, "Photos"),
            (FontAwesomeIcon.Calendar, "Events"),
            (FontAwesomeIcon.BookOpen, "Chronicles"),
            (FontAwesomeIcon.Bolt, "Activity"),
            (FontAwesomeIcon.Rss, "Following"),
            (FontAwesomeIcon.Users, "People"),
        ];

        var needed = 0f;
        foreach (var (icon, label) in tabs)
        {
            float iconW;
            using (SpheneUI.Icons.PushFont())
            {
                iconW = ImGui.CalcTextSize(icon.ToIconString()).X;
            }
            needed += iconW + 5f * scale + ImGui.CalcTextSize(label).X + 22f * scale;
        }
        var iconOnly = needed > SpheneUI.Controls.BoundedAvailX();

        _communityTabItems.Clear();
        foreach (var (icon, label) in tabs)
        {
            _communityTabItems.Add(new SpheneUI.Controls.TabItem(icon,
                iconOnly ? string.Empty : label, Tooltip: label));
        }
        var hit = SpheneUI.Controls.TabBar("community-feed", _communityTabItems, _communityTab, accent);
        if (hit >= 0 && hit != _communityTab)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Community, null, null, hit));
        }
    }

    private readonly HashSet<string> _memberUidScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _onlineUidScratch = new(StringComparer.Ordinal);

    /// <summary>
    /// Folds one syncshell into member/online UID sets - members = roster keys + member pairs + self,
    /// online = distinct online pair UIDs + self.
    /// </summary>
    private void CollectPresence(GroupFullInfoDto group, List<Pair> pairs)
    {
        foreach (var uid in group.GroupPairUserInfos.Keys)
        {
            _memberUidScratch.Add(uid);
        }
        foreach (var pair in pairs)
        {
            _memberUidScratch.Add(pair.UserData.UID);
            if (pair.IsOnline)
            {
                _onlineUidScratch.Add(pair.UserData.UID);
            }
        }
        var self = _apiController.UID;
        if (!string.IsNullOrEmpty(self))
        {
            _memberUidScratch.Add(self);
            if (_apiController.IsConnected)
            {
                _onlineUidScratch.Add(self);
            }
        }
    }

    private (int Members, int Online) ShellPresence(GroupFullInfoDto group, List<Pair> pairs)
    {
        _memberUidScratch.Clear();
        _onlineUidScratch.Clear();
        CollectPresence(group, pairs);
        return (_memberUidScratch.Count, _onlineUidScratch.Count);
    }

    /// <summary>Same counts aggregated across every joined syncshell - counted once per person.</summary>
    private (int Members, int Online) TotalPresence()
    {
        _memberUidScratch.Clear();
        _onlineUidScratch.Clear();
        foreach (var kv in _pairManager.GroupPairs)
        {
            CollectPresence(kv.Key, kv.Value);
        }
        return (_memberUidScratch.Count, _onlineUidScratch.Count);
    }

    /// <summary>Real membership numbers - the same counts the Syncshells overview reports.</summary>
    private (int Shells, int Members, int Online) CommunityStats()
    {
        var (members, online) = TotalPresence();
        return (_pairManager.GroupPairs.Count, members, online);
    }

    /// <summary>"For You" tab - the server-ranked digest slice (engagement vs recency, followed authors boosted), no paging.</summary>
    private void DrawForYouFeed(Vector4 accent)
    {
        _communityFeed.EnsureForYouRequested();
        var items = _communityFeed.ForYouItems;
        if (items.Count == 0)
        {
            if (_communityFeed.ForYouLoading) DrawCommunitySkeleton();
            else if (_communityFeed.ForYouRefreshFailed)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                    "Feed unavailable", "Your For You digest could not be loaded.",
                    "Retry", () => _ = _communityFeed.RefreshForYou(),
                    FontAwesomeIcon.SyncAlt, accent);
            }
            else
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.WandMagicSparkles,
                    "Nothing for you yet",
                    "Posts buzzing in your communities and by people you follow land here.",
                    "Find people",
                    () => NavigateTo(new HubLocation(SpheneHubPage.Community, null, null, 7)),
                    FontAwesomeIcon.Users, accent);
            }
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) SpheneUI.Layout.ItemSeparator();
            // NSFW-author rows redact at read time - a settings flip applies the same frame.
            var item = _publicProfiles.RedactIfNsfw(items[i]);
            if (FeedItemRow.Draw($"commfy-{item.Kind}-{item.GroupGID}-{item.Id}-{item.ActorUid}",
                    item, "hub:", fallbackAccent: accent,
                    onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                    shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
            {
                NavigateFeedItem(item);
            }
        }
    }

    /// <summary>Unified feed list - Overview plus News/Blog tabs in compact identity-first rows.</summary>
    private void DrawCommunityCardFeed(
        IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent,
        SyncshellFeedItemKind? only)
    {
        var any = false;
        foreach (var raw in items)
        {
            // Comment/reaction/RSVP rows on the viewer's own content live in the Activity tab, never a content feed.
            if (raw.Kind is SyncshellFeedItemKind.Comment
                or SyncshellFeedItemKind.Reaction or SyncshellFeedItemKind.Rsvp
                || (only.HasValue && raw.Kind != only.Value))
            {
                continue;
            }
            if (any)
            {
                SpheneUI.Layout.ItemSeparator();
            }
            var item = _publicProfiles.RedactIfNsfw(raw);
            if (FeedItemRow.Draw($"commfeed-{item.Kind}-{item.Id}-{item.ActorUid}",
                    item, "hub:", fallbackAccent: accent,
                    onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                    shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
            {
                NavigateFeedItem(item);
            }
            any = true;
        }
        if (any)
        {
            return;
        }
        if (_communityFeed.IsLoading && items.Count == 0)
        {
            DrawCommunitySkeleton();
            return;
        }
        if (items.Count == 0)
        {
            DrawCommunityFeedEmpty(accent);
            return;
        }
        var (icon, title, hint) = only switch
        {
            SyncshellFeedItemKind.News => (FontAwesomeIcon.Bullhorn,
                "No news yet", "Posts your syncshells publish land here."),
            SyncshellFeedItemKind.Blog => (FontAwesomeIcon.BookOpen,
                "No Chronicles", "Chronicles from people you are connected to land here."),
            _ => (FontAwesomeIcon.Newspaper,
                "Nothing in this tab", "News, photos and events from your joined and followed syncshells land here."),
        };
        SpheneUI.Layout.EmptyState(icon, title, hint, accent: accent);
    }

    /// <summary>Photos tab - square-thumb grid over feed photo rows; click deep-links into the owning shell's gallery viewer.</summary>
    private void DrawCommunityPhotos(
        IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent)
    {
        var photos = _communityFeedScratch;
        photos.Clear();
        foreach (var item in items)
        {
            if (item.Kind == SyncshellFeedItemKind.Photo)
            {
                photos.Add(item);
            }
        }
        if (photos.Count == 0)
        {
            if (_communityFeed.IsLoading && items.Count == 0)
            {
                DrawCommunitySkeleton();
            }
            else if (items.Count == 0)
            {
                DrawCommunityFeedEmpty(accent);
            }
            else
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Images, "No photos",
                    "Photos shared in your syncshells land here.", accent: accent);
            }
            return;
        }

        var scale = SpheneUI.Scale;
        var tile = 148f * scale * SpheneUI.Density.Factor;
        var gap = SpheneUI.Spacing.X8.Scaled;
        var lineH = ImGui.GetTextLineHeight();
        var metaGap = 4f * scale;
        var cellH = tile + metaGap + lineH * 2f;
        var cols = Math.Max(1, (int)((SpheneUI.Controls.BoundedAvailX() + gap) / (tile + gap)));
        var dl = ImGui.GetWindowDrawList();

        for (var i = 0; i < photos.Count; i++)
        {
            var item = photos[i];
            var cellAccent = SyncshellCommunityView.ParseAccent(item.AccentColor) ?? accent;
            var min = ImGui.GetCursorScreenPos();
            ImGui.PushID($"commphoto-{item.GroupGID}-{item.Id}");
            var clicked = ImGui.InvisibleButton("##tile", new Vector2(tile, cellH));
            var hovered = ImGui.IsItemHovered();
            ImGui.PopID();
            var tMax = min + new Vector2(tile, tile);

            var lift = SpheneUI.Fx.HoverT(
                ImGui.GetID($"##commphoto-lift-{item.GroupGID}-{item.Id}"), hovered);
            var thumb = FeedThumb(item);
            if (thumb != null)
            {
                SpheneUI.Media.ImageInRect(dl, thumb, min, tMax, ImageFit.Cover,
                    rounding: 8f * scale, zoom: 1f + 0.05f * lift);
            }
            else
            {
                dl.AddRectFilled(min, tMax, SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(cellAccent, 0.12f)), 8f * scale);
                using (SpheneUI.Icons.PushFont())
                {
                    var glyph = FontAwesomeIcon.Image.ToIconString();
                    var gs = ImGui.CalcTextSize(glyph);
                    dl.AddText(min + (new Vector2(tile, tile) - gs) * 0.5f,
                        SpheneUI.ColorUtils.ToU32(
                            SpheneUI.ColorUtils.WithAlpha(cellAccent, 0.5f)), glyph);
                }
            }
            if (lift > 0.01f)
            {
                dl.AddRect(min, tMax, SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.25f * lift)),
                    8f * scale, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
            }

            var metaY = tMax.Y + metaGap;
            dl.PushClipRect(min, min + new Vector2(tile, cellH), true);
            dl.AddText(new Vector2(min.X, metaY),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary),
                SpheneUI.Text.Ellipsize(item.Title, tile));

            // Identity meta - the author's avatar ahead of the "actor · shell · when" line.
            var avatarD = lineH;
            var metaX = min.X;
            IDalamudTextureWrap? avatar = null;
            if (item.ActorUid != null
                && ProfileForUid(item.ActorUid) is { } actorProfile
                && !string.IsNullOrEmpty(actorProfile.Base64ProfilePicture))
            {
                avatar = SpheneUI.Media.Texture(
                    $"hub:-avatar:{item.ActorUid}:"
                        + SyncshellCommunityView.MediaVersion(null, actorProfile.Base64ProfilePicture),
                    actorProfile.ImageData.Value);
            }
            if (avatar == null && item.GroupGID != null)
            {
                avatar = ShellAvatar(item.GroupGID);
            }
            var avatarPos = new Vector2(min.X, metaY + lineH);
            if (avatar != null)
            {
                dl.AddImageRounded(avatar.Handle, avatarPos,
                    avatarPos + new Vector2(avatarD), Vector2.Zero, Vector2.One,
                    SpheneUI.ColorUtils.ToU32(Vector4.One), avatarD * 0.5f);
                dl.AddCircle(avatarPos + new Vector2(avatarD * 0.5f),
                    avatarD * 0.5f - 0.5f,
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Border));
            }
            else
            {
                SpheneUI.Media.PlaceholderInRect(dl, avatarPos,
                    avatarPos + new Vector2(avatarD), avatarD * 0.5f,
                    border: true,
                    icon: item.ActorUid != null
                        ? FontAwesomeIcon.User : FontAwesomeIcon.Users);
            }
            metaX += avatarD + 5f * scale;
            dl.AddText(new Vector2(metaX, metaY + lineH),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted),
                SpheneUI.Text.Ellipsize(FeedMeta(item), min.X + tile - metaX));
            dl.PopClipRect();

            if (hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (!string.IsNullOrWhiteSpace(item.Snippet))
                {
                    SpheneUI.AttachTooltip(item.Snippet!);
                }
            }
            if (clicked)
            {
                NavigateFeedItem(item);
            }
            if ((i + 1) % cols != 0 && i + 1 < photos.Count)
            {
                ImGui.SameLine(0f, gap);
            }
        }
    }

    /// <summary>Events tab - date-plate cards nearest-first.</summary>
    private void DrawCommunityEvents(
        IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent)
    {
        var events = _communityFeedScratch;
        events.Clear();
        foreach (var item in items)
        {
            if (item.Kind == SyncshellFeedItemKind.Event)
            {
                events.Add(item);
            }
        }
        if (events.Count == 0)
        {
            if (_communityFeed.IsLoading && items.Count == 0)
            {
                DrawCommunitySkeleton();
            }
            else if (items.Count == 0)
            {
                DrawCommunityFeedEmpty(accent);
            }
            else
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.CalendarAlt,
                    "No upcoming events", "Events your syncshells schedule land here.",
                    accent: accent);
            }
            return;
        }

        events.Sort(static (a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));
        var any = false;
        foreach (var item in events)
        {
            if (any)
            {
                SpheneUI.Layout.ItemSeparator();
            }
            if (FeedItemRow.Draw($"commev-{item.GroupGID}-{item.Id}",
                    item, "hub:",
                    fallbackAccent: SyncshellCommunityView.ParseAccent(item.AccentColor) ?? accent,
                    onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                    shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
            {
                NavigateFeedItem(item);
            }
            any = true;
        }
    }

    /// <summary>Activity tab - compact actor-centric rows on the caller's own content.</summary>
    private void DrawCommunityActivity(
        IReadOnlyList<SyncshellCommunityFeedItemDto> items, Vector4 accent)
    {
        var selected = SpheneUI.Controls.TabBar("community-activity",
            CommunityActivityTabs, _communityActivityTab, accent);
        if (selected >= 0) _communityActivityTab = selected;
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        var only = _communityActivityTab switch
        {
            1 => SyncshellFeedItemKind.Comment,
            2 => SyncshellFeedItemKind.Reaction,
            3 => SyncshellFeedItemKind.Rsvp,
            _ => (SyncshellFeedItemKind?)null,
        };
        var any = false;
        foreach (var raw in items)
        {
            if (raw.Kind is not (SyncshellFeedItemKind.Comment
                or SyncshellFeedItemKind.Reaction or SyncshellFeedItemKind.Rsvp)
                || (only.HasValue && raw.Kind != only.Value))
            {
                continue;
            }
            if (any)
            {
                SpheneUI.Layout.ItemSeparator();
            }
            var item = _publicProfiles.RedactIfNsfw(raw);
            if (FeedItemRow.Draw($"commact-{item.Kind}-{item.Id}-{item.ActorUid}",
                    item, "hub:", fallbackAccent: accent,
                    onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                    shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
            {
                NavigateFeedItem(item);
            }
            any = true;
        }
        if (any)
        {
            return;
        }
        if (_communityFeed.IsLoading && items.Count == 0)
        {
            DrawCommunitySkeleton();
        }
        else if (items.Count == 0)
        {
            DrawCommunityFeedEmpty(accent);
        }
        else
        {
            var (icon, title, hint) = only switch
            {
                SyncshellFeedItemKind.Comment => (FontAwesomeIcon.Comments,
                    "No comments yet", "Comments and replies on your posts land here."),
                SyncshellFeedItemKind.Reaction => (FontAwesomeIcon.Heart,
                    "No reactions yet", "Reactions on your posts land here."),
                SyncshellFeedItemKind.Rsvp => (FontAwesomeIcon.CalendarCheck,
                    "No sign-ups yet", "Sign-ups to your events land here."),
                _ => (FontAwesomeIcon.Bolt,
                    "No activity yet", "Comments, reactions and RSVPs on your posts land here."),
            };
            SpheneUI.Layout.EmptyState(icon, title, hint, accent: accent);
        }
    }

    private static void DrawCommunitySkeleton()
    {
        for (var i = 0; i < 3; i++)
        {
            SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
        }
    }

    /// <summary>Whole feed empty (usually no joined shells) - point at discovery.</summary>
    private void DrawCommunityFeedEmpty(Vector4 accent)
    {
        if (_communityFeed.RefreshFailed)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                "Feed unavailable", "Your community activity could not be loaded.",
                "Retry", () => _ = _communityFeed.Refresh(), FontAwesomeIcon.SyncAlt, accent);
            return;
        }
        SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper,
            "Nothing new yet",
            "News, events and photos from your joined and followed syncshells land here.",
            "Discover communities",
            () => NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null)),
            FontAwesomeIcon.Compass, accent);
    }

    private static string? CommunityFeedShellName(SyncshellCommunityFeedItemDto item)
    {
        var shell = string.IsNullOrWhiteSpace(item.GroupAlias) ? item.GroupGID : item.GroupAlias;
        return string.IsNullOrWhiteSpace(shell) ? null : shell;
    }

    /// <summary>"actor · shell · when" meta - blog rows have no shell, activity rows lead with the actor.</summary>
    private static string FeedMeta(SyncshellCommunityFeedItemDto item)
    {
        var actor = item.ActorDisplayName;
        return string.IsNullOrEmpty(actor)
            ? FeedMetaTail(item)
            : $"{actor} · {FeedMetaTail(item)}";
    }

    /// <summary>Meta line without the leading actor segment - used when the actor is a separate hit target.</summary>
    private static string FeedMetaTail(SyncshellCommunityFeedItemDto item)
    {
        var when = FeedWhen(item.TimestampUtc);
        var shell = CommunityFeedShellName(item);
        return shell == null || item.Kind == SyncshellFeedItemKind.Blog
            ? when : $"{shell} · {when}";
    }

    private static string FeedWhen(DateTime utc)
    {
        var delta = utc - DateTime.UtcNow;
        if (delta <= TimeSpan.Zero)
        {
            return FeedItemRow.RelativeTime(utc);
        }
        if (delta < TimeSpan.FromHours(1)) return $"in {Math.Max(1, (int)delta.TotalMinutes)}m";
        if (delta < TimeSpan.FromDays(1)) return $"in {(int)delta.TotalHours}h";
        if (delta < TimeSpan.FromDays(7)) return $"in {(int)delta.TotalDays}d";
        return SpheneUI.Text.FormatShortDate(utc.ToLocalTime());
    }

    private static IDalamudTextureWrap? FeedThumb(SyncshellCommunityFeedItemDto item)
    {
        // Media-hash art via the media cache - null while the download is in flight (one-frame fallback).
        if (!string.IsNullOrEmpty(item.ThumbnailMediaHash))
        {
            var wrap = SpheneUI.Media.Texture(
                $"media-th:{item.GroupGID}:{item.Id}:{item.ThumbnailMediaHash}",
                () => MarkdownComposer.MediaImageSource($"media:{item.ThumbnailMediaHash}"));
            if (wrap != null) return wrap;
        }
        return string.IsNullOrEmpty(item.ThumbnailBase64) ? null
            : SpheneUI.Media.Texture($"news-th:{item.GroupGID}:{item.Id}",
                () => Convert.FromBase64String(item.ThumbnailBase64));
    }

    /// <summary>One feed card - left visual (art or kind-tinted fallback) + title, description, meta, chevron.</summary>
    private static void DrawNewsCard(string badge, Vector4 badgeColor, string title,
        string? desc, DateTime? date, IDalamudTextureWrap? thumb,
        Vector4 accent, Action? onClick,
        FontAwesomeIcon? fallbackIcon = null, string? meta = null, string? id = null,
        string? actorName = null, string? actorUid = null,
        Action<string>? onActorClick = null)
    {
        var scale = SpheneUI.Scale;
        var w = SpheneUI.Controls.BoundedAvailX();
        var pad = SpheneUI.Spacing.X8.Scaled;
        var lineH = ImGui.GetTextLineHeight();
        var visW = 184f * scale;
        var visH = 104f * scale;
        var h = visH + pad * 1.5f;
        var radius = 10f * scale;
        var dl = ImGui.GetWindowDrawList();
        var cardId = id ?? title;
        ImGui.PushID($"newscard-{cardId}");
        var clicked = onClick != null
            && ImGui.InvisibleButton("##nc", new Vector2(w, h));
        var hovered = onClick != null && ImGui.IsItemHovered();
        if (onClick != null)
        {
            ImGui.SetItemAllowOverlap();
        }
        ImGui.PopID();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var resumeCursor = ImGui.GetCursorScreenPos();

        dl.AddRectFilled(min, max,
            SpheneUI.ColorUtils.ToU32(SpheneUI.Layout.NavRailBandColor()), radius);
        var lift = SpheneUI.Fx.HoverLiftT(ImGui.GetID($"ncl{cardId}"), min, max);
        SpheneUI.Fx.HoverLift(dl, min, max, lift, radius, accent);
        dl.AddRect(min, max,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                hovered ? accent : SpheneUI.Colors.Border, hovered ? 0.7f : 0.38f)),
            radius);

        // Left visual slot - real art cover-cropped or the kind's fallback plate.
        var visMin = min + new Vector2(pad * 0.75f, pad * 0.75f);
        var visMax = visMin + new Vector2(visW, visH);
        if (thumb != null)
        {
            SpheneUI.Media.ImageInRect(dl, thumb, visMin, visMax, ImageFit.Cover,
                rounding: 8f * scale, zoom: 1f + 0.05f * lift);
        }
        else
        {
            dl.AddRectFilled(visMin, visMax, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.12f)), 8f * scale);
            if (fallbackIcon.HasValue)
            {
                var glyph = fallbackIcon.Value.ToIconString();
                var glyphH = lineH * 2.1f;
                float glyphW;
                using (ImRaii.PushFont(UiBuilder.IconFont))
                {
                    glyphW = ImGui.CalcTextSize(glyph).X
                        * (glyphH / ImGui.GetTextLineHeight());
                }
                dl.AddText(UiBuilder.IconFont, glyphH,
                    new Vector2(visMin.X + (visW - glyphW) * 0.5f,
                        visMin.Y + (visH - glyphH) * 0.5f),
                    SpheneUI.ColorUtils.ToU32(
                        SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.55f)), glyph);
            }
        }

        // Kind badge pinned to the visual's top-left corner.
        var badgeW = ImGui.CalcTextSize(badge).X + 12f * scale;
        var badgeH = lineH * 1.25f;
        var badgeMin = visMin + new Vector2(6f * scale, 6f * scale);
        dl.AddRectFilled(badgeMin, badgeMin + new Vector2(badgeW, badgeH),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.92f)),
            badgeH * 0.5f);
        dl.AddText(badgeMin + new Vector2(6f * scale, (badgeH - lineH) * 0.5f),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.ContrastTextColor(badgeColor)),
            badge);

        var actorLink = onActorClick != null && actorUid != null
            && !string.IsNullOrWhiteSpace(actorName);
        var metaText = meta ?? (date.HasValue
            ? FeedItemRow.RelativeTime(date.Value.ToUniversalTime()) : null);
        var metaSep = actorLink && metaText != null ? " · " : null;
        var actorW = actorLink ? ImGui.CalcTextSize(actorName!).X : 0f;
        var sepW = metaSep != null ? ImGui.CalcTextSize(metaSep).X : 0f;
        var metaW = actorW + sepW
            + (metaText != null ? ImGui.CalcTextSize(metaText).X : 0f);
        var tx = visMax.X + pad;
        var tr = max.X - pad * 2f;
        var ty = visMin.Y;
        var font = ImGui.GetFont();
        var titleSize = lineH * 1.2f;
        var titleW = tr - tx - (metaW > 0f ? metaW + 12f * scale : 0f);
        dl.PushClipRect(new Vector2(tx, ty), new Vector2(tr, max.Y - pad * 0.5f), true);
        dl.AddText(font, titleSize, new Vector2(tx, ty),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary),
            SpheneUI.Text.Ellipsize(title, titleW / (titleSize / lineH)));
        if (!string.IsNullOrWhiteSpace(desc))
        {
            var lines = SpheneUI.Text.WrapLines(desc!, tr - tx, 2);
            for (var i = 0; i < lines.Count; i++)
            {
                dl.AddText(new Vector2(tx, ty + titleSize + 3f * scale + i * lineH),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextSecondary),
                    lines[i]);
            }
        }
        dl.PopClipRect();
        var actorClicked = false;
        if (metaW > 0f)
        {
            var mx = tr - metaW;
            var my = ty + 1f * scale;
            if (actorLink)
            {
                var actorMin = new Vector2(mx, my);
                var actorHovered = ImGui.IsMouseHoveringRect(actorMin,
                    actorMin + new Vector2(actorW, lineH));
                dl.AddText(actorMin, SpheneUI.ColorUtils.ToU32(
                    actorHovered ? accent : SpheneUI.Colors.TextMuted), actorName!);
                ImGui.PushID($"nca{cardId}");
                ImGui.SetCursorScreenPos(actorMin);
                actorClicked = ImGui.InvisibleButton("##actor",
                    new Vector2(actorW, lineH));
                ImGui.PopID();
                ImGui.SetCursorScreenPos(resumeCursor);
                if (actorHovered)
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    SpheneUI.AttachTooltip("View profile");
                }
                if (actorClicked)
                {
                    onActorClick!(actorUid!);
                }
                mx += actorW;
            }
            if (metaSep != null)
            {
                dl.AddText(new Vector2(mx, my),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), metaSep);
                mx += sepW;
            }
            if (metaText != null)
            {
                dl.AddText(new Vector2(mx, my),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), metaText);
            }
        }

        if (onClick != null)
        {
            var chev = FontAwesomeIcon.ChevronRight.ToIconString();
            using (SpheneUI.Icons.PushFont())
            {
                var cw = ImGui.CalcTextSize(chev).X;
                dl.AddText(new Vector2(max.X - pad - cw,
                        min.Y + (h - lineH) * 0.5f),
                    SpheneUI.ColorUtils.ToU32(
                        hovered ? accent : SpheneUI.Colors.TextMuted), chev);
            }
            if (hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            if (clicked && !actorClicked)
            {
                onClick();
            }
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    /// <summary>A friend's profile rendered inside the hub with their theme and banner.</summary>
    private const double ChatIntroMaxHiddenSeconds = 0.8;
    private const float ChatIntroFadeSeconds = 0.2f;
    private string _chatInput = string.Empty;
    private Helpers.Emoji.EmojiEditQueue _chatEmojiQueue = new();
    private readonly UI.Components.GifPicker _gifPicker;
    private readonly UI.Components.GifPicker _stickerPicker;
    private readonly Services.Gifs.IGifProvider _gifProvider;
    private readonly Dictionary<string, Task<Services.Gifs.GifItem?>>
        _chatGifMeta = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<byte[]?>>
        _chatGifBytes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _chatGifAnimKeys = new(StringComparer.Ordinal);
    private string? _chatScrollUid;
    private int _chatScrollCount = -1;
    private int _chatScrollFrame;
    private bool _chatScrollPending;
    private float _chatScrollLastMax = -1f;
    private int _chatScrollSettle;
    private float _chatScrollPrevMax = -1f;
    private float _chatScrollDistance;
    private Guid _chatScrollFirstId;
    private Guid _chatScrollLastId;
    private float _chatPrevScrollY;
    private int _chatWheelUpFrame = -1;
    private bool _chatWasAtBottom = true;
    private bool _chatIntroActive;
    private double _chatIntroStart;
    private double _chatRevealStart = -1.0;
    private readonly ConcurrentDictionary<string, (Task<bool> Task, DateTime At)>
        _chatSealChecks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _chatKeyWarnDismissed = new(StringComparer.Ordinal);

    /// <summary>Cached per-peer "can we seal" probe, refreshed at most every 30s; null while the first check is in flight.</summary>
    private bool? ChatSealReady(string uid)
    {
        if (_chatSealChecks.TryGetValue(uid, out var check)
            && DateTime.UtcNow - check.At < TimeSpan.FromSeconds(30))
        {
            return check.Task.IsCompletedSuccessfully ? check.Task.Result : null;
        }
        var task = _chatService.CanSealForAsync(uid);
        _chatSealChecks[uid] = (task, DateTime.UtcNow);
        return null;
    }

    /// <summary>Direct messages - history bubbles, fixed-height scroll area, send row at the bottom; opening marks the conversation read. Works for pairs and public-profile contacts alike - everything below is uid-keyed.</summary>
    private void DrawFriendChat(UserData user, Vector4 accent)
    {
        var uid = user.UID;
        var scale = SpheneUI.Scale;
        _chatService.EnsureHistory(uid);
        _chatService.MarkOpen(uid, ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows));
        ImGui.SetNextFrameWantCaptureKeyboard(true);

        var own = _apiController.UID ?? string.Empty;
        var canSeal = ChatSealReady(uid);
        // Stranger DMs need the caller's own public profile too (CanMessageAsync is symmetric).
        // Gate the composer up front instead of letting the send fail into a server warning.
        var ownUser = new UserData(_apiController.UID ?? string.Empty);
        var publicProfileGate = FindPairByUid(uid) == null
            && !_spheneProfileManager.IsProfileLoading(ownUser)
            && !_spheneProfileManager.GetSpheneProfile(ownUser).PublicProfile;

        var w = SpheneUI.Controls.BoundedAvailX();
        var composerLeftInset = SpheneUI.Layout.ScrollAreaContentInset * SpheneUI.Scale;
        var emojiHook = SpheneUI.EmojiPickerHook;
        var showGif = _gifProvider.IsConfigured;
        var frameH = ImGui.GetFrameHeight();
        var composerPadX = ImGui.GetStyle().FramePadding.X;
        var composerPadY = ImGui.GetStyle().FramePadding.Y;
        var capGap = SpheneUI.Spacing.X4.Scaled;
        var lineH = ImGui.GetTextLineHeight();
        ImGui.SetWindowFontScale(0.58f);
        var gifBadgeW = MathF.Max(frameH,
            ImGui.CalcTextSize("GIF").X + composerPadX * 2f);
        ImGui.SetWindowFontScale(1f);
        var capWidths = (emojiHook != null ? frameH : 0f)
            + (showGif ? gifBadgeW + frameH : 0f);
        var capCount = (emojiHook != null ? 1 : 0) + (showGif ? 2 : 0);
        var capsW = capWidths + capGap * capCount;
        var settingsButtonSize = frameH;
        var settingsGap = composerLeftInset;
        var composerW = MathF.Max(80f,
            w - settingsButtonSize - settingsGap);
        var composerInnerW = MathF.Max(60f, composerW - composerPadX * 2f - capsW);
        var composerTextW = MathF.Max(40f,
            composerInnerW - ImGui.GetStyle().FramePadding.X * 2f);
        var composerView = _chatEmojiQueue.Codec.Encode(_chatInput);
        var composerLines = Math.Clamp(Helpers.Emoji.ChatComposerWrap.Lines(
            Helpers.Emoji.ChatComposerWrap.Wrap(composerView, composerTextW,
                s => ImGui.CalcTextSize(s).X).Buf), 1, 3);
        // The widget must own the inner child's FramePadding space or the child stays scrolled even on one line.
        var composerInset = ImGui.GetStyle().FramePadding;
        var composerWidgetH = composerLines * lineH + composerInset.Y * 2f;
        var composerTop = composerPadY + SpheneUI.Spacing.X4.Scaled * 0.5f;
        var inputH = composerWidgetH + composerTop + composerPadY
            + SpheneUI.Spacing.X4.Scaled * 0.5f;
        var singleLineInputH = lineH + composerInset.Y * 2f + composerTop
            + composerPadY + SpheneUI.Spacing.X4.Scaled * 0.5f;
        var settingsIconCenterY = inputH - singleLineInputH * 0.5f;
        var composerCapY = (lineH + composerInset.Y * 2f - frameH) * 0.5f;
        var bottomReserve = inputH + ImGui.GetTextLineHeightWithSpacing()
            * (canSeal == false || publicProfileGate ? 3.5f : 1f) + SpheneUI.Spacing.X4.Scaled;
        var listH = SpheneUI.Layout.FillToViewBottomHeight(bottomReserve);

        var chatAlpha = 1f;
        if (SpheneUI.Layout.BeginScrollArea("chat-scroll",
                new Vector2(w, listH), chainWheel: false))
        {
            var dl = ImGui.GetWindowDrawList();
            var items = _chatService.History(uid);

            var frame = ImGui.GetFrameCount();
            var scrollY = ImGui.GetScrollY();
            var scrollMax = ImGui.GetScrollMaxY();
            var now = ImGui.GetTime();
            var switched = !string.Equals(_chatScrollUid, uid, StringComparison.Ordinal)
                || frame != _chatScrollFrame + 1;
            if (switched)
            {
                // ChatScroll telemetry at Debug level (gated by Settings > Diagnostics).
                _logger.LogDebug(
                    "ChatScroll telemetry active - switch uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0}",
                    uid, frame, scrollY, scrollMax);
                // A freshly opened conversation stays invisible until the snap converges, then fades in.
                _chatIntroActive = true;
                _chatIntroStart = now;
                _chatRevealStart = -1.0;
                _chatScrollDistance = 0f;
                _chatPrevScrollY = scrollY;
                _chatWheelUpFrame = -1;
                foreach (var key in _chatGifAnimKeys)
                {
                    SpheneUI.Media.Evict(key);
                }
                _chatGifAnimKeys.Clear();
                _chatGifMeta.Clear();
                _chatGifBytes.Clear();
            }
            // ImGui wheel scrolling is animated -
            // MouseWheel is nonzero on the tick frame only, so steering detection must cover the whole sweep. Otherwise a message
            // arriving mid-sweep re-arms the bottom snap and the view visibly springs back.
            var wheel = ImGui.GetIO().MouseWheel;
            var childHovered = ImGui.IsWindowHovered();
            if (childHovered && wheel > 0f)
            {
                _chatWheelUpFrame = frame;
            }
            if (MathF.Abs(wheel) > 0f)
            {
                // Diagnostic aid:
                // wheel scrolls but no line = input never reaches io.MouseWheel.ChildHovered=false = something else eats it.
                string hoveredName;
                unsafe
                {
                    var ctx = new ImGuiContextPtr(ImGuiNative.GetCurrentContext());
                    hoveredName = ctx.HoveredWindow.Handle == null
                        ? "-"
                        : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(
                            (IntPtr)ctx.HoveredWindow.Name) ?? "?";
                }
                _logger.LogDebug(
                    "ChatScroll wheel uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0} ch={CH:0.0} wheel={Wheel:0.00} hover={Hover} childHov={ChildHov} pend={Pend} bottom={Bottom}",
                    uid, frame, scrollY, scrollMax, ImGui.GetWindowSize().Y,
                    wheel, hoveredName, childHovered,
                    _chatScrollPending, _chatWasAtBottom);
            }
            var steeringUp = frame - _chatWheelUpFrame <= 1
                || (scrollMax > 0f && scrollY < _chatPrevScrollY - 0.05f);
            var userSteers = steeringUp
                || (ImGui.IsWindowHovered() && MathF.Abs(wheel) > 0f)
                || (SpheneUI.Scrollbar.LastInteractionFrame >= 0
                    && frame - SpheneUI.Scrollbar.LastInteractionFrame <= 1);
            var wasPending = _chatScrollPending;
            var armReason = switched ? "switch"
                : items.Count != _chatScrollCount && _chatWasAtBottom ? "count"
                : null;
            if (armReason != null && (switched || !userSteers))
            {
                _chatScrollPending = true;
                _chatScrollSettle = 0;
                // A stale max from another conversation must never satisfy the settle check on the first frame.
                _chatScrollLastMax = -1f;
                _logger.LogDebug(
                    "ChatScroll arm({Reason}) uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0} count={Old}->{New} steer={Steer}",
                    armReason, uid, frame, scrollY, scrollMax,
                    _chatScrollCount, items.Count, userSteers);
            }
            if (userSteers)
            {
                if (wasPending && _chatScrollPending)
                {
                    _logger.LogDebug(
                        "ChatScroll disarm-steer uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0} wheel={Wheel:0.0} up={Up}",
                        uid, frame, scrollY, scrollMax, wheel, steeringUp);
                }
                _chatScrollPending = false;
            }
            if (_chatScrollPending)
            {
                ImGui.SetScrollY(scrollMax);
                _logger.LogDebug(
                    "ChatScroll snap uid={Uid} f={Frame} y={Y:0.0}->max={Max:0.0} settle={Settle} steer={Steer}",
                    uid, frame, scrollY, scrollMax, _chatScrollSettle, userSteers);
                if (scrollY >= scrollMax - 1f
                    && MathF.Abs(scrollMax - _chatScrollLastMax) < 0.01f)
                {
                    if (++_chatScrollSettle >= 2)
                    {
                        _chatScrollPending = false;
                        _logger.LogDebug(
                            "ChatScroll settled uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0}",
                            uid, frame, scrollY, scrollMax);
                    }
                }
                else
                {
                    _chatScrollSettle = 0;
                }
                _chatScrollLastMax = scrollMax;
            }
            else if (!switched && MathF.Abs(scrollMax - _chatScrollPrevMax) > 0.5f)
            {
                // Scroll range moved without a snap (resize, rewrap, spacer toggle):
                // ImGui anchors scroll at the content TOP, so restore the saved bottom-distance -
                // except a pure bottom append (scrollY must hold) and an in-flight sweep. Prepends keep the bottom anchor.
                var sweepInFlight = userSteers
                    || (scrollMax > 0f
                        && MathF.Abs(scrollY - _chatPrevScrollY) > 0.05f);
                var appended = items.Count > 0
                    && items[^1].Dto.Id != _chatScrollLastId;
                var prepended = items.Count > 0
                    && items[0].Dto.Id != _chatScrollFirstId;
                if (prepended || (!appended && !sweepInFlight))
                {
                    var target = scrollMax - _chatScrollDistance;
                    ImGui.SetScrollY(target);
                    _logger.LogDebug(
                        "ChatScroll restore uid={Uid} f={Frame} y={Y:0.0}->{T:0.0} max={Max:0.0} dmax={DMax:0.0} dist={Dist:0.0} app={App} pre={Pre} sweep={Sweep}",
                        uid, frame, scrollY, target, scrollMax,
                        scrollMax - _chatScrollPrevMax, _chatScrollDistance,
                        appended, prepended, sweepInFlight);
                }
                else
                {
                    _chatScrollDistance = Math.Clamp(scrollMax - scrollY, 0f, scrollMax);
                    _logger.LogDebug(
                        "ChatScroll hold uid={Uid} f={Frame} y={Y:0.0} max={Max:0.0} dmax={DMax:0.0} app={App} pre={Pre} sweep={Sweep}",
                        uid, frame, scrollY, scrollMax,
                        scrollMax - _chatScrollPrevMax, appended, prepended,
                        sweepInFlight);
                }
            }
            else
            {
                // The distance from the bottom edge is the anchor a later resize restores.
                _chatScrollDistance = Math.Clamp(scrollMax - scrollY, 0f, scrollMax);
            }
            _chatScrollPrevMax = scrollMax;
            _chatWasAtBottom = _chatScrollPending
                || (!userSteers && scrollY >= scrollMax - 8f);
            _chatPrevScrollY = scrollY;
            _chatScrollUid = uid;
            _chatScrollCount = items.Count;
            _chatScrollFrame = frame;
            _chatScrollFirstId = items.Count > 0 ? items[0].Dto.Id : Guid.Empty;
            _chatScrollLastId = items.Count > 0 ? items[^1].Dto.Id : Guid.Empty;

            if (_chatIntroActive && _chatRevealStart < 0.0
                && ((!_chatScrollPending && _chatService.IsLoaded(uid))
                    || now - _chatIntroStart > ChatIntroMaxHiddenSeconds))
            {
                _chatRevealStart = now;
            }
            chatAlpha = 1f;
            if (_chatIntroActive)
            {
                chatAlpha = _chatRevealStart < 0.0
                    ? 0f
                    : Math.Clamp(
                        (float)(now - _chatRevealStart) / ChatIntroFadeSeconds,
                        0f, 1f);
                if (chatAlpha >= 1f)
                {
                    _chatIntroActive = false;
                }
            }
            var alphaPushed = chatAlpha < 0.999f;
            if (alphaPushed)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, chatAlpha);
            }
            if (items.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.CommentDots,
                    "No messages yet", $"Say hi to {user.AliasOrUID}.");
            }
            var padX = 10f * scale;
            var padY = 7f * scale;
            var gap = 4f * scale;
            var margin = 8f * scale;
            var bwMax = w * 0.62f;
            var wrapW = MathF.Max(40f, bwMax - padX * 2f);
            var round = 10f * scale;
            var ownCol = SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(accent, 0.35f * chatAlpha));
            var peerBase = SpheneUI.Layout.NavRailBandColor();
            var peerCol = SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(peerBase, peerBase.W * chatAlpha));
            var metaRatio = 0.78f;
            var metaSize = ImGui.GetFontSize() * metaRatio;
            var metaCol = SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.TextMuted,
                    0.65f * chatAlpha));
            var checkGlyph = FontAwesomeIcon.Check.ToIconString();
            var checkDoubleGlyph = FontAwesomeIcon.CheckDouble.ToIconString();
            float checkW, checkDoubleW;
            using (SpheneUI.Icons.PushFont())
            {
                checkW = ImGui.CalcTextSize(checkGlyph).X * metaRatio;
                checkDoubleW = ImGui.CalcTextSize(checkDoubleGlyph).X * metaRatio;
            }
            var font = ImGui.GetFont();
            DateTime? lastDay = null;
            for (var i = 0; i < items.Count; i++)
            {
                var m = items[i];
                var undecryptable = m.State == ChatEntryState.Undecryptable;
                var gif = undecryptable ? null : m.Gif;
                var text = undecryptable
                    ? "[encrypted message - cannot be decrypted on this device]"
                    : gif != null ? string.Empty : m.Text ?? string.Empty;
                var mine = string.Equals(m.Dto.Sender.UID, own,
                    StringComparison.Ordinal);
                var local = m.Dto.SentAt.ToLocalTime();
                if (lastDay != local.Date)
                {
                    DrawChatDaySeparator(dl, w, local.Date, margin, scale,
                        chatAlpha);
                    lastDay = local.Date;
                }
                var time = SpheneUI.Text.FormatTime(local);
                var timeW = ImGui.CalcTextSize(time).X * metaRatio;
                var isRead = m.Dto.Read;
                var isDelivered = m.Dto.Delivered || isRead;
                var tickW = mine
                    ? (isDelivered ? checkDoubleW : checkW) : 0f;
                var metaW = timeW + (mine ? tickW + 3f * scale : 0f);
                var gifMeta = gif != null ? ResolveChatGifMeta(gif) : null;
                var gifSize = gif != null
                    ? Helpers.Emoji.GifFit.Fit(gifMeta?.Width ?? gif.Width,
                        gifMeta?.Height ?? gif.Height, bwMax, scale)
                    : Vector2.Zero;
                var ts = gif != null ? gifSize : SpheneUI.Emoji.Measure(text, wrapW);
                var sticker = gifMeta?.IsSticker == true;
                var bw = MathF.Min(bwMax, gif != null
                    ? sticker ? gifSize.X : MathF.Max(gifSize.X, metaW + padX * 2f)
                    : MathF.Max(ts.X, metaW) + padX * 2f);
                var topPad = gif != null ? 0f : padY;
                var bubbleH = gif != null ? ts.Y : topPad + ts.Y + padY;
                var metaGap = 2f * scale;
                var bh = bubbleH + metaGap + metaSize;
                var bx = mine ? w - bw - margin : margin;
                var pos = ImGui.GetCursorScreenPos();
                ImGui.Dummy(new Vector2(w, bh + gap));
                var next = ImGui.GetCursorPos();
                if (!sticker)
                {
                    dl.AddRectFilled(new Vector2(pos.X + bx, pos.Y),
                        new Vector2(pos.X + bx + bw, pos.Y + bubbleH),
                        mine ? ownCol : peerCol, round);
                }
                var contentPos = new Vector2(pos.X + bx + (gif != null ? 0f : padX),
                    pos.Y + topPad);
                if (gif != null)
                {
                    DrawChatGif(dl, contentPos, gif, gifMeta, gifSize,
                        round, chatAlpha, ImDrawFlags.RoundCornersAll, bare: sticker);
                }
                else
                {
                    SpheneUI.Emoji.DrawAt(dl, contentPos, text, bw - padX * 2f,
                        undecryptable
                            ? SpheneUI.Colors.TextMuted
                            : SpheneUI.Colors.TextPrimary,
                        chatAlpha);
                }
                var metaX = mine
                    ? pos.X + bx + bw - metaW
                    : pos.X + bx;
                var metaY = pos.Y + bubbleH + metaGap;
                dl.AddText(font, metaSize, new Vector2(metaX, metaY),
                    metaCol, time);
                if (mine)
                {
                    var tickBase = isRead
                        ? SpheneUI.Palette.CrystalBlue
                        : SpheneUI.ColorUtils.WithAlpha(
                            SpheneUI.Colors.TextMuted,
                            isDelivered ? 0.7f : 0.45f);
                    var tickCol = SpheneUI.ColorUtils.ToU32(
                        SpheneUI.ColorUtils.WithAlpha(
                            tickBase, tickBase.W * chatAlpha));
                    using (SpheneUI.Icons.PushFont())
                    {
                        dl.AddText(ImGui.GetFont(), metaSize,
                            new Vector2(metaX + timeW + 3f * scale, metaY),
                            tickCol,
                            isDelivered ? checkDoubleGlyph : checkGlyph);
                    }
                }
                else if (m.Dto.Id != Guid.Empty && ImGui.IsItemHovered())
                {
                    // Report affordance rides the peer bubble's meta line - the sealed
                    // transcript can never be read server-side, so the report attaches
                    // the decrypted message's JSON snapshot as the only evidence.
                    var flagGlyph = FontAwesomeIcon.Flag.ToIconString();
                    var flagHover = false;
                    using (SpheneUI.Icons.PushFont())
                    {
                        var flagW = ImGui.CalcTextSize(flagGlyph).X * metaRatio;
                        var flagPos = new Vector2(metaX + metaW + 4f * scale, metaY);
                        var flagRect = new Vector4(flagPos.X - 2f * scale,
                            flagPos.Y - 2f * scale,
                            flagPos.X + flagW + 4f * scale,
                            flagPos.Y + metaSize + 2f * scale);
                        flagHover = ImGui.IsMouseHoveringRect(
                            new Vector2(flagRect.X, flagRect.Y),
                            new Vector2(flagRect.Z, flagRect.W));
                        dl.AddText(ImGui.GetFont(), metaSize, flagPos,
                            SpheneUI.ColorUtils.ToU32(flagHover
                                ? accent
                                : SpheneUI.ColorUtils.WithAlpha(
                                    SpheneUI.Colors.TextMuted, 0.65f * chatAlpha)),
                            flagGlyph);
                    }
                    if (flagHover)
                    {
                        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                        SpheneUI.AttachTooltip("Report message", hovered: true);
                        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                        {
                            ReportChatMessage(m);
                        }
                    }
                }
                ImGui.SetCursorPos(next);
            }
            if (alphaPushed)
            {
                ImGui.PopStyleVar();
            }
        }
        SpheneUI.Layout.EndScrollArea(fadeStrength: chatAlpha);

        DrawChatSecurityStrip(user, uid);

        var sealedBlocked = canSeal == false;
        var composerBlocked = sealedBlocked || IsBlocked(uid) || publicProfileGate;
        if (_chatEmojiQueue.ConsumeRefocus())
        {
            ImGui.SetKeyboardFocusHere();
        }
        var frameMin = ImGui.GetCursorScreenPos();
        var dlFrame = ImGui.GetWindowDrawList();
        var frameMax = frameMin + new Vector2(composerW, inputH);
        dlFrame.AddRectFilled(frameMin, frameMax,
            ImGui.GetColorU32(ImGuiCol.FrameBg), SpheneUI.Metrics.ControlRadius);
        var borderV = ImGui.ColorConvertU32ToFloat4(ImGui.GetColorU32(ImGuiCol.Border));
        dlFrame.AddRect(frameMin, frameMax,
            ImGui.ColorConvertFloat4ToU32(borderV with { W = MathF.Max(borderV.W, 0.35f) }),
            SpheneUI.Metrics.ControlRadius, ImDrawFlags.None, SpheneUI.Metrics.ControlBorderSize);
        if (composerBlocked || _chatInput.Length == 0)
        {
            dlFrame.AddText(frameMin + new Vector2(
                    composerPadX + composerInset.X + 2f, composerTop + composerInset.Y),
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                    SpheneUI.Colors.TextMuted, 0.55f)),
                IsBlocked(uid) ? "User blocked"
                    : publicProfileGate ? "Public profile required"
                    : sealedBlocked ? "Encryption unavailable" : "Message");
        }
        using (ImRaii.Disabled(composerBlocked))
        {
            ImGui.SetCursorScreenPos(frameMin + new Vector2(composerPadX, composerTop));
            var composerBefore = _chatInput;
            var composerEdited = SpheneUI.Controls.InputComposerMultiline("##chatinput", ref _chatInput,
                500, new Vector2(composerInnerW, composerWidgetH),
                Helpers.Emoji.EmojiEditQueue.OnCallback, ref _chatEmojiQueue);
            // EnterReturnsTrue deactivates the native item - the control's return value is the reliable submit edge.
            var io = ImGui.GetIO();
            var enterKeyPressed = ImGui.IsKeyPressed(ImGuiKey.Enter, false)
                || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false);
            var shiftEnterPressed = enterKeyPressed && io.KeyShift;
            var enterPressed = enterKeyPressed && !io.KeyShift && !io.KeyCtrl;
            if (composerEdited && shiftEnterPressed
                && CountHardNewlines(_chatInput) == CountHardNewlines(composerBefore))
            {
                // Queue the Shift+Enter newline edit only as a fallback - newer ImGui already handles it.
                _chatEmojiQueue.Enqueue("\n");
            }
            if (composerEdited && enterPressed)
            {
                if (!string.IsNullOrWhiteSpace(_chatInput))
                {
                    _ = SendChatAsync(uid, _chatInput.Trim());
                    _chatInput = string.Empty;
                    _chatEmojiQueue.RequestClear();
                    _chatScrollPending = true;
                    _chatScrollSettle = 0;
                    _chatScrollLastMax = -1f;
                }
                else
                {
                    _chatInput = _chatInput.TrimEnd('\n');
                }
            }
            // Ghost caps fill the top-right corner right-to-left: sticker, GIF badge, emoji.
            var capRight = frameMax.X - composerPadX;
            var capY = frameMin.Y + composerTop + composerCapY;
            if (showGif)
            {
                capRight -= frameH;
                ImGui.SetCursorScreenPos(new Vector2(capRight, capY));
                _stickerPicker.TriggerButton("chat-sticker", item =>
                {
                    _ = SendChatGifAsync(uid, item);
                    _chatScrollPending = true;
                    _chatScrollSettle = 0;
                    _chatScrollLastMax = -1f;
                }, enabled: !composerBlocked, ghost: true);
                capRight -= capGap + gifBadgeW;
                ImGui.SetCursorScreenPos(new Vector2(capRight, capY));
                _gifPicker.TriggerButton("chat-gif", item =>
                {
                    _ = SendChatGifAsync(uid, item);
                    _chatScrollPending = true;
                    _chatScrollSettle = 0;
                    _chatScrollLastMax = -1f;
                }, enabled: !composerBlocked, ghost: true);
                capRight -= capGap;
            }
            if (emojiHook != null)
            {
                capRight -= frameH;
                ImGui.SetCursorScreenPos(new Vector2(capRight, capY));
                emojiHook.TriggerButton("chat-emoji", _chatEmojiQueue.Enqueue, ghost: true);
            }
        }
        ImGui.SetCursorScreenPos(new Vector2(frameMin.X + composerW + settingsGap, frameMin.Y));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Cog, height: inputH,
                iconScale: 1.35f, width: settingsButtonSize, enabled: true,
                forceGhost: true, iconCenterY: settingsIconCenterY,
                alignIconRight: true))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Settings, null, null,
                (int)SettingsUi.SettingsPage.Chat));
        }
        SpheneUI.AttachTooltip("Open chat settings");
        ImGui.SetCursorScreenPos(frameMax);
        emojiHook?.Draw("chat-emoji");
        if (showGif)
        {
            _gifPicker.Draw("chat-gif");
            _stickerPicker.Draw("chat-sticker");
        }
        if (sealedBlocked)
        {
            ImGui.SetCursorScreenPos(new Vector2(frameMin.X,
                frameMax.Y + SpheneUI.Spacing.X2.Scaled));
            SpheneUI.Text.Muted(
                $"Encryption keys are not available for {user.AliasOrUID} yet " +
                "(they may need to update Sphene). Messages can't be sent without encryption.");
        }
        else if (publicProfileGate)
        {
            ImGui.SetCursorScreenPos(new Vector2(frameMin.X,
                frameMax.Y + SpheneUI.Spacing.X2.Scaled));
            SpheneUI.Text.Muted(
                "Share your profile publicly in the Community Hub to message people you haven't paired with.");
            ImGui.SetCursorScreenPos(new Vector2(frameMin.X,
                ImGui.GetCursorScreenPos().Y));
            if (SpheneUI.Text.Link("Open your profile to share it publicly", accent))
            {
                NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null));
                EnterProfileEditMode();
            }
        }
    }

    private static int CountHardNewlines(string value)
    {
        var count = 0;
        foreach (var c in value)
        {
            if (c == '\n') count++;
        }
        return count;
    }

    /// <summary>Centered day pill between message groups - "Today"/"Yesterday" or the canonical date; alpha via <paramref name="alpha"/>.</summary>
    private static void DrawChatDaySeparator(ImDrawListPtr dl, float w,
        DateTime day, float margin, float scale, float alpha)
    {
        var today = DateTime.Now.Date;
        var label = day == today ? "Today"
            : day == today.AddDays(-1) ? "Yesterday"
            : SpheneUI.Text.FormatDate(day);
        var th = ImGui.GetTextLineHeight();
        var padY = 9f * scale;
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(w, th + padY * 2f));
        var ts = ImGui.CalcTextSize(label);
        var cx = pos.X + w * 0.5f;
        var cy = pos.Y + padY + th * 0.5f;
        var mutedBase = SpheneUI.Colors.TextMuted;
        var ruleBase = SpheneUI.ColorUtils.WithAlpha(mutedBase, 0.28f);
        var muted = SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(mutedBase, mutedBase.W * alpha));
        var rule = SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(ruleBase, ruleBase.W * alpha));
        var rulePad = 8f * scale;
        dl.AddLine(new Vector2(pos.X + margin, cy),
            new Vector2(cx - ts.X * 0.5f - rulePad, cy), rule);
        dl.AddText(new Vector2(cx - ts.X * 0.5f, pos.Y + padY), muted, label);
        dl.AddLine(new Vector2(cx + ts.X * 0.5f + rulePad, cy),
            new Vector2(pos.X + w - margin, cy), rule);
    }

    /// <summary>Sends a sealed message; seal failures surface a warning instead of dropping the text.</summary>
    private async Task SendChatAsync(string uid, string text)
    {
        PublishSealFailure(await _chatService.Send(uid, text).ConfigureAwait(false));
    }

    /// <summary>Sends a GIF through the same sealed path as text.</summary>
    private async Task SendChatGifAsync(string uid, Services.Gifs.GifItem item)
    {
        Services.E2ee.ChatSealFailure failure;
        try
        {
            failure = await _chatService.SendGif(uid, _gifProvider.ProviderId,
                item.Id, item.Width, item.Height).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A dropped send must never die silently on the fire-and-forget.
            _logger.LogDebug(ex, "GIF send to {UID} failed for item {Id}",
                uid, item.Id);
            Mediator.Publish(new NotificationMessage("GIF not sent",
                "The GIF could not be sent. Try again.",
                SpheneConfiguration.Models.NotificationType.Warning,
                TimeSpan.FromSeconds(6)));
            return;
        }
        if (failure == Services.E2ee.ChatSealFailure.None)
        {
            _gifProvider.RegisterShare(item);
        }
        PublishSealFailure(failure);
    }

    private void PublishSealFailure(Services.E2ee.ChatSealFailure failure)
    {
        if (failure == Services.E2ee.ChatSealFailure.None)
        {
            return;
        }
        var detail = failure switch
        {
            Services.E2ee.ChatSealFailure.NoRecipientDevices
                => "the recipient has not published encryption keys yet",
            Services.E2ee.ChatSealFailure.NoSelfDevices
                => "your encryption identity is not available",
            Services.E2ee.ChatSealFailure.NotConnected
                => "you are not connected to the server",
            _ => "sealing failed",
        };
        Mediator.Publish(new NotificationMessage("Message not sent",
            $"Could not encrypt the message: {detail}.",
            SpheneConfiguration.Models.NotificationType.Warning,
            TimeSpan.FromSeconds(6)));
    }

    /// <summary>Resolves GIF metadata (task-cached); foreign-provider payloads render as the bounded placeholder.</summary>
    private Services.Gifs.GifItem? ResolveChatGifMeta(
        Services.E2ee.ChatContentCodec.GifContent gif)
    {
        if (!string.Equals(gif.Provider, _gifProvider.ProviderId, StringComparison.Ordinal)
            || !_gifProvider.ConsentGiven)
        {
            // Foreign providers and consent-off users render as the bounded placeholder.
            return null;
        }
        var key = gif.Provider + ":" + gif.Id;
        if (!_chatGifMeta.TryGetValue(key, out var task)
            || TaskSettledEmpty(task))
        {
            // A settled empty/faulted task must not pin the placeholder forever - the negative cache keeps re-requests cheap.
            task = _gifProvider.GetByIdAsync(gif.Id, CancellationToken.None);
            _chatGifMeta[key] = task;
        }
        return task is { IsCompletedSuccessfully: true } ? task.Result : null;
    }

    /// <summary>True for tasks that finished without a usable result and deserve a retry.</summary>
    private static bool TaskSettledEmpty<T>(Task<T?> task) where T : class
        => task.IsCompleted && (!task.IsCompletedSuccessfully || task.Result == null);

    private byte[]? ResolveChatGifBytes(string id,
        Services.Gifs.GifItem? meta)
    {
        if (meta == null)
        {
            return null;
        }
        if (!_chatGifBytes.TryGetValue(id, out var task)
            || TaskSettledEmpty(task))
        {
            task = _gifProvider.FetchGifBytesAsync(meta, CancellationToken.None);
            _chatGifBytes[id] = task;
        }
        return task is { IsCompletedSuccessfully: true } ? task.Result : null;
    }

    /// <summary>
    /// GIF content inside a chat bubble - plate underlay, decoded animation (or first frame under reduced motion);
    /// decode starts on screen only.
    /// </summary>
    private void DrawChatGif(ImDrawListPtr dl, Vector2 pos,
        Services.E2ee.ChatContentCodec.GifContent gif,
        Services.Gifs.GifItem? meta, Vector2 size,
        float rounding, float alpha,
        ImDrawFlags corners = ImDrawFlags.RoundCornersAll, bool bare = false)
    {
        var max = pos + size;
        var plate = SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
            SpheneUI.Layout.NavRailBandColor(), 0.9f * alpha));
        if (!bare)
        {
            dl.AddRectFilled(pos, max, plate, rounding, corners);
        }
        if (!ImGui.IsRectVisible(pos, max))
        {
            return;
        }
        if (!_gifProvider.ConsentGiven)
        {
            if (bare) dl.AddRectFilled(pos, max, plate, rounding, corners);
            DrawChatGifConsent(dl, pos, size, gif.Id, alpha);
            return;
        }
        var bytes = ResolveChatGifBytes(gif.Provider + ":" + gif.Id, meta);
        var anim = bytes != null
            ? SpheneUI.Media.Animated("chat-gif:" + gif.Id, bytes) : null;
        if (anim == null)
        {
            // Bounded pending/failed state - small plate with a muted label, never a broken-media crater.
            if (bare) dl.AddRectFilled(pos, max, plate, rounding, corners);
            var labelCol = SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                SpheneUI.Colors.TextMuted, 0.8f * alpha));
            var label = bare || meta?.IsSticker == true ? "Sticker" : "GIF";
            var ls = ImGui.CalcTextSize(label);
            dl.AddText(pos + (size - ls) * 0.5f, labelCol, label);
            return;
        }
        _chatGifAnimKeys.Add("chat-gif:" + gif.Id);
        double? time = _configService.Current.ChatGifAnimation ? null : 0.0;
        SpheneUI.Media.AnimatedInRect(dl, anim, pos, max,
            ImageFit.Fit,
            new Vector4(1f, 1f, 1f, alpha), rounding, time, corners);
        DrawChatGifWatermark(dl, pos, max, alpha);
        DrawChatGifStar(dl, pos, max, gif.Provider, meta, alpha);
    }

    /// <summary>Favorite star at a rendered GIF's top-right corner; the affordance waits for resolved metadata.</summary>
    private void DrawChatGifStar(ImDrawListPtr dl, Vector2 pos, Vector2 max,
        string provider, Services.Gifs.GifItem? meta, float alpha)
    {
        if (meta == null)
        {
            return;
        }
        var scale = SpheneUI.Scale;
        var hit = 20f * scale;
        var hitMin = new Vector2(max.X - hit - 4f * scale, pos.Y + 4f * scale);
        var hot = ImGui.IsMouseHoveringRect(hitMin, hitMin + new Vector2(hit));
        var pinned = Services.Gifs.GifFavorites.IsPinned(
            _configService.Current.GifFavorites, provider, meta.Id);
        if (!pinned && !hot)
        {
            return;
        }
        var glyph = FontAwesomeIcon.Star.ToIconString();
        using (SpheneUI.IconFont.Push())
        {
            var gs = ImGui.CalcTextSize(glyph);
            var glyphMin = hitMin + (new Vector2(hit) - gs) * 0.5f;
            var shadow = ImGui.GetColorU32(new Vector4(0f, 0f, 0f,
                (pinned || hot ? 0.75f : 0.5f) * alpha));
            var col = pinned
                ? SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Accent)
                : ImGui.GetColorU32(new Vector4(1f, 1f, 1f,
                    (hot ? 0.95f : 0.6f) * alpha));
            dl.AddText(glyphMin + new Vector2(scale), shadow, glyph);
            dl.AddText(glyphMin, col, glyph);
        }
        if (hot)
        {
            SpheneUI.AttachTooltip(pinned ? "Remove from favorites" : "Add to favorites");
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                Services.Gifs.GifFavorites.Toggle(
                    _configService.Current.GifFavorites, provider, meta);
                _configService.Save();
            }
        }
    }

    /// <summary>Provider attribution at the GIF's bottom-left, as the KLIPY terms require.</summary>
    private static void DrawChatGifWatermark(ImDrawListPtr dl, Vector2 pos,
        Vector2 max, float alpha)
    {
        var wrap = SpheneUI.Media.Texture(KlipyMarkKey, KlipyMarkPng);
        if (wrap == null)
        {
            return;
        }
        var wmH = 11f * SpheneUI.Scale;
        var wmW = wmH * ((float)wrap.Width / wrap.Height);
        var pad = 2.5f * SpheneUI.Scale;
        var inset = 5f * SpheneUI.Scale;
        var plateMin = new Vector2(pos.X + inset,
            max.Y - inset - wmH - pad * 2f);
        var plateMax = plateMin + new Vector2(wmW + pad * 2.5f,
            wmH + pad * 2f);
        dl.AddRectFilled(plateMin, plateMax,
            ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.45f * alpha)),
            3f * SpheneUI.Scale);
        var imgMin = plateMin + new Vector2(pad * 1.25f, pad);
        SpheneUI.Media.ImageInRect(dl, wrap, imgMin,
            imgMin + new Vector2(wmW, wmH),
            tint: new Vector4(1f, 1f, 1f, alpha));
    }

    private const string KlipyMarkKey = "klipy-watermark";
    private const string KlipyMarkResource = "Sphene.Resources.Gifs.klipy-mark.png";

    private static byte[]? KlipyMarkPng()
    {
        try
        {
            using var stream = typeof(SpheneHubUi).Assembly
                .GetManifestResourceStream(KlipyMarkResource);
            if (stream == null)
            {
                return null;
            }
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Consent prompt inside a received GIF plate when external media is disabled.</summary>
    private void DrawChatGifConsent(ImDrawListPtr dl, Vector2 pos,
        Vector2 size, string gifId, float alpha)
    {
        using var _ = ImRaii.PushId("chatgif-consent-" + gifId);
        var style = ImGui.GetStyle();
        var label = "GIF";
        var ls = ImGui.CalcTextSize(label);
        var labelCol = SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
            SpheneUI.Colors.TextMuted, 0.8f * alpha));
        const string btnLabel = "Enable";
        var btnW = ImGui.CalcTextSize(btnLabel).X + style.FramePadding.X * 2f;
        var gap = 6f;
        var totalH = ls.Y + ImGui.GetFrameHeight() + gap;
        var labelY = pos.Y + (size.Y - totalH) * 0.5f;
        dl.AddText(new Vector2(pos.X + (size.X - ls.X) * 0.5f, labelY),
            labelCol, label);
        ImGui.SetCursorScreenPos(new Vector2(
            pos.X + (size.X - btnW) * 0.5f, labelY + ls.Y + gap));
        if (SpheneUI.Controls.Button(btnLabel + "##chatgif-consent"))
        {
            _configService.Current.ChatExternalMediaEnabled = true;
            _configService.Save();
        }
        SpheneUI.AttachTooltip("Loads GIFs from " + _gifProvider.DisplayName
            + " servers. Can be changed in Settings anytime.");
    }

    /// <summary>Encryption status line plus a verify affordance - honest about legacy plaintext and undecryptable rows.</summary>
    private void DrawChatSecurityStrip(UserData user, string uid)
    {
        var items = _chatService.History(uid);
        var hasPlain = false;
        var hasSealed = false;
        var hasLocked = false;
        for (var i = 0; i < items.Count; i++)
        {
            hasPlain |= items[i].IsPlaintext;
            hasSealed |= items[i].IsSealed;
            hasLocked |= items[i].State == ChatEntryState.Undecryptable;
        }

        if (!_chatService.PeerKeyChanged(uid))
        {
            // Re-arm the dismiss set so the next change warns again.
            _chatKeyWarnDismissed.Remove(uid);
        }
        else if (!_chatKeyWarnDismissed.Contains(uid))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, SpheneUI.Palette.NetworkWarning))
            {
                SpheneUI.Icons.Icon(FontAwesomeIcon.ExclamationTriangle);
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            SpheneUI.Text.Muted("Encryption key changed - verify before trusting.");
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Dismiss##keywarn"))
            {
                _chatKeyWarnDismissed.Add(uid);
                _chatService.DismissPeerKeyChange(uid);
            }
        }

        var (icon, label, color) = hasPlain
            ? (FontAwesomeIcon.LockOpen,
               "New messages are end-to-end encrypted · older history is still plaintext",
               SpheneUI.Palette.NetworkWarning)
            : (FontAwesomeIcon.Lock,
               "End-to-end encrypted",
               SpheneUI.Palette.NetworkActive);
        using (ImRaii.PushColor(ImGuiCol.Text, color))
        {
            SpheneUI.Icons.Icon(icon);
        }
        // The lock icon itself is the verify affordance.
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        SpheneUI.AttachTooltip("Verify identity");
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            ImGui.OpenPopup("chat-verify##" + uid);
        }
        ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
        SpheneUI.Text.Muted(label + (hasLocked
            ? " · some messages can't be decrypted here"
            : string.Empty));

        var chatBlocked = IsBlocked(uid);
        var actionSize = ImGui.GetFrameHeight();
        var actionsW = actionSize * 2f + SpheneUI.Spacing.X4.Scaled;
        ImGui.SameLine(ImGui.GetCursorPosX()
            + Math.Max(0f, SpheneUI.Controls.BoundedAvailX() - actionsW));
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Flag,
                height: actionSize, width: actionSize))
        {
            OpenContentReport(new ReportCreateDto(
                ReportTargetKind.Profile, 0, ReportReason.Spam,
                TargetUid: uid,
                ContentSnapshotJson: ReportSnapshot.Profile(uid, user.Alias, null)));
        }
        SpheneUI.AttachTooltip($"Report {user.AliasOrUID} to the admin team");
        ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
        if (SpheneUI.Icons.Button(chatBlocked ? FontAwesomeIcon.Undo : FontAwesomeIcon.Ban,
                height: actionSize, width: actionSize))
        {
            ToggleBlock(uid);
        }
        SpheneUI.AttachTooltip(chatBlocked
            ? $"Unblock {user.AliasOrUID}"
            : $"Block {user.AliasOrUID} - they can no longer message you");
        DrawChatVerifyPopup(user, uid);
        if (chatBlocked)
        {
            SpheneUI.Text.Muted("Blocked - this user can't message you and you can't message them.");
        }
    }

    private readonly ConcurrentDictionary<string, (Task<string?> Task, DateTime At)>
        _chatSafetyNumbers = new(StringComparer.Ordinal);

    /// <summary>Verification popup - pairwise safety number plus peer key fingerprint, recomputed at most every 30s.</summary>
    private void DrawChatVerifyPopup(UserData user, string uid)
    {
        var popupId = "chat-verify##" + uid;
        if (!SpheneUI.Popups.BeginStyled(popupId))
        {
            return;
        }
        try
        {
            if (!_chatSafetyNumbers.TryGetValue(uid, out var cached)
                || DateTime.UtcNow - cached.At > TimeSpan.FromSeconds(30))
            {
                cached = (_chatService.SafetyNumberFor(uid), DateTime.UtcNow);
                _chatSafetyNumbers[uid] = cached;
            }
            var task = cached.Task;
            var number = task.IsCompletedSuccessfully ? task.Result : null;
            var fingerprint = _chatService.PeerFingerprintFor(uid);
            SpheneUI.Text.Muted($"Verify {user.AliasOrUID}");
            if (!task.IsCompleted)
            {
                SpheneUI.Text.Muted("Resolving encryption keys...");
            }
            else if (number == null)
            {
                SpheneUI.Text.Muted("Encryption keys for this contact are not known yet.");
            }
            else
            {
                SpheneUI.Text.Muted("Compare this safety number with your contact -");
                SpheneUI.Text.Muted("if it matches on both sides, messages can't be");
                SpheneUI.Text.Muted("intercepted by the server.");
                SpheneUI.Text.Muted(number);
                if (fingerprint != null)
                {
                    SpheneUI.Text.Muted($"Key: {fingerprint}");
                }
            }
        }
        finally
        {
            SpheneUI.Popups.EndStyled();
        }
    }

    /// <summary>Fixed chrome of the friend detail view - themed hero banner plus the friend tab strip.</summary>
    private void DrawFriendChrome(Pair pair, Vector4 accent,
        SpheneUI.Profile.HeroHost heroHost)
    {
        var theme = SpheneTheme.Current;
        var profile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
        var friendTheme = profile.ProfileTheme.Value;
        var avatar = GetFriendTexture(FriendAvatarKey, profile.ImageData.Value);
        var banner = GetFriendTexture(FriendBannerKey, profile.BannerImageData.Value);

        var friendSubtitle = !string.IsNullOrWhiteSpace(pair.UserData.Alias)
            ? "@" + pair.UserData.Alias
            : string.Empty;
        var friendBlocked = IsBlocked(pair.UserData.UID);
        SpheneUI.Profile.Hero(pair.UserData.PreferredName, friendSubtitle, profile,
            avatar, banner, friendTheme, accent, theme.AccentBlue,
            isNsfw: profile.IsNSFW,
            drawStats: profile.FollowerCount is { } friendFollowers
                ? _ => DrawFollowStats(friendFollowers, profile.FollowingCount ?? 0)
                : null,
            presence: pair.IsMutuallyVisible || pair.IsOnline
                ? SpheneUI.Palette.NetworkActive : (Vector4?)null,
            actions:
            [
                new(friendBlocked ? FontAwesomeIcon.Undo : FontAwesomeIcon.Ban,
                    friendBlocked ? "Unblock" : "Block",
                    friendBlocked
                        ? $"Unblock {pair.UserData.AliasOrUID} - they can message you again"
                        : $"Block {pair.UserData.AliasOrUID} - they can no longer message you",
                    () => ToggleBlock(pair.UserData.UID),
                    Tint: friendBlocked ? SpheneUI.Palette.Warning
                        : SpheneUI.Palette.NetworkDisconnected),
                new(FontAwesomeIcon.Flag, "Report",
                    "Report this profile to the admin team",
                    () => OpenContentReport(new ReportCreateDto(
                        ReportTargetKind.Profile, 0, ReportReason.Spam,
                        TargetUid: pair.UserData.UID,
                        ContentSnapshotJson: ReportSnapshot.Profile(pair.UserData.UID,
                            pair.UserData.Alias, profile.Description)))),
            ],
            host: heroHost);

        // Sub-pages reset between friends unless a deep link planted a target tab.
        if (!string.Equals(_friendPageUid, pair.UserData.UID, StringComparison.Ordinal))
        {
            _friendPageUid = pair.UserData.UID;
            _friendPageTab = _pendingFriendTab ?? 0;
            _profileViewerImages.Clear();
            _friendActivity.Invalidate();
        }
        else if (_pendingFriendTab is { } friendTab)
        {
            _friendPageTab = friendTab;
        }
        _pendingFriendTab = null;
        _friendTabItems.Clear();
        _friendTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.IdCard, "Profile"));
        _friendTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.Images, "Gallery"));
        _friendTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.FeatherAlt, "Chronicles"));
        _friendTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.Comment, "Chat"));
        _friendTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.Bolt, "Activity"));
        _friendPageTab = Math.Clamp(_friendPageTab, 0, _friendTabItems.Count - 1);
        var clickedTab = SpheneUI.Controls.TabBar("##friend-tabs", _friendTabItems,
            _friendPageTab, accent);
        if (clickedTab >= 0 && clickedTab != _friendPageTab)
        {
            _friendPageTab = clickedTab;
            _friendTabSwitchT = 0f;
            CloseEmbeddedViewers();
        }
    }

    /// <summary>Scrollable body of the friend detail view with the tab-switch slide ease and image viewer.</summary>
    private void DrawFriendView(Pair pair, Vector4 accent)
    {
        var vis = (ProfileVisibility)_spheneProfileManager
            .GetSpheneProfile(pair.UserData).Visibility;
        _friendTabSwitchT = MathF.Min(1f, _friendTabSwitchT + ImGui.GetIO().DeltaTime / 0.16f);
        var tabEase = 1f - MathF.Pow(1f - _friendTabSwitchT, 3f);
        var tabIndent = (1f - tabEase) * 14f * SpheneUI.Scale;
        if (tabIndent > 0.01f)
        {
            ImGui.Indent(tabIndent);
        }
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.35f + 0.65f * tabEase);
        var nsfwGated = _spheneProfileManager.IsNsfwGated(pair.UserData);
        switch (_friendPageTab)
        {
            case 1:
                if (nsfwGated) DrawNsfwGatePanel(accent); else DrawFriendProfileGallery(pair, accent);
                break;
            case 2:
                if (nsfwGated) DrawNsfwGatePanel(accent); else DrawFriendProfileBlog(pair, accent);
                break;
            case 3:
                DrawFriendChat(pair.UserData, accent);
                break;
            case 4:
                DrawFriendActivity(pair, accent);
                break;
            default:
                if (nsfwGated) DrawNsfwGatePanel(accent); else DrawFriendProfilePage(pair, vis, accent);
                break;
        }
        ImGui.PopStyleVar();
        if (tabIndent > 0.01f)
        {
            ImGui.Unindent(tabIndent);
        }

        DrawProfileViewerOverlay();
    }

    /// <summary>Activity tab - the friend's public-facing activity; the server applies the full gate chain.</summary>
    private void DrawFriendActivity(Pair pair, Vector4 accent)
    {
        var now = DateTime.UtcNow;
        // Quiet revalidation while the tab stays open - a missed push must not pin stale rows.
        if (_friendActivity.IsStale(now, CommunityRevalidation))
        {
            _friendActivity.ActivityChanged(now);
        }
        if (_apiController.IsConnected && _friendActivity.ShouldRequest(now)
            && _friendActivity.TryBeginRefresh(out var request))
        {
            _ = FetchFriendActivity(pair.UserData.UID, request);
        }
        var items = _friendActivity.Items;
        SpheneUI.Layout.SectionCard(() =>
        {
            if (items.Count == 0 && _friendActivity.IsLoading)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
                return;
            }
            if (items.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Bolt,
                    "No recent activity", "Posts and interactions will land here.");
                return;
            }
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (i > 0)
                {
                    SpheneUI.Layout.ItemSeparator();
                }
                if (FeedItemRow.Draw($"fact-{item.Kind}-{item.Id}-{i}", item,
                        "hub:", fallbackAccent: accent,
                        onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                        shellAvatarFor: ShellAvatar,
                    onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                {
                    NavigateFeedItem(item);
                }
            }
            DrawFeedLoadTail("factmore", _friendActivity.HasMore,
                _friendActivity.IsLoading, _friendActivity.PageFailed,
                () => LoadMoreFriendActivity(pair), accent);
        }, title: "Activity", icon: FontAwesomeIcon.Bolt, accentColor: accent);
    }

    /// <summary>Pages the next profile-activity slice; failures keep the cursor so the retry reuses it.</summary>
    private Task LoadMoreFriendActivity(Pair pair)
    {
        return _friendActivity.TryBeginPage(out var request)
            ? FetchFriendActivity(pair.UserData.UID, request) : Task.CompletedTask;
    }

    private async Task FetchFriendActivity(string uid, CommunityFeedStore.FeedRequest request)
    {
        try
        {
            await _friendActivity.ReadVisiblePages(request, dto => _apiController.UserGetProfileActivity(uid, dto))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _friendActivity.ApplyFailure(request, DateTime.UtcNow);
            _logger.LogDebug(ex, "Failed to load profile activity for {UID}", uid);
        }
        finally { _friendActivity.EndRequest(request); }
    }

    /// <summary>The Profile sub-tab of the friend view · connection status and privacy hints.</summary>
    private void DrawFriendProfilePage(Pair pair, ProfileVisibility vis, Vector4 accent)
    {
        var statusText = pair.IsMutuallyVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline";
        var statusColor = pair.IsMutuallyVisible || pair.IsOnline
            ? SpheneUI.Palette.NetworkActive : SpheneUI.Colors.TextMuted;
        var note = pair.GetNote();
        var editingNote = string.Equals(_noteEditUid, pair.UserData.UID, StringComparison.Ordinal);

        // Personal overview first. All content rides the same server-gated extras the dedicated tabs use.
        var friendProfile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
        var friendExtras = _spheneProfileManager.GetProfileExtras(pair.UserData);
        void DrawFriendChronicles()
        {
            DrawChroniclePreviewSection(friendExtras, accent, isOwn: false,
                () => NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair,
                    SubPage: 2)),
                id => NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair,
                    SubPage: 2, ChroniclePostId: id)));
        }
        // About-me beside Recent Chronicles. Unset bios never render a card.
        if (HasVisibleBio(friendProfile))
        {
            using var cols = SpheneUI.Layout.BeginCardColumns("##friend-overview-cols", 2);
            if (cols.Success)
            {
                ImGui.TableSetupColumn("chronicles", ImGuiTableColumnFlags.WidthStretch, 1.5f);
                ImGui.TableSetupColumn("aboutme", ImGuiTableColumnFlags.WidthStretch, 1f);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                DrawFriendChronicles();
                ImGui.TableSetColumnIndex(1);
                DrawProfileAboutMe(friendProfile, accent, canEdit: false);
            }
        }
        else
        {
            DrawFriendChronicles();
        }
        DrawPhotoPreviewSection(friendExtras, pair.UserData.UID,
            $"friend:{pair.UserData.UID}", accent, isOwn: false,
            () => NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair,
                SubPage: 1)));

        SyncshellCommunityView.Widget("friend-connection", "Connection",
            FontAwesomeIcon.Link, null, accent, () =>
        {
            var statusValue = "\u25CF " + statusText;
            if (pair.IsMutuallyVisible && !string.IsNullOrEmpty(pair.PlayerName))
            {
                statusValue += $" ({pair.PlayerName})";
            }
            SpheneUI.Rows.Value("Status", statusValue, FontAwesomeIcon.InfoCircle,
                valueColor: statusColor);

            SpheneUI.Layout.Separator();
            if (editingNote)
            {
                DrawFriendNoteEditRow(pair);
            }
            else
            {
                SpheneUI.Rows.Nav("Your note", note ?? " · ", () =>
                {
                    _noteEditUid = pair.UserData.UID;
                    _noteEditBuffer = note ?? string.Empty;
                }, FontAwesomeIcon.StickyNote);
            }

            if (pair.UserPair != null)
            {
                SpheneUI.Layout.Separator();
                SpheneUI.Rows.Value("Paired",
                    pair.IsDirectlyPaired ? "Directly" : "Via syncshells", FontAwesomeIcon.UserCheck);
                if (pair.UserPair.OwnPermissions.IsPaused())
                {
                    SpheneUI.Layout.Separator();
                    SpheneUI.Rows.Value("Sync to them", "Paused", FontAwesomeIcon.Pause,
                        valueColor: SpheneUI.Colors.Warning);
                }
                if (pair.UserPair.OtherPermissions.IsPaused())
                {
                    SpheneUI.Layout.Separator();
                    SpheneUI.Rows.Value("Sync to you", "Paused", FontAwesomeIcon.Pause,
                        valueColor: SpheneUI.Colors.Warning);
                }
                foreach (var gid in pair.UserPair.Groups)
                {
                    var shell = _pairManager.GroupPairs.Keys.FirstOrDefault(k =>
                        k.Group != null && string.Equals(k.Group.GID, gid, StringComparison.Ordinal));
                    if (shell?.Group != null)
                    {
                        SpheneUI.Layout.Separator();
                        var capturedGid = gid;
                        SpheneUI.Rows.Nav(shell.GroupAliasOrGID, null,
                            () => NavigateTo(new HubLocation(SpheneHubPage.Syncshells, capturedGid, null)),
                            FontAwesomeIcon.Users);
                    }
                }
            }
        },
        null,
        editingNote ? null : (FontAwesomeIcon.Pen,
            (string.IsNullOrEmpty(note) ? "Add a note for " : "Edit your note for ")
            + pair.UserData.PreferredName,
            (Action)(() =>
            {
                _noteEditUid = pair.UserData.UID;
                _noteEditBuffer = note ?? string.Empty;
            })));

        if (!vis.HasFlag(ProfileVisibility.HideLinks))
        {
            var friendLinks = _spheneProfileManager.GetSpheneProfile(pair.UserData).Links?
                .Where(l => !string.IsNullOrWhiteSpace(l.Url)).ToList();
            if (friendLinks is { Count: > 0 })
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SyncshellCommunityView.Widget("friend-links", "Links",
                    FontAwesomeIcon.Link, friendLinks.Count, accent, () =>
                    {
                        SpheneUI.Layout.CardGrid(friendLinks, 170f * SpheneUI.Scale, (link, i) =>
                            SyncshellCommunityView.DrawLinkCard(link.Label, link.Url, link.Icon,
                                accent, i));
                    });
            }
        }

        var hiddenHints = new List<string>();
        if (vis.HasFlag(ProfileVisibility.HideProfilePicture)) hiddenHints.Add("profile picture");
        if (vis.HasFlag(ProfileVisibility.HideBanner)) hiddenHints.Add("banner");
        if (vis.HasFlag(ProfileVisibility.HideDescription)) hiddenHints.Add("description");
        if (vis.HasFlag(ProfileVisibility.HideStatusMessage)) hiddenHints.Add("status message");
        if (vis.HasFlag(ProfileVisibility.HideTags)) hiddenHints.Add("tags");
        if (vis.HasFlag(ProfileVisibility.HideLinks)) hiddenHints.Add("links");
        if (hiddenHints.Count > 0)
        {
            SpheneUI.Layout.Callout(
                $"{pair.UserData.AliasOrUID} hides their {string.Join(", ", hiddenHints)}.",
                FontAwesomeIcon.EyeSlash, SpheneUI.Colors.TextMuted, title: "Private sections");
        }
    }

    /// <summary>Inline note editor row - enter commits, right-click cancels.</summary>
    private void DrawFriendNoteEditRow(Pair pair)
    {
        SpheneUI.GroupState.RowStart();
        var inputW = MathF.Min(320f * SpheneUI.Scale, ImGui.GetContentRegionAvail().X);
        if (SpheneUI.Controls.InputTextWithHint("##friendNoteEdit",
                "Your note for them", ref _noteEditBuffer, 100,
                ImGuiInputTextFlags.EnterReturnsTrue, preferredWidth: inputW))
        {
            _serverConfigurationManager.SetNoteForUid(pair.UserData.UID,
                _noteEditBuffer.Trim(), save: true);
            _noteEditUid = null;
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _noteEditUid = null;
        }
        SpheneUI.AttachTooltip("Hit ENTER to save\nRight click to cancel");
        SpheneUI.GroupState.RowEnd();
    }

    /// <summary>Projects profile extras images onto the shared gallery viewer DTO.</summary>
    private static void ToViewerImages(IReadOnlyList<UserProfileGalleryImageDto> images,
        List<SyncshellGalleryImageDto> target, string ownerKey)
    {
        target.Clear();
        foreach (var img in images)
        {
            target.Add(new SyncshellGalleryImageDto(img.Id, ownerKey, img.ImageBase64,
                img.FileName, img.ContentType, img.Size, img.Caption, img.SortOrder,
                img.CreatedAt, img.AlbumId, null, SyncshellGalleryImageStatus.Published,
                img.LikeCount, img.LikedByMe, ImageMediaHash: img.ImageMediaHash,
                ViewCount: img.ViewCount));
        }
    }

    /// <summary>Shared photo lightbox for both profile surfaces · same open ease as community.</summary>
    private void DrawProfileViewerOverlay()
    {
        if (_profileViewerImages.Count == 0)
        {
            return;
        }
        _profileViewerOpenT = MathF.Min(1f, _profileViewerOpenT + ImGui.GetIO().DeltaTime / 0.2f);
        var hostPos = ImGui.GetWindowPos();
        var hostSize = ImGui.GetWindowSize();
        // Child overlay in the host's draw list -
        // cannot lose z-order. The resize hit test pierces child windows so the grip keeps working.
        ImGui.SetCursorScreenPos(hostPos);
        ImGui.BeginChild("##profile-viewer", hostSize, false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoBackground);
        try
        {
            var isOwnViewer = _profileViewerKey?.StartsWith("own:", StringComparison.Ordinal) == true;
            EnsureProfileImageViewMarked(_profileViewerIndex, isOwnViewer);
            var keepOpen = SyncshellImageViewer.Draw(_profileViewerImages, _profileViewerIndex,
                "hubprofile:", _profileViewerKey ?? string.Empty, closeOnBackdrop: true,
                setIndex: i => _profileViewerIndex = i,
                onClose: () =>
                {
                    _profileViewerImages.Clear();
                    _photoEditOpen = false;
                    _photoEditImageId = 0;
                    _photoEditError = null;
                },
                onPopOut: () =>
                {
                    Mediator.Publish(new OpenSyncshellImageViewerMessage(
                        new List<SyncshellGalleryImageDto>(_profileViewerImages),
                        _profileViewerIndex, _profileViewerKey ?? string.Empty,
                        ProfileViewerTitle()));
                    _profileViewerImages.Clear();
                    _photoEditOpen = false;
                    _photoEditImageId = 0;
                    _photoEditError = null;
                },
                openT: _profileViewerOpenT,
                onLike: i => _ = ToggleProfileImageLike(i),
                editOpen: isOwnViewer && _photoEditOpen,
                onEditToggle: isOwnViewer ? () =>
                {
                    _photoEditOpen = !_photoEditOpen;
                    if (!_photoEditOpen) _photoEditImageId = 0;
                }
                : null,
                drawEditor: isOwnViewer ? DrawPhotoEditor : null,
                editHeight: isOwnViewer ? 76f * SpheneUI.Scale
                    + (_photoEditError != null ? ImGui.GetTextLineHeight() + 8f * SpheneUI.Scale : 0f)
                    : null);
            if (_pendingViewerRemoveId is { } removedId)
            {
                _profileViewerImages.RemoveAll(v => v.Id == removedId);
                _pendingViewerRemoveId = null;
                _profileViewerIndex = Math.Clamp(_profileViewerIndex, 0,
                    Math.Max(0, _profileViewerImages.Count - 1));
            }
            if (!keepOpen)
            {
                _profileViewerImages.Clear();
                _photoEditOpen = false;
                _photoEditImageId = 0;
                _photoEditError = null;
            }
        }
        catch (Exception ex)
        {
            // A broken overlay must close, not linger invisible while it eats input.
            SpheneUI.LogError(ex, "Profile viewer draw failed");
            _profileViewerImages.Clear();
            _photoEditOpen = false;
            _photoEditImageId = 0;
            _photoEditError = null;
        }
        finally
        {
            ImGui.EndChild();
        }
    }

    /// <summary>Display title for the gallery popout - a real name, never the raw owner key.</summary>
    private string ProfileViewerTitle()
    {
        var key = _profileViewerKey ?? string.Empty;
        if (key.StartsWith("friend:", StringComparison.Ordinal))
        {
            var pair = _pairManager.GetPairByUID(key["friend:".Length..]);
            return pair != null ? $"{pair.UserData.PreferredName} · Gallery" : "Gallery";
        }
        return "My Gallery";
    }

    /// <summary>
    /// Reports the visible profile-gallery photo as viewed once per session -
    /// own-gallery reads and the "pub:" preview of a non-member's photo both count for the owner, never for self.
    /// </summary>
    private void EnsureProfileImageViewMarked(int index, bool isOwnViewer)
    {
        if (isOwnViewer || index < 0 || index >= _profileViewerImages.Count)
        {
            return;
        }
        var img = _profileViewerImages[index];
        if (!_galleryViewsMarked.Add($"{_profileViewerKey}:{img.Id}"))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.UserMarkProfileGalleryImageViewed(
                    new UserProfileGalleryImageRequestDto(
                        new UserData(_apiController.UID), img.Id))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to mark profile photo {Id} viewed", img.Id);
            }
        });
    }

    /// <summary>Fire-and-forget "seen" marker for a community photo - the uploader's own reads never count.</summary>
    private void MarkCommunityImageViewed(GroupData groupData, SyncshellGalleryImageDto img)
    {
        if (img.Id <= 0
            || string.Equals(img.UploadedByUid, _apiController.UID, StringComparison.Ordinal))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.GroupMarkCommunityGalleryImageViewed(
                    new SyncshellGalleryImageRequestDto(groupData, img.Id))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to mark gallery image {Id} viewed", img.Id);
            }
        });
    }

    /// <summary>Opens a feed thumbnail in the image-viewer popout; photo rows resolve their canonical gallery payload after opening.</summary>
    private void OpenFeedItemPhoto(SyncshellCommunityFeedItemDto item)
    {
        var img = new SyncshellGalleryImageDto(item.ItemId ?? item.Id,
            item.GroupGID ?? string.Empty, item.ThumbnailBase64, null, null, null,
            item.Title, 0, item.TimestampUtc, null, item.ActorUid,
            SyncshellGalleryImageStatus.Published,
            LikeCount: item.LikeCount ?? 0, LikedByMe: item.LikedByMe,
            ImageMediaHash: item.FullMediaHash ?? item.ThumbnailMediaHash,
            ViewCount: item.ViewCount);
        Mediator.Publish(new OpenSyncshellImageViewerMessage(
            new List<SyncshellGalleryImageDto> { img }, 0,
            item.GroupGID ?? string.Empty, item.Title,
            ResolveFullImages: item.Kind == SyncshellFeedItemKind.Photo));
    }

    /// <summary>One-click Like toggle - the response patches the row in place, the feed never reloads.</summary>
    private void ToggleFeedItemLike(SyncshellCommunityFeedItemDto item)
        => ToggleFeedItemReaction(item, ReactionEmojiMap.ThumbsUp);

    /// <summary>Feed-strip reaction toggle - the response patches just this row's counts in place.</summary>
    private void ToggleFeedItemReaction(SyncshellCommunityFeedItemDto item, string emoji)
    {
        var targetKind = ReactionKindFor(item.Kind);
        if (targetKind == null) return;
        var targetId = item.ItemId ?? item.Id;
        var isThumbs = emoji.StartsWith(ReactionEmojiMap.ThumbsUp, StringComparison.Ordinal);
        var set = isThumbs
            ? !item.LikedByMe
            : item.ReactionEmojis?.FirstOrDefault(e => string.Equals(e.Emoji, emoji,
                StringComparison.Ordinal)) is not { ByMe: true };
        _ = SaveFeedReaction(item, targetKind.Value, targetId, emoji, set);
    }

    private static ReactionTargetKind? ReactionKindFor(SyncshellFeedItemKind kind)
        => kind switch
        {
            SyncshellFeedItemKind.News => ReactionTargetKind.News,
            SyncshellFeedItemKind.Event => ReactionTargetKind.Event,
            SyncshellFeedItemKind.Blog => ReactionTargetKind.Blog,
            _ => (ReactionTargetKind?)null,
        };
    private SyncshellCommunityFeedItemDto LiveFeedRow(SyncshellCommunityFeedItemDto item)
    {
        if (ReactionKindFor(item.Kind) is not { } kind) return item;
        var owner = kind == ReactionTargetKind.Blog ? item.TargetOwnerUid ?? item.ActorUid : null;
        var summary = _apiController.Reactions.Read(kind, item.ItemId ?? item.Id, owner,
            string.IsNullOrEmpty(item.GroupGID) ? null : new GroupData(item.GroupGID));
        return summary == null ? item : CommunityFeedStore.WithReactionSummary(item, summary);
    }

    private async Task SaveFeedReaction(SyncshellCommunityFeedItemDto item, ReactionTargetKind kind,
        long id, string emoji, bool set)
    {
        try
        {
            await _apiController.SetReaction(new ReactionSetDto(kind, id, ReactionKind.Like, set,
                OwnerUid: kind == ReactionTargetKind.Blog ? item.TargetOwnerUid ?? item.ActorUid : null,
                Group: string.IsNullOrEmpty(item.GroupGID) ? null : new GroupData(item.GroupGID),
                Emoji: emoji, Toggle: true)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Feed reaction toggle failed");
        }
    }

    /// <summary>Viewer edit drawer - caption field, album chips and two-click delete inside the lightbox.</summary>
    private void DrawPhotoEditor(SyncshellGalleryImageDto img, Vector2 min, float w)
    {
        var scale = SpheneUI.Scale;
        var gap = SpheneUI.Spacing.X8.Scaled;
        if (_photoEditImageId != img.Id)
        {
            _photoEditImageId = img.Id;
            _photoEditCaption = img.Caption ?? string.Empty;
            _photoEditAlbumId = img.AlbumId;
            _photoDeleteArmed = false;
            _photoEditError = null;
        }
        var rowH = ImGui.GetFrameHeight();
        var saveW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Check).X;
        ImGui.SetCursorScreenPos(min);
        SpheneUI.Controls.InputTextWithHint("##photo-edit-cap", "Caption...",
            ref _photoEditCaption, 200, preferredWidth: w - saveW - gap);
        ImGui.SetCursorScreenPos(new Vector2(min.X + w - saveW, min.Y));
        if (_photoEditSaving)
        {
            SpheneUI.Icons.Icon(FontAwesomeIcon.Spinner, SpheneUI.Colors.TextMuted);
        }
        else if (SpheneUI.Icons.Button(FontAwesomeIcon.Check))
        {
            _ = SavePhotoEdit(img);
        }
        SpheneUI.AttachTooltip(_photoEditSaving ? "Saving..." : "Save caption & album");
        var row2Y = min.Y + rowH + 8f * scale;
        ImGui.SetCursorScreenPos(new Vector2(min.X, row2Y));
        var me = new UserData(_apiController.UID);
        DrawAlbumChipRow(_spheneProfileManager.GetProfileExtras(me)?.Albums,
            _photoEditAlbumId, f => _photoEditAlbumId = f, "pea");
        var delW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Trash).X;
        ImGui.SetCursorScreenPos(new Vector2(min.X + w - delW, row2Y));
        if (SpheneUI.Icons.Button(
                _photoDeleteArmed ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.Trash))
        {
            if (_photoDeleteArmed)
            {
                _ = DeleteCurrentViewerPhoto(img);
            }
            else
            {
                _photoDeleteArmed = true;
            }
        }
        SpheneUI.AttachTooltip(_photoDeleteArmed
            ? "Click again to delete this photo" : "Delete photo");
        if (_photoEditError is { } photoEditError)
        {
            ImGui.SetCursorScreenPos(new Vector2(min.X, row2Y + rowH + 4f * scale));
            SpheneUI.Text.Colored(photoEditError, SpheneUI.Palette.Error);
        }
    }

    /// <summary>Saves caption + album and patches both caches; failure keeps the drawer open.</summary>
    private async Task SavePhotoEdit(SyncshellGalleryImageDto img)
    {
        if (_photoEditSaving)
        {
            return;
        }
        _photoEditSaving = true;
        _photoEditError = null;
        try
        {
            var me = new UserData(_apiController.UID);
            var result = await _apiController.UserUpsertProfileGalleryImage(
                new UserProfileGalleryImageUpdateDto(me, img.Id, null, null, null, null,
                    string.IsNullOrWhiteSpace(_photoEditCaption) ? null : _photoEditCaption.Trim(),
                    img.SortOrder, _photoEditAlbumId)).ConfigureAwait(false);
            if (result == null)
            {
                _photoEditError = "Couldn't save the photo - changes kept, try again.";
                return;
            }
            _spheneProfileManager.UpdateProfileExtras(me, e => e with
            {
                Gallery = e.Gallery?.Select(g => g.Id == result.Id ? result : g).ToList()
            });
            var idx = _profileViewerImages.FindIndex(v => v.Id == result.Id);
            if (idx >= 0)
            {
                _profileViewerImages[idx] = _profileViewerImages[idx] with
                {
                    Caption = result.Caption, AlbumId = result.AlbumId, SortOrder = result.SortOrder
                };
            }
            _photoEditOpen = false;
            _photoEditImageId = 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save profile photo {ImageId}", img.Id);
            _photoEditError = "Couldn't save the photo - changes kept, try again.";
        }
        finally
        {
            _photoEditSaving = false;
        }
    }

    /// <summary>Deletes the viewed photo · removal from the viewer list defers one frame.</summary>
    private async Task DeleteCurrentViewerPhoto(SyncshellGalleryImageDto img)
    {
        var me = new UserData(_apiController.UID);
        if (!await _apiController.UserDeleteProfileGalleryImage(
                new UserProfileItemDeleteDto(me, img.Id)).ConfigureAwait(false))
        {
            return;
        }
        _photoDeleteArmed = false;
        _pendingViewerRemoveId = img.Id;
        _spheneProfileManager.UpdateProfileExtras(me, e => e with
        {
            Gallery = e.Gallery?.Where(g => g.Id != img.Id).ToList()
        });
    }

    private void OpenProfileViewer(List<SyncshellGalleryImageDto> images, int index, string ownerKey)
    {
        _profileViewerImages.Clear();
        _profileViewerImages.AddRange(images);
        _profileViewerIndex = index;
        _profileViewerOpenT = 0f;
        _profileViewerKey = ownerKey;
        _photoEditOpen = false;
        _photoEditImageId = 0;
        _photoDeleteArmed = false;
    }

    /// <summary>Own Gallery sub-tab · album chips, grid plus add-photo affordance and per-tile manage.</summary>
    private void DrawOwnProfileGallery(Vector4 accent)
    {
        var me = new UserData(_apiController.UID);
        var extras = _spheneProfileManager.GetProfileExtras(me);
        DrawOwnAlbumsFlyout(extras);
        SyncshellCommunityView.Widget("own-gallery", "Photo wall",
            FontAwesomeIcon.Images, extras?.Gallery?.Count, accent, () =>
        {
            if (_galleryUploadPhase != null)
            {
                SyncshellCommunityView.DrawUploadProgressRow(_galleryUploadPhase);
            }
            if (extras == null)
            {
                SpheneUI.Fx.SkeletonLine(1f, 88f * SpheneUI.Scale);
                return;
            }
            DrawAlbumChipRow(extras.Albums, _ownGalleryAlbumFilter,
                f => _ownGalleryAlbumFilter = f, "pga");
            var gallery = extras.Gallery;
            if (gallery is not { Count: > 0 })
            {
                SpheneUI.Text.MutedWrapped(
                    "No photos yet · drop in venue shots, glamours or event posters and your profile starts telling your story.");
                return;
            }
            var filtered = _ownGalleryAlbumFilter is { } ownFilter
                ? gallery.Where(g => g.AlbumId == ownFilter).ToList()
                : gallery;
            if (filtered.Count == 0)
            {
                SpheneUI.Text.MutedWrapped("Nothing in this album yet · upload while it is selected or move photos via their caption editor.");
                return;
            }
            ToViewerImages(filtered, _profileGalleryScratch, $"own:{_apiController.UID}");
            SyncshellCommunityView.DrawGalleryGrid(_profileGalleryScratch, "hubown:", _apiController.UID,
                onClick: i => OpenProfileViewer(_profileGalleryScratch, i, $"own:{_apiController.UID}"),
                onEdit: i =>
                {
                    OpenProfileViewer(_profileGalleryScratch, i, $"own:{_apiController.UID}");
                    _photoEditOpen = true;
                });
        },
        null,
        (FontAwesomeIcon.FolderOpen, "Manage albums",
            () => SpheneUI.Popups.ToggleFlyout("own-gallery-albums")),
        (FontAwesomeIcon.Plus, "Add photo", PickOwnGalleryImage));
    }

    private string? _chronicleEditorUid;
    private bool EditingOwnChronicle => _chronicleComposer.Open
        && string.Equals(_chronicleEditorUid, _apiController.UID, StringComparison.Ordinal);

    private void StartNewChronicle()
    {
        _chronicleEditorUid = _apiController.UID;
        _chronicleComposer.OpenNew();
        _blogComposer.ShowPreview = false;
        _chronicleError = null;
    }

    /// <summary>Own Chronicles sub-tab - the published list, or the editor workspace while a draft is open.</summary>
    private void DrawOwnProfileBlog(Vector4 accent)
    {
        var me = new UserData(_apiController.UID);
        var extras = _spheneProfileManager.GetProfileExtras(me);
        if (EditingOwnChronicle)
        {
            DrawChronicleEditor(me, accent);
            return;
        }
        var profile = _spheneProfileManager.GetSpheneProfile(me);
        var avatarBytes = profile.ImageData.Value;
        var avatarWrap = avatarBytes.Length == 0 ? null
            : SpheneUI.Media.Texture($"chronicle-author:{me.UID}", () => avatarBytes);
        // One headed card owns the section - reader content draws channel-free.
        SpheneUI.Layout.SectionCard(() =>
        {
            if (extras == null)
            {
                SpheneUI.Fx.SkeletonLine();
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SpheneUI.Fx.SkeletonLine(0.6f);
            }
            else if (extras.Blog is not { Count: > 0 } blog)
            {
                if (_openChronicle is { OwnerUid: var missingOwner }
                    && string.Equals(missingOwner, me.UID, StringComparison.Ordinal))
                {
                    // Deep-linked post missing from the list - deleted or hidden since the feed row was emitted.
                    _openChronicle = null;
                    _chronicleNotice = ChronicleMissingNotice;
                }
                if (_chronicleNotice != null)
                {
                    SpheneUI.Text.ColoredWrapped(_chronicleNotice, SpheneUI.Palette.Warning);
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                }
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.BookOpen, "No Chronicles yet",
                    "Nothing published yet - your first Chronicle could be a venue announcement, a story hook or just a hello.");
            }
            else
            {
                var openPost = _openChronicle is { OwnerUid: var openOwner, Id: var openId }
                    && string.Equals(openOwner, me.UID, StringComparison.Ordinal)
                    ? blog.FirstOrDefault(b => b.Id == openId) : null;
                if (openPost != null)
                {
                    if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, "Back"))
                    {
                        _openChronicle = null;
                    }
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    var captured = openPost;
                    var ops = CommunityComposers.BuildBlogCommentOps(me.UID, captured.Id,
                        () =>
                        {
                            _spheneProfileManager.InvalidateProfileExtras(me);
                            return Task.CompletedTask;
                        },
                        uid => CommunityNameFor(uid, null, null), ProfileForUid);
                    Sphene.UI.Chronicles.ChronicleReaderView.Draw(captured, me.UID,
                        OwnHeroName(), avatarWrap, accent,
                        _blogComments, ops,
                        actions: () =>
                        {
                            using (ImRaii.PushId($"own-blog-post{captured.Id}"))
                            {
                                if (SpheneUI.Icons.Button(FontAwesomeIcon.Pen))
                                {
                                    _chronicleEditorUid = me.UID;
                                    _chronicleComposer.OpenEdit(captured);
                                    _blogComposer.ShowPreview = false;
                                    _chronicleError = null;
                                }
                                SpheneUI.AttachTooltip("Edit Chronicle");
                                ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                                if (SpheneUI.Icons.Button(FontAwesomeIcon.Trash))
                                {
                                    _chronicleDeleteConfirm.Open(() => _ = DeleteOwnBlogPost(captured.Id));
                                }
                                SpheneUI.AttachTooltip("Delete Chronicle");
                            }
                        });
                }
                else
                {
                    if (_openChronicle is { OwnerUid: var staleOwner }
                        && string.Equals(staleOwner, me.UID, StringComparison.Ordinal))
                    {
                        _openChronicle = null;
                        _chronicleNotice = ChronicleMissingNotice;
                    }
                    if (_chronicleNotice != null)
                    {
                        SpheneUI.Text.ColoredWrapped(_chronicleNotice, SpheneUI.Palette.Warning);
                        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    }
                    for (var i = 0; i < blog.Count; i++)
                    {
                        if (i > 0)
                        {
                            SpheneUI.Layout.ItemSeparator();
                        }
                        var captured = blog[i];
                        var item = new SyncshellCommunityFeedItemDto(
                            string.Empty, null, null, SyncshellFeedItemKind.Blog,
                            captured.Id,
                            string.IsNullOrWhiteSpace(captured.Title)
                                ? "Untitled Chronicle" : captured.Title,
                            null, captured.UpdatedAt,
                            ActorUid: me.UID,
                            ActorDisplayName: OwnHeroName(),
                            ThumbnailMediaHash: captured.CoverMediaHash,
                            CommentCount: captured.CommentCount, ViewCount: captured.ViewCount);
                        if (FeedItemRow.Draw($"own-chron-{captured.Id}", item,
                                "chron:", accent, ChronicleRowMeta(captured),
                                profileFor: ProfileForUid,
                                onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                        {
                            _openChronicle = (me.UID, captured.Id);
                        }
                    }
                }
            }
        }, title: "Chronicles", icon: FontAwesomeIcon.FeatherAlt,
            accentColor: accent, count: extras?.Blog?.Count,
            actions: (FontAwesomeIcon.Plus, "Write a Chronicle", StartNewChronicle));
        _chronicleDeleteConfirm.Draw("own-chronicle-delete", "Delete Chronicle?",
            "This permanently removes the Chronicle, its comments and reactions.",
            confirmLabel: "Delete", danger: true);
    }

    /// <summary>Friend Gallery sub-tab · readonly album filter, grid feeding the shared lightbox.</summary>
    private void DrawFriendProfileGallery(Pair pair, Vector4 accent)
    {
        var extras = _spheneProfileManager.GetProfileExtras(pair.UserData);
        SyncshellCommunityView.Widget("friend-gallery", "Photo wall",
            FontAwesomeIcon.Images, extras?.Gallery?.Count, accent, () =>
        {
            if (extras == null)
            {
                SpheneUI.Fx.SkeletonLine(1f, 88f * SpheneUI.Scale);
                return;
            }
            DrawAlbumChipRow(extras.Albums, _friendGalleryAlbumFilter,
                f => _friendGalleryAlbumFilter = f, "fpga");
            var gallery = extras.Gallery;
            if (gallery is not { Count: > 0 })
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Images, "No photos",
                    "This wall is still empty.");
                return;
            }
            var filtered = _friendGalleryAlbumFilter is { } friendFilter
                ? gallery.Where(g => g.AlbumId == friendFilter).ToList()
                : gallery;
            if (filtered.Count == 0)
            {
                SpheneUI.Text.MutedWrapped("Nothing in this album yet.");
                return;
            }
            ToViewerImages(filtered, _profileGalleryScratch, $"friend:{pair.UserData.UID}");
            SyncshellCommunityView.DrawGalleryGrid(_profileGalleryScratch, "hubfriend:", pair.UserData.UID,
                onClick: i => OpenProfileViewer(_profileGalleryScratch, i, $"friend:{pair.UserData.UID}"));
        });
    }

    /// <summary>Friend Chronicles sub-tab - reader cards through the shared ChronicleReaderView.</summary>
    private void DrawFriendProfileBlog(Pair pair, Vector4 accent)
    {
        var extras = _spheneProfileManager.GetProfileExtras(pair.UserData);
        var fProfile = _spheneProfileManager.GetSpheneProfile(pair.UserData);
        var avatarBytes = fProfile.ImageData.Value;
        var avatarWrap = avatarBytes.Length == 0 ? null
            : SpheneUI.Media.Texture($"chronicle-author:{pair.UserData.UID}", () => avatarBytes);
        SpheneUI.Layout.SectionCard(() =>
        {
            if (extras == null)
            {
                SpheneUI.Fx.SkeletonLine();
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SpheneUI.Fx.SkeletonLine(0.6f);
            }
            else if (extras.Blog is not { Count: > 0 } blog)
            {
                if (_openChronicle is { OwnerUid: var missingOwner }
                    && string.Equals(missingOwner, pair.UserData.UID, StringComparison.Ordinal))
                {
                    _openChronicle = null;
                    _chronicleNotice = ChronicleMissingNotice;
                }
                if (_chronicleNotice != null)
                {
                    SpheneUI.Text.ColoredWrapped(_chronicleNotice, SpheneUI.Palette.Warning);
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                }
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.BookOpen, "No Chronicles",
                    "Chronicles shared on this profile will land here.");
            }
            else
            {
                var openPost = _openChronicle is { OwnerUid: var openOwner, Id: var openId }
                    && string.Equals(openOwner, pair.UserData.UID, StringComparison.Ordinal)
                    ? blog.FirstOrDefault(b => b.Id == openId) : null;
                if (openPost != null)
                {
                    if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, "Back"))
                    {
                        _openChronicle = null;
                    }
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    var post = openPost;
                    var ops = CommunityComposers.BuildBlogCommentOps(pair.UserData.UID, post.Id,
                        () =>
                        {
                            _spheneProfileManager.InvalidateProfileExtras(pair.UserData);
                            return Task.CompletedTask;
                        },
                        uid => CommunityNameFor(uid, null, null), ProfileForUid);
                    MarkChronicleViewed(pair.UserData.UID, post.Id);
                    Sphene.UI.Chronicles.ChronicleReaderView.Draw(post,
                        pair.UserData.UID, SyncshellCommunityView.HumanName(pair.UserData)
                            ?? "Unknown user", avatarWrap, accent,
                        _blogComments, ops, actions: () =>
                        {
                            if (SpheneUI.Icons.Button(FontAwesomeIcon.Flag))
                            {
                                OpenContentReport(new ReportCreateDto(
                                    ReportTargetKind.Blog, post.Id, ReportReason.Spam,
                                    OwnerUid: pair.UserData.UID,
                                    ContentSnapshotJson: ReportSnapshot.Post(
                                        ReportTargetKind.Blog, post.Id, pair.UserData.UID,
                                        post.Title, post.Body)));
                            }
                            SpheneUI.AttachTooltip("Report this Chronicle");
                        });
                }
                else
                {
                    if (_openChronicle is { OwnerUid: var staleOwner }
                        && string.Equals(staleOwner, pair.UserData.UID, StringComparison.Ordinal))
                    {
                        _openChronicle = null;
                        _chronicleNotice = ChronicleMissingNotice;
                    }
                    if (_chronicleNotice != null)
                    {
                        SpheneUI.Text.ColoredWrapped(_chronicleNotice, SpheneUI.Palette.Warning);
                        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    }
                    for (var i = 0; i < blog.Count; i++)
                    {
                        if (i > 0)
                        {
                            SpheneUI.Layout.ItemSeparator();
                        }
                        var post = blog[i];
                        var item = new SyncshellCommunityFeedItemDto(
                            string.Empty, null, null, SyncshellFeedItemKind.Blog,
                            post.Id,
                            string.IsNullOrWhiteSpace(post.Title)
                                ? "Untitled Chronicle" : post.Title,
                            null, post.UpdatedAt,
                            ActorUid: pair.UserData.UID,
                            ActorDisplayName: SyncshellCommunityView.HumanName(pair.UserData)
                                ?? "Unknown user",
                            ThumbnailMediaHash: post.CoverMediaHash,
                            CommentCount: post.CommentCount, ViewCount: post.ViewCount);
                        if (FeedItemRow.Draw($"friend-chron-{post.Id}", item,
                                "chron:", accent, ChronicleRowMeta(post),
                                profileFor: ProfileForUid,
                                onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                        {
                            _openChronicle = (pair.UserData.UID, post.Id);
                        }
                    }
                }
            }
        }, title: "Chronicles", icon: FontAwesomeIcon.FeatherAlt,
            accentColor: accent, count: extras?.Blog?.Count);
    }

    /// <summary>Opens the photo studio - the render uploads as a profile gallery photo.</summary>
    private void PickOwnGalleryImage()
    {
        Mediator.Publish(new OpenPhotoStudioMessage(null, PhotoStudioTarget.ProfileGalleryPhoto,
            prepared => _ = UploadOwnGalleryImage(prepared)));
    }

    private async Task UploadOwnGalleryImage(ImageUploadProcessor.Prepared prepared)
    {
        try
        {
            _galleryUploadPhase = "Uploading photo...";
            // Media-store copy first, mirroring the avatar save path - the server
            // stamps the content hash only once the bytes are fetchable.
            await _communityMedia.UploadImageAsync(prepared.Bytes, prepared.ContentType,
                CancellationToken.None).ConfigureAwait(false);
            var me = new UserData(_apiController.UID);
            var result = await _apiController.UserUpsertProfileGalleryImage(
                new UserProfileGalleryImageUpdateDto(me, 0, prepared.Base64,
                    prepared.FileName, prepared.ContentType, prepared.Bytes.Length, null, 0,
                    _ownGalleryAlbumFilter))
                .ConfigureAwait(false);
            if (result != null)
            {
                _spheneProfileManager.UpdateProfileExtras(me, e => e with
                {
                    Gallery = e.Gallery == null ? [result] : [result, .. e.Gallery]
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Profile gallery upload failed");
        }
        finally
        {
            _galleryUploadPhase = null;
        }
    }

    /// <summary>"All" + album filter chips · own galleries get the manage affordance.</summary>
    private static void DrawAlbumChipRow(List<UserProfileGalleryAlbumDto>? albums, long? filter,
        Action<long?> setFilter, string idPrefix)
    {
        // Stale filters (deleted album / other owner's extras) reset to All.
        if (filter is { } stale && albums?.Any(a => a.Id == stale) != true)
        {
            setFilter(null);
            filter = null;
        }
        var gap = SpheneUI.Spacing.X8.Scaled;
        var allSel = filter == null;
        if (SpheneUI.Controls.ToggleChip($"All##{idPrefix}-all", ref allSel))
        {
            setFilter(null);
        }
        if (albums != null)
        {
            foreach (var album in albums)
            {
                ImGui.SameLine(0f, gap);
                var sel = filter == album.Id;
                if (SpheneUI.Controls.ToggleChip(
                        $"{album.Name} ({album.ImageCount})##{idPrefix}-{album.Id}", ref sel))
                {
                    setFilter(sel ? album.Id : null);
                }
            }
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    /// <summary>Anchored album-manage flyout · create, rename, delete.</summary>
    private void DrawOwnAlbumsFlyout(UserProfileExtrasDto? extras)
    {
        if (!SpheneUI.Popups.BeginFlyout("own-gallery-albums"))
        {
            return;
        }
        var scale = SpheneUI.Scale;
        var gap = SpheneUI.Spacing.X8.Scaled;
        SpheneUI.Text.SectionHeader("Photo albums");
        SpheneUI.Controls.InputTextWithHint("##own-album-new", "New album name...",
            ref _ownAlbumName, 80, preferredWidth: 220f * scale);
        ImGui.SameLine(0f, gap);
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_ownAlbumName)))
        {
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Plus)
                && !string.IsNullOrWhiteSpace(_ownAlbumName))
            {
                _ = CreateOwnAlbum(_ownAlbumName.Trim());
            }
            SpheneUI.AttachTooltip("Create album");
        }
        if (extras?.Albums is { Count: > 0 } albums)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            foreach (var album in albums)
            {
                using (ImRaii.PushId($"own-album{album.Id}"))
                {
                    if (_ownAlbumEditId == album.Id)
                    {
                        SpheneUI.Controls.InputTextWithHint("##own-album-ren", "Album name...",
                            ref _ownAlbumEditName, 80, preferredWidth: 180f * scale);
                        ImGui.SameLine(0f, gap);
                        if (SpheneUI.Icons.Button(FontAwesomeIcon.Check))
                        {
                            _ = RenameOwnAlbum(album);
                        }
                        SpheneUI.AttachTooltip("Save name");
                    }
                    else
                    {
                        SpheneUI.Text.Colored($"{album.Name} · {album.ImageCount} photos",
                            SpheneUI.Colors.TextPrimary);
                        ImGui.SameLine(0f, gap);
                        if (SpheneUI.Icons.Button(FontAwesomeIcon.Pen))
                        {
                            _ownAlbumEditId = album.Id;
                            _ownAlbumEditName = album.Name;
                        }
                        SpheneUI.AttachTooltip("Rename album");
                        ImGui.SameLine(0f, gap);
                        if (SpheneUI.Icons.Button(FontAwesomeIcon.Trash))
                        {
                            _ = DeleteOwnAlbum(album.Id);
                        }
                        SpheneUI.AttachTooltip("Delete album · photos move back to All");
                    }
                }
            }
        }
        SpheneUI.Popups.EndFlyout();
    }

    private async Task CreateOwnAlbum(string name)
    {
        var me = new UserData(_apiController.UID);
        var result = await _apiController.UserUpsertProfileGalleryAlbum(
            new UserProfileGalleryAlbumUpdateDto(me, 0, name, 0)).ConfigureAwait(false);
        if (result != null)
        {
            _ownAlbumName = string.Empty;
            _spheneProfileManager.UpdateProfileExtras(me, e => e with
            {
                Albums = e.Albums == null ? [result] : [.. e.Albums, result]
            });
        }
    }

    private async Task RenameOwnAlbum(UserProfileGalleryAlbumDto album)
    {
        var name = _ownAlbumEditName.Trim();
        if (name.Length == 0)
        {
            return;
        }
        var me = new UserData(_apiController.UID);
        var result = await _apiController.UserUpsertProfileGalleryAlbum(
            new UserProfileGalleryAlbumUpdateDto(me, album.Id, name, album.SortOrder))
            .ConfigureAwait(false);
        if (result != null)
        {
            _ownAlbumEditId = 0;
            _spheneProfileManager.UpdateProfileExtras(me, e => e with
            {
                Albums = e.Albums?.Select(a => a.Id == result.Id ? result : a).ToList()
            });
        }
    }

    private async Task DeleteOwnAlbum(long albumId)
    {
        var me = new UserData(_apiController.UID);
        if (await _apiController.UserDeleteProfileGalleryAlbum(
                new UserProfileItemDeleteDto(me, albumId)).ConfigureAwait(false))
        {
            if (_ownGalleryAlbumFilter == albumId)
            {
                _ownGalleryAlbumFilter = null;
            }
            _spheneProfileManager.UpdateProfileExtras(me, e => e with
            {
                Albums = e.Albums?.Where(a => a.Id != albumId).ToList(),
                Gallery = e.Gallery?.Select(g => g.AlbumId == albumId
                    ? g with { AlbumId = null } : g).ToList()
            });
        }
    }

    /// <summary>Toggles a profile-photo like · optimistic in the viewer, patched to cache.</summary>
    private async Task ToggleProfileImageLike(int index)
    {
        if (index < 0 || index >= _profileViewerImages.Count)
        {
            return;
        }
        var img = _profileViewerImages[index];
        _profileViewerImages[index] = img with
        {
            LikedByMe = !img.LikedByMe,
            LikeCount = Math.Max(0, img.LikeCount + (img.LikedByMe ? -1 : 1))
        };
        try
        {
            var result = await _apiController.UserToggleProfileGalleryImageLike(
                new UserProfileGalleryImageLikeDto(new UserData(_apiController.UID), img.Id))
                .ConfigureAwait(false);
            if (result == null)
            {
                if (index < _profileViewerImages.Count && _profileViewerImages[index].Id == img.Id)
                {
                    _profileViewerImages[index] = img;
                }
                return;
            }
            if (index < _profileViewerImages.Count && _profileViewerImages[index].Id == result.ImageId)
            {
                _profileViewerImages[index] = _profileViewerImages[index] with
                {
                    LikedByMe = result.LikedByMe, LikeCount = result.LikeCount
                };
            }
            var ownerUid = OwnerUidFromViewerKey();
            if (ownerUid != null)
            {
                _spheneProfileManager.UpdateProfileExtras(new UserData(ownerUid), e => e with
                {
                    Gallery = e.Gallery?.Select(g => g.Id == result.ImageId
                        ? g with { LikedByMe = result.LikedByMe, LikeCount = result.LikeCount }
                        : g).ToList()
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile photo like toggle failed");
            if (index < _profileViewerImages.Count && _profileViewerImages[index].Id == img.Id)
            {
                _profileViewerImages[index] = img;
            }
        }
    }

    /// <summary>The profile owner's uid behind "own:{uid}" / "friend:{uid}" viewer keys.</summary>
    private string? OwnerUidFromViewerKey()
    {
        var key = _profileViewerKey;
        var colon = key?.IndexOf(':') ?? -1;
        return colon >= 0 ? key![(colon + 1)..] : null;
    }

    /// <summary>Persists the Chronicle draft via the shared blog upsert; the returned DTO reseeds caches and the composer baseline.</summary>
    private async Task SaveChronicle()
    {
        if (_chronicleSaving)
        {
            return;
        }
        _chronicleSaving = true;
        _chronicleError = null;
        try
        {
            var me = new UserData(_apiController.UID);
            var c = _chronicleComposer;
            var result = await _apiController.UserUpsertProfileBlogPost(
                new UserProfileBlogPostUpdateDto(me, c.EditId, c.Title.Trim(),
                    string.IsNullOrWhiteSpace(c.Body) ? null : c.Body, c.Pinned,
                    StatusIntent: c.Draft ? (int)ContentPublishStatus.Draft
                        : (int)ContentPublishStatus.Published,
                    VisibilityScope: c.Scope,
                    CoverMediaHash: c.CoverMediaHash))
                .ConfigureAwait(false);
            if (result != null)
            {
                _spheneProfileManager.UpdateProfileExtras(me, e =>
                {
                    var blog = e.Blog ?? [];
                    var idx = blog.FindIndex(b => b.Id == result.Id);
                    var updated = idx >= 0
                        ? blog.Select((b, i) => i == idx ? result : b).ToList()
                        : [result, .. blog];
                    return e with { Blog = updated };
                });
                c.CommitSaved(result);
            }
            else
            {
                _chronicleError = "The server rejected this Chronicle - check the title and try again.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chronicle save failed");
            _chronicleError = "Saving failed - the server could not be reached.";
        }
        finally
        {
            _chronicleSaving = false;
        }
    }

    private static string ChronicleRowMeta(UserProfileBlogPostDto post)
        => $"{post.ViewCount} {(post.ViewCount == 1 ? "view" : "views")} · "
            + $"{post.CommentCount} {(post.CommentCount == 1 ? "comment" : "comments")}";

    private async Task DeleteOwnBlogPost(long id)
    {
        var me = new UserData(_apiController.UID);
        if (await _apiController.UserDeleteProfileBlogPost(
                new UserProfileItemDeleteDto(me, id)).ConfigureAwait(false))
        {
            _spheneProfileManager.UpdateProfileExtras(me, e => e with
            {
                Blog = e.Blog?.Where(b => b.Id != id).ToList()
            });
        }
    }

    /// <summary>Entity-reference chip navigation - maps NavKey onto HubLocation; unpaired users land on the friends list.</summary>
    private void NavigateEntityRef(string navKey)
    {
        var parts = navKey.Split(':');
        switch (parts[0])
        {
            case "user" when parts.Length > 1:
            case "blog" when parts.Length > 2:
            {
                var isBlog = string.Equals(parts[0], "blog", StringComparison.Ordinal);
                if (string.Equals(parts[1], _apiController.UID, StringComparison.Ordinal))
                {
                    NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null,
                        SubPage: isBlog ? 2 : 0));
                    break;
                }
                var pair = _pairManager.DirectPairs
                    .FirstOrDefault(p => string.Equals(p.UserData.UID, parts[1], StringComparison.Ordinal));
                NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair,
                    SubPage: pair != null && isBlog ? 2 : 0));
                break;
            }
            case "community" when parts.Length > 1:
                // Deep-linked content rides on the location so back/forward restores it.
                SyncshellCommunitySection? refSection = null;
                long? refItemId = null;
                if (parts.Length > 3 && long.TryParse(parts[3], out var refId))
                {
                    if (string.Equals(parts[2], "event", StringComparison.Ordinal))
                    {
                        refSection = SyncshellCommunitySection.Events;
                        refItemId = refId;
                    }
                    else if (string.Equals(parts[2], "post", StringComparison.Ordinal))
                    {
                        refSection = SyncshellCommunitySection.News;
                        refItemId = refId;
                    }
                }
                NavigateTo(new HubLocation(SpheneHubPage.Syncshells, parts[1], null,
                    CommunitySection: refSection, CommunityItemId: refItemId));
                break;
            case "announcement" when parts.Length > 1 && long.TryParse(parts[1], out var annId):
                NavigateTo(new HubLocation(SpheneHubPage.News, null, null, AnnouncementId: annId));
                break;
        }
    }

    /// <summary>Chronicle authoring workspace - ~2/3 editor column + ~1/3 settings rail + pinned action footer; Live Preview opens separately.</summary>
    private void DrawChronicleEditor(UserData me, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var composer = _chronicleComposer;
        var editing = composer.IsEditing;

        // The dirty check guards the destructive Discard, not back navigation (the draft survives switching).
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft,
                editing ? "Chronicles / Edit Chronicle" : "Chronicles / Write a Chronicle"))
        {
            composer.Close();
            _chronicleError = null;
            return;
        }

        var availW = ImGui.GetContentRegionAvail().X;
        var gutter = SpheneUI.Spacing.X16.Scaled;
        var settingsW = Math.Clamp(availW * 0.30f, 200f * scale, 320f * scale);
        var narrow = availW < 560f * scale;
        var mainW = availW - settingsW - gutter;

        void EditorBody(bool stacked)
        {
            var chronicleTitle = composer.Title;
            if (SpheneUI.Controls.InputTextWithHint("##chronicle-title", "Title (optional)...",
                    ref chronicleTitle, 200, preferredWidth: -1f))
            {
                composer.Title = chronicleTitle;
            }
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            DrawChronicleCoverRow(composer);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            _blogComposer.ShowPreview = false;
            var chronicleBody = composer.Body;
            var bodyH = stacked
                ? 280f * scale
                : MathF.Max(120f * scale, ImGui.GetContentRegionAvail().Y
                    - ImGui.GetFrameHeightWithSpacing() * 2f
                    - SpheneUI.Spacing.X4.Scaled);
            if (_blogComposer.Draw("##chronicle-body",
                    ref chronicleBody, 8000, bodyH) is { Length: > 0 } err)
            {
                _chronicleError = err;
            }
            composer.Body = chronicleBody;
        }

        if (narrow)
        {
            // Stacked fallback - the settings rail moves below the fields.
            EditorBody(stacked: true);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawChronicleSettings(composer);
        }
        else
        {
            using (var main = ImRaii.Child("chronicle-editor-main",
                       new Vector2(mainW, -ImGui.GetFrameHeightWithSpacing()
                           - SpheneUI.Spacing.X8.Scaled), border: false))
            {
                if (main.Success)
                {
                    EditorBody(stacked: false);
                }
            }
            ImGui.SameLine(0f, gutter);
            using (var rail = ImRaii.Child("chronicle-editor-settings",
                       new Vector2(settingsW,
                           -ImGui.GetFrameHeightWithSpacing()
                               - SpheneUI.Spacing.X8.Scaled), border: false))
            {
                if (rail.Success)
                {
                    DrawChronicleSettings(composer);
                }
            }
        }

        // Footer - Discard left, Live Preview + Save/Publish right. Cursor setters take window-local x.
        if (_chronicleError is { Length: > 0 } error)
        {
            SpheneUI.Text.Colored(error, SpheneUI.Palette.Warning);
            ImGui.SameLine(0f, SpheneUI.Spacing.X16.Scaled);
        }
        var saveLabel = _chronicleSaving ? "Saving..."
            : editing ? "Save changes"
            : composer.Draft ? "Save draft" : "Publish";
        // Measure with the real button width formula (SegAutoWidth) else the dock lands short and Save overflows.
        var frameH = ImGui.GetFrameHeight();
        var previewW = SpheneUI.Controls.SegAutoWidth("Live Preview",
            FontAwesomeIcon.Eye, frameH);
        var saveW = SpheneUI.Controls.SegAutoWidth(saveLabel, null, frameH);
        var actionsW = previewW + saveW + SpheneUI.Spacing.X8.Scaled;
        if (SpheneUI.Controls.Button("Discard", danger: true))
        {
            composer.Close();
            _chronicleError = null;
        }
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X
            - SpheneUI.Spacing.X8.Scaled;
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), right - actionsW));
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Eye, "Live Preview"))
        {
            Mediator.Publish(new OpenChroniclePreviewMessage(composer, me.UID,
                OwnHeroName(), accent));
        }
        SpheneUI.AttachTooltip("Opens the draft as a visitor would see it - nothing is saved");
        ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        var valid = !string.IsNullOrWhiteSpace(composer.Title)
            || !string.IsNullOrWhiteSpace(composer.Body);
        using (ImRaii.Disabled(!valid || _chronicleSaving))
        {
            if (SpheneUI.Controls.PrimaryButton(saveLabel))
            {
                _ = SaveChronicle();
            }
        }
    }

    /// <summary>Settings rail - visibility, pinned + draft toggles, publishing metadata.</summary>
    private static void DrawChronicleSettings(Sphene.UI.Chronicles.ChronicleComposer c)
    {
        SpheneUI.Text.SectionHeader("Settings");
        SpheneUI.Text.Muted("Who can see this");
        SpheneUI.Controls.Combo("##chronicle-scope",
            new[] { BlogVisibilityScope.Public, BlogVisibilityScope.Pairs,
                BlogVisibilityScope.Private },
            s => s switch
            {
                BlogVisibilityScope.Pairs => "Friends",
                BlogVisibilityScope.Private => "Only me",
                _ => "Everyone",
            },
            s => c.Scope = (int)s,
            (BlogVisibilityScope)c.Scope);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var pinned = c.Pinned;
        if (SpheneUI.Controls.Toggle("Pinned to the top", ref pinned)) c.Pinned = pinned;
        var draft = c.Draft;
        if (SpheneUI.Controls.Toggle("Draft (hidden until published)", ref draft)) c.Draft = draft;
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        SpheneUI.Layout.Separator();
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Text.Muted("Publishing");
        if (c.IsEditing)
        {
            SpheneUI.Text.Muted($"Status · {(c.Draft ? "Draft" : "Published")}");
            if (c.CreatedAt is { } created)
            {
                SpheneUI.Text.Muted($"Written · {SpheneUI.Text.FormatDate(created.ToLocalTime())}");
            }
        }
        else
        {
            SpheneUI.Text.Muted("New Chronicle - not saved yet.");
        }
    }

    /// <summary>Cover row - thumb plus pick/clear; the picker reuses the banner preset and the shared media upload.</summary>
    private void DrawChronicleCoverRow(Sphene.UI.Chronicles.ChronicleComposer c)
    {
        if (c.CoverMediaHash is { } hash
            && MarkdownComposer.MediaClient?.TryGetBytes(hash) is { } coverBytes)
        {
            var wrap = SpheneUI.Media.Texture($"chronicle-cover-edit:{hash}",
                () => coverBytes);
            if (wrap != null)
            {
                var dl = ImGui.GetWindowDrawList();
                var w = Math.Min(ImGui.GetContentRegionAvail().X, 220f * SpheneUI.Scale);
                var h = w * 0.38f;
                ImGui.Dummy(new Vector2(w, h));
                SpheneUI.Media.ImageInRect(dl, wrap, ImGui.GetItemRectMin(),
                    ImGui.GetItemRectMax(), ImageFit.Cover,
                    rounding: 6f * SpheneUI.Scale);
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        }
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Image,
                c.CoverMediaHash == null ? "Add cover" : "Replace cover"))
        {
            Mediator.Publish(new OpenPhotoStudioMessage(null,
                PhotoStudioTarget.ProfileBanner,
                prepared => _ = UploadChronicleCover(prepared)));
        }
        if (c.CoverMediaHash != null)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Remove cover"))
            {
                c.CoverMediaHash = null;
            }
        }
    }

    /// <summary>Uploads the prepared cover through the shared media pipeline.</summary>
    private async Task UploadChronicleCover(ImageUploadProcessor.Prepared prepared)
    {
        var media = MarkdownComposer.MediaClient;
        if (media == null)
        {
            _chronicleError = "Media channel unavailable - the cover was not attached.";
            return;
        }
        var hash = await media.UploadImageAsync(prepared.Bytes, prepared.ContentType,
            CancellationToken.None).ConfigureAwait(false);
        if (hash == null)
        {
            _chronicleError = "Cover upload to the media store failed.";
            return;
        }
        _chronicleComposer.CoverMediaHash = hash;
    }

    private bool IsStillPaired(Pair pair)
    {
        var uid = pair.UserData.UID;
        foreach (var p in _pairManager.DirectPairs)
        {
            if (string.Equals(p.UserData.UID, uid, StringComparison.Ordinal)) return true;
        }
        foreach (var p in _pairManager.PairsWithGroups.Keys)
        {
            if (string.Equals(p.UserData.UID, uid, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private GroupFullInfoDto? GetSelectedGroup()
    {
        if (_selectedGroupGid == null)
        {
            return null;
        }
        return _pairManager.GroupPairs.Keys.FirstOrDefault(k =>
            k.Group != null && string.Equals(k.Group.GID, _selectedGroupGid, StringComparison.Ordinal));
    }

    private bool CanAdminister(GroupFullInfoDto? group)
    {
        if (group == null || group.Group == null)
        {
            return false;
        }
        return string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal)
            || group.GroupUserInfo.IsModerator();
    }

    private SyncshellAdminUI GetOrCreateAdminPanel(GroupFullInfoDto group)
    {
        if (!_embeddedAdminPanels.TryGetValue(group.Group.GID, out var panel))
        {
            panel = _uiFactory.CreateSyncshellAdminUi(group);
            _embeddedAdminPanels[group.Group.GID] = panel;
        }
        return panel;
    }

    private void DisposeEmbeddedAdminPanels()
    {
        foreach (var panel in _embeddedAdminPanels.Values)
        {
            panel.Dispose();
        }
        _embeddedAdminPanels.Clear();
    }

    internal enum SyncshellDetailTab
    {
        Community = 0,
        Members = 1,
        Settings = 2,
        AreaBinding = 3,
        Staff = 4,
        EventPlanner = 5,
    }

    /// <summary>Whether the viewer holds any staff permission - owner, mod or a staff role with a manage flag.</summary>
    private bool CommunityStaffCanManage(GroupFullInfoDto group)
    {
        if (group.Group == null || !string.Equals(_communityCacheGid, group.Group.GID, StringComparison.Ordinal))
        {
            return false;
        }
        return SyncshellCommunityView.MemberPermissionBits(CommunityCache, _apiController.UID)
            != SyncshellStaffPermission.None;
    }

    /// <summary>One staff-permission check against the cached community roles.</summary>
    private bool CommunityStaffPermission(GroupFullInfoDto group, SyncshellStaffPermission flag)
    {
        if (CanAdminister(group))
        {
            return true;
        }
        return (SyncshellCommunityView.MemberPermissionBits(CommunityCache, _apiController.UID)
            & flag) != SyncshellStaffPermission.None;
    }

    /// <summary>The staff subpage's member list - everyone except the owner, mods flagged.</summary>
    /// <summary>Community name resolution - pair name, identity rows, profile cache; never a uid.</summary>
    private string? CommunityNameFor(string uid, GroupFullInfoDto? group,
        SyncshellCommunityDto? community)
    {
        var name = SyncshellCommunityView.HumanName(_pairManager.GetPairByUID(uid)?.UserData);
        if (name != null) return name;
        name = group?.MemberIdentities != null
            && group.MemberIdentities.TryGetValue(uid, out var g)
            ? SyncshellCommunityView.HumanName(g) : null;
        if (name != null) return name;
        name = SyncshellCommunityView.HumanName(community?.MemberIdentities?
            .FirstOrDefault(u => string.Equals(u.UID, uid, StringComparison.Ordinal)));
        return name ?? _spheneProfileManager.GetPreferredName(uid);
    }

    /// <summary>Profile lookup by uid - comment avatars and feed rows share it.</summary>
    private SpheneProfileData ProfileForUid(string uid)
        => _spheneProfileManager.GetSpheneProfile(new UserData(uid));

    private IReadOnlyList<SyncshellCommunityView.CommunityStaffMember> StaffMembers(
        GroupFullInfoDto group)
        => group.GroupPairUserInfos
            .Where(kv => !string.Equals(kv.Key, group.OwnerUID, StringComparison.Ordinal))
            .OrderByDescending(kv => kv.Value.IsModerator())
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SyncshellCommunityView.CommunityStaffMember(kv.Key,
                CommunityNameFor(kv.Key, group, null) ?? "Unknown user",
                kv.Value.IsModerator()))
            .ToList();

    private void DrawSyncshellsPage()
    {
        var selected = GetSelectedGroup();
        if (_selectedGroupGid != null && selected == null)
        {
            ApplyLocation(new HubLocation(SpheneHubPage.Syncshells, null, null));
        }

        if (selected != null)
        {
            DrawSyncshellDetail(selected);
            return;
        }

        switch (_syncshellSubPage)
        {
            case SyncshellHubSubPage.Join:
                _joinSyncshellUi.DrawEmbeddedContent();
                return;
            case SyncshellHubSubPage.Create:
                _createSyncshellUi.DrawEmbeddedContent();
                return;
        }
        DrawSyncshellList();
    }

    private void DrawSyncshellList()
    {
        var theme = SpheneTheme.Current;
        SpheneUI.Layout.RegisterPageHelp("syncshells", SyncshellsHelpContent);
        var shells = _pairManager.GroupPairs;
        var shellCount = shells.Count;
        var maxShells = _apiController.ServerInfo.MaxGroupsJoinedByUser;

        // Lazy fetches arm here so tab counts resolve while the user sits on the default tab.
        EnsureAreaBoundShellsLoaded();
        EnsureDirectoryLoaded();
        EnsureFavoritesLoaded();

        var discoverCount = _discover.Entries?.Count;
        var followingCount = _favoriteEntries?.Count;
        var tabs = new SpheneUI.Controls.TabItem[]
        {
            new(FontAwesomeIcon.Users, $"Your Syncshells {shellCount}"),
            new(FontAwesomeIcon.Compass, discoverCount is { } dc ? $"Discover {dc}" : "Discover"),
            new(FontAwesomeIcon.Bookmark, followingCount is { } fc ? $"Following {fc}" : "Following"),
        };
        var activeTab = _syncshellSubPage == SyncshellHubSubPage.Discover ? 1
            : _syncshellSubPage == SyncshellHubSubPage.Following ? 2 : 0;
        var hit = SpheneUI.Controls.TabBar("syncshells", tabs, activeTab, theme.AccentBlue);
        if (hit >= 0 && hit != activeTab)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null,
                hit switch
                {
                    1 => (int)SyncshellHubSubPage.Discover,
                    2 => (int)SyncshellHubSubPage.Following,
                    _ => (int)SyncshellHubSubPage.List,
                }));
            return;
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);

        if (_syncshellSubPage == SyncshellHubSubPage.Discover)
        {
            DrawDiscoverSection();
            return;
        }
        if (_syncshellSubPage == SyncshellHubSubPage.Following)
        {
            DrawFollowedSection();
            return;
        }

        var (totalMembers, onlineMembers) = TotalPresence();
        var managedCount = 0;
        foreach (var kv in shells)
        {
            var group = kv.Key;
            if (string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal)
                || group.GroupUserInfo.IsModerator())
            {
                managedCount++;
            }
        }

        var atCap = shellCount >= maxShells;

        SpheneUI.Layout.AccentCard(() =>
        {
            ImGui.AlignTextToFramePadding();
            SpheneUI.Icons.Icon(FontAwesomeIcon.Users, theme.AccentBlue);
            ImGui.SameLine();
            SpheneUI.Text.Plain(shellCount == 0 ? "No Syncshells yet"
                : maxShells > 0 ? $"{shellCount} of {maxShells} Syncshells"
                : $"{shellCount} Syncshells");
            ImGui.SameLine();
            SpheneUI.Text.Muted(shellCount == 0
                ? "· pick a way in below"
                : $"· {totalMembers} members · {onlineMembers} online" +
                  (managedCount > 0 ? $" · {managedCount} managed by you" : ""));
        }, accentColor: theme.AccentBlue, animatedBackdrop: false, id: "syncshell-overview");

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        var tileGap = SpheneUI.Spacing.CardGap.Scaled;
        var tileW = MathF.Floor((ImGui.GetContentRegionAvail().X - tileGap) * 0.5f);
        if (HubTile("join", FontAwesomeIcon.Users, theme.AccentBlue,
                "Join an existing Syncshell", tileW))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null,
                (int)SyncshellHubSubPage.Join));
        }
        SpheneUI.AttachTooltip("Enter the Syncshell ID and password a member gave you · IDs are case sensitive.");
        ImGui.SameLine(0f, tileGap);
        bool createClicked;
        using (ImRaii.Disabled(atCap))
        {
            createClicked = HubTile("create", FontAwesomeIcon.Plus, SpheneUI.Palette.EtherealPurple,
                "Create your own Syncshell", tileW);
        }
        if (!atCap)
        {
            SpheneUI.AttachTooltip(
                "You become the owner · invites, permissions, the welcome page and member management live in its admin area.");
        }
        if (createClicked)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null,
                (int)SyncshellHubSubPage.Create));
        }
        if (atCap)
        {
            var limitText = $"Syncshell limit reached ({shellCount}/{maxShells})";
            ImGui.AlignTextToFramePadding();
            SpheneUI.Icons.Icon(FontAwesomeIcon.ExclamationTriangle, SpheneUI.Colors.Danger);
            ImGui.SameLine();
            SpheneUI.Text.Colored(limitText, SpheneUI.Colors.Danger);
        }

        var areaJoinedGids = new HashSet<string>(StringComparer.Ordinal);
        if (_areaBoundShells != null)
        {
            foreach (var areaShell in _areaBoundShells)
            {
                if (areaShell.Group != null)
                {
                    areaJoinedGids.Add(areaShell.Group.GID);
                }
            }
        }

        var classicShells = shells
            .Where(kv => kv.Key.Group != null && !areaJoinedGids.Contains(kv.Key.Group.GID))
            .OrderBy(k => k.Key.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // Managed shells lead - ownership must never drown inside the member list.
        var managedShells = new List<(GroupFullInfoDto Group, List<Pair> Members, bool AreaBound)>();
        var managedAreaGids = new HashSet<string>(StringComparer.Ordinal);
        var memberShells = new List<(GroupFullInfoDto, List<Pair>, bool)>();
        foreach (var kv in classicShells)
        {
            (IsManaged(kv.Key) ? managedShells : memberShells).Add((kv.Key, kv.Value, false));
        }
        foreach (var kv in shells)
        {
            if (kv.Key.Group != null && areaJoinedGids.Contains(kv.Key.Group.GID)
                && IsManaged(kv.Key))
            {
                managedShells.Add((kv.Key, kv.Value, true));
                managedAreaGids.Add(kv.Key.Group.GID);
            }
        }
        if (managedShells.Count > 0)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Section);
            SpheneUI.Text.SectionHeader("Managed by you");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            DrawShellRowList(managedShells);
        }
        if (memberShells.Count > 0)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Section);
            SpheneUI.Text.SectionHeader(memberShells.Count == classicShells.Count
                ? "Your Syncshells" : "Member of");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            DrawShellRowList(memberShells);
        }

        DrawAreaBoundSection(areaJoinedGids, managedAreaGids);
    }

    /// <summary>Bookmarked shells stay reachable without membership - one row per favorite.</summary>
    private void DrawFollowedSection()
    {
        EnsureFavoritesLoaded();
        if (_favoriteEntries == null)
        {
            SpheneUI.Loading.Inline(SpheneLoadingTheme.Directory, "Loading followed communities");
            return;
        }
        if (_favoriteEntries.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Bookmark,
                "No followed communities",
                "Star a community page to pin it here - membership is not required.");
            return;
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Text.PageIntro(
            "Communities you bookmarked · open a card to visit their public page.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        SpheneUI.Layout.CardGrid(_favoriteEntries, 150f * SpheneUI.Scale, (entry, _) =>
        {
            var accent = SyncshellCommunityView.ParseAccent(entry.AccentColor)
                ?? SpheneUI.Palette.CrystalBlue;
            var cellSize = new Vector2(ImGui.GetContentRegionAvail().X,
                190f * SpheneUI.Scale * SpheneUI.Density.Factor);
            var cta = entry.IsAreaBound ? "Area shell" : "Open";
            if (SyncshellCard.Cover($"fav-{entry.GroupGID}", cellSize,
                    () => DirectoryCover(entry), cta, SpheneUI.Palette.SpheneGold,
                    entry.GroupAlias ?? entry.GroupGID,
                    $"{entry.MemberCount} members", accent))
            {
                OpenPublicCommunity(entry);
            }
        }, maxCols: 4);
    }

    private void EnsureFavoritesLoaded()
    {
        if (_favoriteEntries != null || _favoritesLoading || !_apiController.IsConnected)
        {
            return;
        }
        _favoritesLoading = true;
        _ = Task.Run(async () =>
        {
            try
            {
                _favoriteEntries = await _apiController.GroupGetFavorites().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load followed communities");
                _favoriteEntries = [];
            }
            finally
            {
                _favoritesLoading = false;
            }
        });
    }

    /// <summary>
    /// Public community directory - stays mounted in every state (loading, error,
    /// empty) so a transient failure never makes Discover disappear.
    /// </summary>
    private void DrawDiscoverSection()
    {
        EnsureDirectoryLoaded();

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Text.PageIntro(
            "Clubs, venues and groups that listed themselves publicly · open a card to see their community page.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);

        var previewError = _discover.PreviewError;
        if (previewError != null)
        {
            // A card click that failed to fetch - clicking again is the retry.
            SpheneUI.Text.ColoredWrapped(previewError, SpheneUI.Palette.Warning);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }

        if (_discover.DirectoryLoading && _discover.Entries == null)
        {
            SpheneUI.Loading.Inline(SpheneLoadingTheme.Directory, "Loading public communities");
            return;
        }
        if (_discover.DirectoryError)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                "Couldn't load the directory",
                "The public community listing could not be reached.",
                "Retry",
                () =>
                {
                    // Clearing the flag re-arms the loader on the next frame.
                    _discover.ClearDirectoryError();
                },
                FontAwesomeIcon.SyncAlt, SpheneUI.Palette.CrystalBlue);
            return;
        }
        var entries = _discover.Entries;
        if (entries == null)
        {
            // Never fetched and not fetching - only reachable while offline.
            SpheneUI.Text.Muted("Connect to browse public communities.");
            return;
        }
        if (entries.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Compass,
                "No public communities yet",
                "Syncshells appear here once their owners list them publicly.");
            return;
        }

        var joinedGids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in _pairManager.GroupPairs)
        {
            if (kv.Key.Group != null)
            {
                joinedGids.Add(kv.Key.Group.GID);
            }
        }

        var scale = SpheneUI.Scale;
        var searchW = MathF.Min(190f * scale,
            SpheneUI.Controls.BoundedAvailX() - 150f * scale - SpheneUI.Spacing.X8.Scaled);
        SpheneUI.Controls.InputTextWithHint("##discoversearch", "Search name or tagline",
            ref _discoverSearch, 80, preferredWidth: MathF.Max(100f * scale, searchW));
        string[] sortLabels = ["Newest", "Most members", "A-Z"];
        var sortOffset = ImGui.GetContentRegionAvail().X - 150f * scale;
        if (sortOffset > 0) ImGui.SameLine(sortOffset);
        _ = SpheneUI.Controls.Combo("##discoversort", sortLabels,
            s => s ?? "Newest",
            preferredWidth: 150f * scale,
            onSelected: s => _discoverSort = Array.IndexOf(sortLabels, s),
            initialSelectedItem: sortLabels[Math.Clamp(_discoverSort, 0, sortLabels.Length - 1)]);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        var listed = entries
            .Where(e => !joinedGids.Contains(e.GroupGID) && !e.CallerIsMember)
            .Where(e => string.IsNullOrWhiteSpace(_discoverSearch)
                || (e.GroupAlias ?? e.GroupGID).Contains(_discoverSearch, StringComparison.OrdinalIgnoreCase)
                || (e.Tagline ?? string.Empty).Contains(_discoverSearch, StringComparison.OrdinalIgnoreCase))
            .ToList();
        listed = _discoverSort switch
        {
            1 => listed.OrderByDescending(e => e.MemberCount).ToList(),
            2 => listed.OrderBy(e => e.GroupAlias ?? e.GroupGID, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => listed, // directory already sorts newest-first
        };
        if (listed.Count == 0)
        {
            var searchActive = !string.IsNullOrWhiteSpace(_discoverSearch);
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Compass,
                searchActive ? "No communities match" : "No communities to show",
                searchActive
                    ? "Try a different search - or check back for new public listings."
                    : "Every listed community is already joined.");
            return;
        }

        static string CtaLabel(SyncshellJoinPolicy p) => p switch
        {
            SyncshellJoinPolicy.Public => "Join",
            SyncshellJoinPolicy.ApprovalRequired => "Apply",
            SyncshellJoinPolicy.PasswordProtected => "Password",
            SyncshellJoinPolicy.InviteOnly => "Invite only",
            _ => "Preview",
        };
        static Vector4 CtaTint(SyncshellJoinPolicy p) => p switch
        {
            SyncshellJoinPolicy.Public or SyncshellJoinPolicy.ApprovalRequired
                or SyncshellJoinPolicy.PasswordProtected => SpheneUI.Palette.Success,
            _ => SpheneUI.Colors.TextMuted,
        };

        IDalamudTextureWrap? EntryCover(SyncshellDirectoryEntryDto e) => DirectoryCover(e);

        var featured = listed[0];
        var featuredAccent = SyncshellCommunityView.ParseAccent(featured.AccentColor)
            ?? SpheneUI.Palette.CrystalBlue;
        var featuredSize = new Vector2(ImGui.GetContentRegionAvail().X, 190f * scale * SpheneUI.Density.Factor);
        if (SyncshellCard.Cover($"dir-feat-{featured.GroupGID}", featuredSize,
                () => EntryCover(featured), $"Featured · {CtaLabel(featured.EffectiveJoinPolicy)}",
                SpheneUI.Palette.SpheneGold,
                featured.GroupAlias ?? featured.GroupGID,
                $"{featured.MemberCount} members", featuredAccent))
        {
            OpenPublicCommunity(featured);
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var rest = listed.Skip(1).ToList();
        SpheneUI.Layout.CardGrid(rest, 150f * scale, (entry, _) =>
        {
            var accent = SyncshellCommunityView.ParseAccent(entry.AccentColor) ?? SpheneUI.Palette.CrystalBlue;
            var cellSize = new Vector2(ImGui.GetContentRegionAvail().X, 190f * scale * SpheneUI.Density.Factor);
            if (SyncshellCard.Cover($"dir-{entry.GroupGID}", cellSize,
                    () => EntryCover(entry), CtaLabel(entry.EffectiveJoinPolicy),
                    CtaTint(entry.EffectiveJoinPolicy),
                    entry.GroupAlias ?? entry.GroupGID,
                    $"{entry.MemberCount} members", accent))
            {
                OpenPublicCommunity(entry);
            }
        }, maxCols: 4);
    }

    private void EnsureDirectoryLoaded()
    {
        // Gate + claim + generation capture are one atomic step - the latch stops per-frame requests during an outage.
        // A warm listing revalidates silently once the window passes - new shells and member counts must not pin.
        var held = _discover.Entries;
        var stale = held != null
            && DateTime.UtcNow - _discover.DirectoryFetchedUtc >= DirectoryRevalidation;
        if (!_discover.TryBeginDirectory(held != null && !stale,
                _apiController.IsConnected, out var generation))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var entries = await _apiController.GroupGetCommunityDirectory().ConfigureAwait(false);
                _discover.ApplyDirectoryResult(generation, entries);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load community directory");
                _discover.ApplyDirectoryFailure(generation);
            }
            finally
            {
                // Generation-bound release - a stale request cannot evict a newer claim.
                _discover.EndDirectory(generation);
            }
        });
    }

    /// <summary>Opens the public page behind a directory/favorite card; failures surface an inline retry hint (the card stays mounted).</summary>
    private void OpenPublicCommunity(SyncshellDirectoryEntryDto entry)
    {
        var gid = entry.GroupGID;
        if (!_discover.TryBeginPreview(gid, out var generation))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var community = await _apiController
                    .GroupGetPublicCommunity(new GroupDto(new GroupData(gid)))
                    .ConfigureAwait(false);
                if (community == null)
                {
                    _discover.ApplyPreviewError(generation, PreviewErrorText(entry));
                    return;
                }
                // The open is queued - the request identity is re-validated when the preview actually opens.
                Mediator.Publish(new OpenSyncshellCommunityMessage(community, null, JoinPopup: false,
                    IsStillValid: () => _discover.IsCurrent(generation)));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load public community for {GID}", gid);
                _discover.ApplyPreviewError(generation, PreviewErrorText(entry));
            }
            finally
            {
                _discover.EndPreview(generation);
            }
        });
    }

    private static string PreviewErrorText(SyncshellDirectoryEntryDto entry)
    {
        var name = entry.GroupAlias ?? entry.GroupGID;
        return $"Couldn't open {name} - the community page could not be loaded. Click its card to retry.";
    }

    /// <summary>Full-width actionable row in the segmented-button language - icon zone, title, optional meta + chevron, optional description.</summary>
    private static bool HubRow(string id, FontAwesomeIcon icon, Vector4 accent,
        string title, string? meta, Vector4 metaColor, string? description = null)
    {
        var scale = SpheneUI.Scale;
        var zoneW = 30f * scale;
        var padX = 10f * scale;
        var lineH = ImGui.GetTextLineHeight();
        var headH = zoneW;
        var descH = description != null ? lineH + 4f * scale : 0f;
        var rowH = headH + descH;

        ImGui.PushID(id);
        var clicked = ImGui.InvisibleButton("##hubrow", new Vector2(-1f, rowH));
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.PopID();
        SpheneUI.Lint.CheckBounds(id);

        var drawList = ImGui.GetWindowDrawList();
        var radius = SpheneUI.Metrics.ButtonRadius;
        var pillFill = held ? SpheneUI.ColorUtils.WithAlpha(accent, 0.14f)
            : hovered ? SpheneUI.ColorUtils.WithAlpha(accent, 0.10f)
            : SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.045f);
        drawList.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(pillFill), radius);

        var zoneFill = held ? SpheneUI.ColorUtils.WithAlpha(accent, 0.34f)
            : hovered ? SpheneUI.ColorUtils.WithAlpha(accent, 0.24f)
            : SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.08f);
        var zoneMax = new Vector2(min.X + zoneW, max.Y);
        drawList.AddRectFilled(min, zoneMax, SpheneUI.ColorUtils.ToU32(zoneFill),
            radius, ImDrawFlags.RoundCornersLeft);

        var seamInset = 6f * scale;
        drawList.AddLine(new Vector2(zoneMax.X - 0.5f, min.Y + seamInset),
            new Vector2(zoneMax.X - 0.5f, max.Y - seamInset),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.09f)));

        var glyphCol = SpheneUI.ColorUtils.ToU32(
            hovered ? SpheneUI.ColorUtils.LerpColor(accent, Vector4.One, 0.3f)
            : SpheneUI.ColorUtils.LerpColor(accent, Vector4.One, 0.1f));
        using (SpheneUI.Icons.PushFont())
        {
            var glyph = icon.ToIconString();
            var gSize = ImGui.CalcTextSize(glyph);
            drawList.AddText(new Vector2(min.X + (zoneW - gSize.X) * 0.5f,
                min.Y + (rowH - gSize.Y) * 0.5f), glyphCol, glyph);
        }

        var textX = zoneMax.X + padX;
        var titleY = min.Y + (headH - lineH) * 0.5f;
        drawList.AddText(new Vector2(textX, titleY),
            ImGui.GetColorU32(ImGuiCol.Text), title);

        var chev = FontAwesomeIcon.ChevronRight.ToIconString();
        float chevW;
        using (SpheneUI.Icons.PushFont())
        {
            chevW = ImGui.CalcTextSize(chev).X;
        }
        var chevX = max.X - padX - chevW;
        using (SpheneUI.Icons.PushFont())
        {
            drawList.AddText(new Vector2(chevX, titleY),
                ImGui.GetColorU32(ImGuiCol.TextDisabled), chev);
        }

        if (meta != null)
        {
            var mSize = ImGui.CalcTextSize(meta);
            drawList.AddText(new Vector2(chevX - 6f * scale - mSize.X, titleY),
                SpheneUI.ColorUtils.ToU32(metaColor), meta);
        }

        if (description != null)
        {
            ImGui.PushClipRect(new Vector2(textX, min.Y + headH),
                new Vector2(max.X - padX, max.Y), true);
            drawList.AddText(new Vector2(textX, min.Y + headH + 2f * scale),
                ImGui.GetColorU32(ImGuiCol.TextDisabled), description);
            ImGui.PopClipRect();
        }
        return clicked;
    }

    /// <summary>Half-width entry tile - icon zone, title line, trailing info glyph; explanation lives on the tooltip.</summary>
    private static bool HubTile(string id, FontAwesomeIcon icon, Vector4 accent,
        string title, float width)
    {
        var scale = SpheneUI.Scale;
        var zoneW = 30f * scale;
        var padX = 10f * scale;
        var lineH = ImGui.GetTextLineHeight();
        var rowH = zoneW + 6f * scale;

        ImGui.PushID(id);
        var clicked = ImGui.InvisibleButton("##hubtile", new Vector2(width, rowH));
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.PopID();
        SpheneUI.Lint.CheckBounds(id);

        var drawList = ImGui.GetWindowDrawList();
        var radius = SpheneUI.Metrics.ButtonRadius;
        var pillFill = held ? SpheneUI.ColorUtils.WithAlpha(accent, 0.14f)
            : hovered ? SpheneUI.ColorUtils.WithAlpha(accent, 0.10f)
            : SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.045f);
        drawList.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(pillFill), radius);

        var zoneFill = held ? SpheneUI.ColorUtils.WithAlpha(accent, 0.34f)
            : hovered ? SpheneUI.ColorUtils.WithAlpha(accent, 0.24f)
            : SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.08f);
        var zoneMax = new Vector2(min.X + zoneW, max.Y);
        drawList.AddRectFilled(min, zoneMax, SpheneUI.ColorUtils.ToU32(zoneFill),
            radius, ImDrawFlags.RoundCornersLeft);

        var seamInset = 6f * scale;
        drawList.AddLine(new Vector2(zoneMax.X - 0.5f, min.Y + seamInset),
            new Vector2(zoneMax.X - 0.5f, max.Y - seamInset),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(Vector4.One, 0.09f)));

        var glyphCol = SpheneUI.ColorUtils.ToU32(
            hovered ? SpheneUI.ColorUtils.LerpColor(accent, Vector4.One, 0.3f)
            : SpheneUI.ColorUtils.LerpColor(accent, Vector4.One, 0.1f));
        using (SpheneUI.Icons.PushFont())
        {
            var glyph = icon.ToIconString();
            var gSize = ImGui.CalcTextSize(glyph);
            drawList.AddText(new Vector2(min.X + (zoneW - gSize.X) * 0.5f,
                min.Y + (rowH - gSize.Y) * 0.5f), glyphCol, glyph);
        }

        var textX = zoneMax.X + padX;
        var titleY = min.Y + (rowH - lineH) * 0.5f;

        var infoGlyph = FontAwesomeIcon.InfoCircle.ToIconString();
        float infoW;
        using (SpheneUI.Icons.PushFont())
        {
            infoW = ImGui.CalcTextSize(infoGlyph).X;
        }
        var infoX = max.X - padX - infoW;
        using (SpheneUI.Icons.PushFont())
        {
            drawList.AddText(new Vector2(infoX, titleY),
                ImGui.GetColorU32(ImGuiCol.TextDisabled), infoGlyph);
        }

        ImGui.PushClipRect(new Vector2(textX, min.Y),
            new Vector2(infoX - 4f * scale, max.Y), true);
        drawList.AddText(new Vector2(textX, titleY),
            ImGui.GetColorU32(ImGuiCol.Text), title);
        ImGui.PopClipRect();
        return clicked;
    }

    private bool IsManaged(GroupFullInfoDto group)
        => string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal)
            || group.GroupUserInfo.IsModerator()
            || group.GroupUserInfo.IsStaff();

    /// <summary>Joined shells as avatar rows; cover cards stay reserved for unjoined communities.</summary>
    private void DrawShellRowList(List<(GroupFullInfoDto Group, List<Pair> Members, bool AreaBound)> shells)
    {
        var width = ImGui.GetContentRegionAvail().X;
        foreach (var entry in shells)
        {
            DrawShellRow(entry.Group, entry.Members, width, entry.AreaBound);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }
    }

    private void DrawShellRow(GroupFullInfoDto group, List<Pair> members, float width,
        bool areaBound)
    {
        if (group.Group == null)
        {
            return;
        }
        var isOwner = string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal);
        var isModerator = group.GroupUserInfo.IsModerator();
        var isStaff = group.GroupUserInfo.IsStaff();
        var accent = isOwner ? SpheneUI.Palette.NetworkWarning
            : isModerator || isStaff ? SpheneUI.Palette.EtherealPurple
            : areaBound ? SpheneUI.Palette.CrystalBlue
            : SpheneUI.Palette.NetworkActive;
        var role = isOwner ? "Owner" : isModerator || isStaff ? "Staff" : null;
        // Server-total membership is viewer-invariant. The local presence union is only the old-server fallback.
        var memberCount = group.MemberCount >= 0
            ? group.MemberCount
            : ShellPresence(group, members).Members;
        var onlineCount = ShellPresence(group, members).Online;
        var stat = $"{memberCount} members · {onlineCount} online";
        var tag = role ?? (areaBound ? "Area-bound" : null);

        if (SyncshellCard.Row("shellrow-" + group.Group.GID, width,
                ShellAvatar(group.Group.GID), FontAwesomeIcon.Users, accent,
                group.GroupAliasOrGID, stat, tag, accent))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Syncshells, group.Group.GID, null));
        }
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem($"hub-shellrow-{group.Group.GID}", "clickable");
#endif
    }



    private readonly HousingPageView _housingPageView;
    private readonly MyReportsView _myReportsView;
    private static readonly SyncshellProfileDto EmptyShellProfile = new(string.Empty,
        null, null, null, null, null, null, null, null, null, null, null, null,
        false, false, false, DateTime.UnixEpoch, DateTime.UnixEpoch);
    private readonly ConcurrentDictionary<string, (SyncshellProfileDto Profile, DateTimeOffset FetchedUtc)> _shellMediaCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _shellMediaLoading = new(StringComparer.Ordinal);
    /// <summary>Shell-profile revalidation while a surface reads it - non-member viewers are outside the CommunityChanged push audience.</summary>
    private static readonly TimeSpan ShellMediaRevalidation = TimeSpan.FromSeconds(60);

    /// <summary>Per-shell avatar/banner for list rows - lazily fetched once each.</summary>
    /// <summary>Card media via the slim profile read - one welcome-page query per shell.</summary>
    /// <summary>Directory-card cover texture - hash media via the shared media client, inline base64 for pre-migration shells.</summary>
    private static IDalamudTextureWrap? DirectoryCover(SyncshellDirectoryEntryDto e)
    {
        if (e.BannerMediaHash != null || !string.IsNullOrEmpty(e.BannerImageBase64))
        {
            return SpheneUI.Media.Texture(
                $"hub-dir:banner:{e.GroupGID}:{SyncshellCommunityView.MediaVersion(e.BannerMediaHash, e.BannerImageBase64)}",
                SyncshellCommunityView.ResolveBytes(e.BannerMediaHash, e.BannerImageBase64));
        }
        if (e.AvatarMediaHash != null || !string.IsNullOrEmpty(e.AvatarImageBase64))
        {
            return SpheneUI.Media.Texture(
                $"hub-dir:avatar:{e.GroupGID}:{SyncshellCommunityView.MediaVersion(e.AvatarMediaHash, e.AvatarImageBase64)}",
                SyncshellCommunityView.ResolveBytes(e.AvatarMediaHash, e.AvatarImageBase64));
        }
        return null;
    }

    internal void DevSeedShellMedia(string gid, SyncshellProfileDto profile)
    {
        _shellMediaCache[gid] = (profile, DateTimeOffset.UtcNow);
        _shellMediaLoading.TryRemove(gid, out _);
    }

    private SyncshellProfileDto? ShellMedia(string gid)
    {
        if (_shellMediaCache.TryGetValue(gid, out var media))
        {
            // Serve the held value but revalidate quietly once it aged out - the
            // CommunityChanged push only reaches members+staff of the shell.
            if (DateTimeOffset.UtcNow - media.FetchedUtc >= ShellMediaRevalidation)
            {
                FetchShellMedia(gid);
            }
            return ReferenceEquals(media.Profile, EmptyShellProfile) ? null : media.Profile;
        }
        FetchShellMedia(gid);
        return null;
    }

    private void FetchShellMedia(string gid)
    {
        if (_shellMediaLoading.TryAdd(gid, 0))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var profile = await _apiController
                        .GroupGetCommunityProfile(new GroupDto(new GroupData(gid)))
                        .ConfigureAwait(false);
                    _shellMediaCache[gid] = (profile ?? EmptyShellProfile, DateTimeOffset.UtcNow);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to load shell media for {GID}", gid);
                    _shellMediaCache[gid] = (EmptyShellProfile, DateTimeOffset.UtcNow);
                }
                finally
                {
                    _shellMediaLoading.TryRemove(gid, out _);
                }
            });
        }
    }

    /// <summary>The configured syncshell avatar via the shared ShellMedia cache (hub-shell:avatar key).</summary>
    private IDalamudTextureWrap? ShellAvatar(string gid)
    {
        if (ShellMedia(gid) is { } p
            && (p.AvatarMediaHash != null || !string.IsNullOrEmpty(p.AvatarImageBase64)))
        {
            return SpheneUI.Media.Texture(
                $"hub-shell:avatar:{gid}:{SyncshellCommunityView.MediaVersion(p.AvatarMediaHash, p.AvatarImageBase64)}",
                SyncshellCommunityView.ResolveBytes(p.AvatarMediaHash, p.AvatarImageBase64));
        }
        return null;
    }

    private void DrawAreaBoundSection(HashSet<string> areaJoinedGids,
        HashSet<string> managedAreaGids)
    {
        var joinedArea = new List<KeyValuePair<GroupFullInfoDto, List<Pair>>>();
        foreach (var kv in _pairManager.GroupPairs)
        {
            if (kv.Key.Group != null && areaJoinedGids.Contains(kv.Key.Group.GID)
                && !managedAreaGids.Contains(kv.Key.Group.GID))
            {
                joinedArea.Add(kv);
            }
        }
        var activeHere = _areaBoundService.IsInAreaSyncshellInCurrentLocation();
        var hasHere = _areaBoundService.HasAvailableAreaSyncshells();
        if (joinedArea.Count == 0 && !activeHere && !hasHere)
        {
            return;
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Section);
        SpheneUI.Text.SectionHeader("Area-Bound Syncshells");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Text.PageIntro(
            "Bound to in-game locations · they join automatically when you walk in. "
            + "Each joined one opens its own page, just like a classic syncshell.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);

        if (activeHere)
        {
            StatusLine(FontAwesomeIcon.MapMarkerAlt, SpheneUI.Palette.Success,
                "Active here", "a bound syncshell is live in your current location");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        }
        else if (hasHere)
        {
            if (HubRow("area-here", FontAwesomeIcon.MapMarkerAlt, SpheneUI.Palette.CrystalBlue,
                    "Syncshells bound to this area", null, default,
                    "You're inside a bound location right now · pick one to join on the spot."))
            {
                _areaBoundService.TriggerAreaSyncshellSelection();
            }
            SpheneUI.AttachTooltip("Opens the area syncshell picker for your current location");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        }

        var areaRows = joinedArea
            .OrderBy(k => k.Key.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var areaWidth = ImGui.GetContentRegionAvail().X;
        foreach (var kv in areaRows)
        {
            DrawShellRow(kv.Key, kv.Value, areaWidth, areaBound: true);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }
    }

    private static void StatusLine(FontAwesomeIcon icon, Vector4 color, string status, string meta)
    {
        ImGui.AlignTextToFramePadding();
        SpheneUI.Icons.Icon(icon, color);
        ImGui.SameLine();
        SpheneUI.Text.Colored(status, color);
        ImGui.SameLine();
        SpheneUI.Text.Muted(" ·  " + meta);
    }

    private void EnsureAreaBoundShellsLoaded()
    {
        if (_areaBoundShells != null || _areaBoundLoading || !_apiController.IsConnected)
        {
            return;
        }
        _areaBoundLoading = true;
        _ = Task.Run(async () =>
        {
            try
            {
                _areaBoundShells = await _apiController.GroupGetAreaBoundSyncshells().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load area-bound syncshells");
                _areaBoundShells = [];
            }
            finally
            {
                _areaBoundLoading = false;
            }
        });
    }

    private void DrawSyncshellRail(
        List<(string Label, float CenterY, Vector4 Accent)>? pinnedCategories, float pinnedCenterY)
    {
        var group = GetSelectedGroup();
        if (group?.Group == null)
        {
            return;
        }
        var admin = CanAdminister(group);
        var isAreaBound = group.GroupPairUserInfos.Count == 0;
        var accent = admin ? SpheneUI.Palette.NetworkWarning : SpheneUI.Palette.CrystalBlue;
        EnsureCommunityLoaded(group.Group.GID);

        // The shell's name becomes the pinned band label.
        SpheneUI.Layout.NavRailCategoryLabel(group.GroupAliasOrGID, accent, pinnedCategories, pinnedCenterY);

        void RailItem(string label, FontAwesomeIcon icon, SyncshellDetailTab tab, Vector4 itemAccent)
        {
            if (SpheneUI.Layout.NavRailSegmentItem(label, icon, _syncshellDetailTab == tab, itemAccent))
            {
                SwitchDetailTab(group, tab);
            }
        }

        var accentCommunity = SpheneTheme.Current.AccentBlue;
        var accentMembers = SpheneUI.Palette.NetworkActive;
        var accentTools = SpheneUI.Palette.EtherealPurple;
        var accentArea = new Vector4(0.93f, 0.68f, 0.38f, 1f);

        RailItem("Community", FontAwesomeIcon.IdCard, SyncshellDetailTab.Community, accentCommunity);
        if (!isAreaBound)
        {
            RailItem("Members", FontAwesomeIcon.Users, SyncshellDetailTab.Members, accentMembers);
            if (CommunityStaffPermission(group, SyncshellStaffPermission.ManageEvents)
                || group.GroupPairUserInfos.ContainsKey(_apiController.UID)
                || admin)
            {
                RailItem("Event Planner", FontAwesomeIcon.CalendarAlt,
                    SyncshellDetailTab.EventPlanner, accentCommunity);
            }
        }
        var canRoles = CommunityStaffPermission(group, SyncshellStaffPermission.ManageRoles);
        if (canRoles)
        {
            SpheneUI.Layout.NavRailDivider(accent, accentTools);
            RailItem("Roles & Staff", FontAwesomeIcon.UserTag, SyncshellDetailTab.Staff, accentTools);
        }
        if (admin)
        {
            if (!canRoles)
            {
                SpheneUI.Layout.NavRailDivider(accent, accentTools);
            }
            RailItem("Settings", FontAwesomeIcon.SlidersH, SyncshellDetailTab.Settings, accentTools);
            if (string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal))
            {
                RailItem("Area Binding", FontAwesomeIcon.MapMarkedAlt, SyncshellDetailTab.AreaBinding,
                    accentArea);
            }
        }

        SpheneUI.Layout.NavRailDivider(accent, accent);
        if (CommunityFor(group.Group.GID) is { } popCommunity)
        {
            if (SpheneUI.Layout.NavRailSegmentItem("Preview", FontAwesomeIcon.Eye, false, accent))
            {
                Mediator.Publish(new OpenSyncshellCommunityMessage(popCommunity, group,
                    JoinPopup: false, PreviewAsVisitor: true));
            }
            SpheneUI.AttachTooltip("Preview the Community page as members see it - in a separate window");
        }
        if (admin)
        {
            var manageClicked = SpheneUI.Layout.NavRailSegmentItem("Manage Shell",
                FontAwesomeIcon.ShieldAlt, false, accent);
            SpheneUI.AttachTooltip("Open the management window - the same pages as this rail, minus Community");
            if (manageClicked)
            {
                Mediator.Publish(new OpenSyncshellAdminPanel(group));
            }
        }
    }

    private void DrawSyncshellDetail(GroupFullInfoDto group)
    {
        if (group.Group == null)
        {
            SpheneUI.Text.Muted("Syncshell data unavailable.");
            return;
        }

        var admin = CanAdminister(group);
        var isAreaBound = group.GroupPairUserInfos.Count == 0;

        // Identity strip on every detail page except Community (that one opens with its own header).
        if (_syncshellDetailTab != SyncshellDetailTab.Community)
        {
            DrawShellIdentityHeader(group, isAreaBound);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        }

        switch (_syncshellDetailTab)
        {
            case SyncshellDetailTab.Members when !isAreaBound:
                if (admin)
                {
                    GetOrCreateAdminPanel(group).DrawEmbeddedPage(SyncshellAdminUI.AdminPage.Members);
                }
                else
                {
                    DrawSyncshellMembersTab(group);
                }
                break;
            case SyncshellDetailTab.Staff when CommunityStaffPermission(group, SyncshellStaffPermission.ManageRoles):
                GetOrCreateAdminPanel(group).DrawEmbeddedPage(SyncshellAdminUI.AdminPage.Staff);
                break;
            case SyncshellDetailTab.Settings when admin:
                GetOrCreateAdminPanel(group).DrawEmbeddedPage(SyncshellAdminUI.AdminPage.Settings);
                break;
            case SyncshellDetailTab.AreaBinding when admin:
                GetOrCreateAdminPanel(group).DrawEmbeddedPage(SyncshellAdminUI.AdminPage.AreaBinding);
                break;
            case SyncshellDetailTab.EventPlanner when !isAreaBound
                && (CommunityStaffPermission(group, SyncshellStaffPermission.ManageEvents)
                    || group.GroupPairUserInfos.ContainsKey(_apiController.UID)):
                DrawEventPlannerTab(group);
                break;
            default:
                DrawSyncshellCommunityTab(group, isAreaBound);
                break;
        }
    }

    private void SwitchDetailTab(GroupFullInfoDto group, SyncshellDetailTab tab)
    {
        if (_syncshellDetailTab == tab)
        {
            return;
        }
        NavigateTo(new HubLocation(SpheneHubPage.Syncshells, group.Group.GID, null, (int)tab));
    }

    /// <summary>Compact identity strip for non-community detail pages - avatar, name, meta line.</summary>
    private void DrawShellIdentityHeader(GroupFullInfoDto group, bool isAreaBound)
    {
        EnsureCommunityLoaded(group.Group.GID);
        var profile = CommunityFor(group.Group.GID)?.Profile;
        var accent = SyncshellCommunityView.ParseAccent(profile?.AccentColor) ?? SpheneUI.Palette.CrystalBlue;

        SpheneUI.Layout.SectionCard(() =>
        {
            var avatarSize = 40f * SpheneUI.Scale;
            IDalamudTextureWrap? avatar = null;
            if (profile != null
                && (!string.IsNullOrEmpty(profile.AvatarMediaHash)
                    || !string.IsNullOrEmpty(profile.AvatarImageBase64)))
            {
                // Same resolution path as the community header - hash media first, base64 fallback.
                avatar = SpheneUI.Media.Texture($"hub-shell-avatar:{group.Group.GID}",
                    SyncshellCommunityView.ResolveBytes(profile.AvatarMediaHash,
                        profile.AvatarImageBase64));
            }
            SpheneUI.Media.Avatar(avatar, avatarSize, placeholderIcon: FontAwesomeIcon.Users);
            ImGui.SameLine();

            ImGui.BeginGroup();
            SpheneUI.Text.Big(group.GroupAliasOrGID);
            var isOwner = string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal);
            var role = isOwner ? "Owner"
                : group.GroupUserInfo.IsModerator() || group.GroupUserInfo.IsStaff() ? "Staff member"
                : isAreaBound ? "Area-bound" : "Member";
            var identityMembers = group.MemberCount >= 0
                ? group.MemberCount
                : _pairManager.GroupPairs.TryGetValue(group, out var pairs)
                    ? ShellPresence(group, pairs).Members
                    : group.GroupPairUserInfos.Count;
            var meta = $"hosted by {group.OwnerAliasOrUID} · {identityMembers} members · {role}";
            SpheneUI.Text.Colored(meta, SpheneUI.Colors.TextMuted);
            ImGui.EndGroup();
        }, title: "Syncshell", icon: FontAwesomeIcon.Users,
            accentColor: accent, animatedBackdrop: false, id: "shell-identity-" + group.Group.GID);
    }

    private void DrawSyncshellCommunityTab(GroupFullInfoDto group, bool isAreaBound)
    {
        EnsureCommunityLoaded(group.Group.GID);
        var gid = group.Group.GID;
        var contentMin = ImGui.GetCursorScreenPos();
        var contentMax = contentMin + ImGui.GetContentRegionAvail();
        var mediaAccent = SyncshellCommunityView.ParseAccent(ShellMedia(gid)?.AccentColor)
            ?? SpheneUI.Palette.CrystalBlue;
        var community = CommunityFor(gid);
        if (community == null)
        {
            if (HasNoPage(gid))
            {
                _communityLoadingVisuals.Remove(gid);
                RemoveCommunityMediaPreloader(gid);
                _communityMediaInitiallyPrepared.Remove(gid);
                SpheneUI.Layout.SectionCard(() =>
                {
                    SpheneUI.Text.MutedWrapped(isAreaBound
                        ? "This area-bound syncshell has no community page yet."
                        : "This syncshell has no community page yet.");
                }, "Community", icon: FontAwesomeIcon.Globe, accentColor: SpheneUI.Palette.CrystalBlue);
            }
            else if (!_communityLoadingMap.ContainsKey(gid)
                && _communityFailedAt.ContainsKey(gid))
            {
                _communityLoadingVisuals.Remove(gid);
                RemoveCommunityMediaPreloader(gid);
                _communityMediaInitiallyPrepared.Remove(gid);
                SpheneUI.Text.MutedWrapped("Community page unavailable right now.");
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                if (SpheneUI.Controls.Button("Retry##communityretry"))
                {
                    _communityFailedAt.TryRemove(gid, out _);
                    _ = FetchCommunityAsync(gid);
                }
            }
            else
            {
                var visual = CommunityLoadingVisualFor(gid, contentMin, mediaAccent);
                visual.FadeStartedAt = DateTimeOffset.MinValue;
                var elapsed = (DateTimeOffset.UtcNow - visual.StartedAt).TotalSeconds;
                visual.Status = "Opening the community page";
                visual.Detail = SpheneUI.Loading.FlavorLine(SpheneLoadingTheme.Community, elapsed, gid) + "...";
                SpheneUI.Loading.PanelFill(SpheneLoadingTheme.Community, visual.Status,
                    out var panelMin, out var panelMax,
                    visual.Detail, gid, mediaAccent,
                    centerTexture: CommunityLoadingCenterTexture(gid), centerTextureExpected: true);
                visual.PanelMin = panelMin;
                visual.PanelMax = panelMax;
                visual.ContentOrigin = contentMin;
                visual.Accent = mediaAccent;
            }
            return;
        }

        mediaAccent = SyncshellCommunityView.ParseAccent(community.Profile.AccentColor) ?? mediaAccent;
        var mediaPreloader = CommunityMediaPreloaderFor(gid, community);
        var initialMediaPreparation = !_communityMediaInitiallyPrepared.Contains(gid);
        if (initialMediaPreparation
            && (!mediaPreloader.IsComplete
                || DateTimeOffset.UtcNow < _devCommunityMediaHoldUntil))
        {
            var mediaVisual = CommunityLoadingVisualFor(gid, contentMin, mediaAccent);
            mediaVisual.FadeStartedAt = DateTimeOffset.MinValue;
            var mediaElapsed = (DateTimeOffset.UtcNow - mediaVisual.StartedAt).TotalSeconds;
            var flavor = SpheneUI.Loading.FlavorLine(SpheneLoadingTheme.Community, mediaElapsed, gid) + "...";
            mediaVisual.Status = "Preparing community media";
            mediaVisual.Detail = $"{flavor} · {mediaPreloader.ProgressDetail}";
            SpheneUI.Loading.PanelFill(SpheneLoadingTheme.Community, mediaVisual.Status,
                out var mediaPanelMin, out var mediaPanelMax,
                mediaVisual.Detail, gid, mediaAccent,
                centerTexture: CommunityLoadingCenterTexture(gid, mediaPreloader),
                centerTextureExpected: true);
            mediaVisual.PanelMin = mediaPanelMin;
            mediaVisual.PanelMax = mediaPanelMax;
            mediaVisual.ContentOrigin = contentMin;
            mediaVisual.Accent = mediaAccent;
            return;
        }

        if (initialMediaPreparation)
        {
            _communityMediaInitiallyPrepared.Add(gid);
        }

        var fadeOpacity = 0f;
        CommunityLoadingVisualState? transition = null;
        if (_communityLoadingVisuals.TryGetValue(gid, out var visualState)
            && HasCapturedCommunityLoadingVisual(visualState))
        {
            if (visualState.FadeStartedAt == DateTimeOffset.MinValue)
            {
                visualState.FadeStartedAt = DateTimeOffset.UtcNow;
            }
            fadeOpacity = SpheneAethergateTiming.ConnectionFadeOpacity(
                DateTimeOffset.UtcNow - visualState.FadeStartedAt);
            if (fadeOpacity <= 0f)
            {
                _communityLoadingVisuals.Remove(gid);
            }
            else
            {
                transition = visualState;
            }
        }

        var communityGid = community.Profile.GroupGID;
        if (!string.Equals(_communityEditSessionGid, communityGid, StringComparison.Ordinal))
        {
            _communityEditSession.Reset();
            _communityEditSessionGid = communityGid;
            _communityEditSessionGroup = group.Group;
        }
        _communityEditSession.PruneNoOps(community, group.Group.Alias);
        var effectiveCommunity = _communityEditSession.Effective(community);
        var effectiveGroup = _communityEditSession.Alias is { } stagedAlias
            && !string.Equals(stagedAlias, group.Group.Alias, StringComparison.Ordinal)
                ? group with { Group = group.Group with { Alias = stagedAlias } }
                : group;

        var manageEdit = BuildManageEdit(group, effectiveCommunity);

        _communityOverlay = SyncshellCommunityView.DrawContent(effectiveCommunity, effectiveGroup,
            "hub-community:", manageEdit, page: _communityPage,
            travel: CommunityComposers.BuildTravelHooks(group.Group,
                _lifestreamTravel, _dalamudUtilService, _ipcManager.Lifestream),
            onViewerPopout: (imgs, i) => Mediator.Publish(
                new OpenSyncshellImageViewerMessage(imgs, i, community.Profile.GroupGID)),
            members: new SyncshellCommunityView.CommunityMemberHooks(
                GetProfile: uid => _spheneProfileManager.GetSpheneProfile(new UserData(uid)),
                GetDisplayName: uid => CommunityNameFor(uid, effectiveGroup,
                    effectiveCommunity),
                CanOpenProfile: uid => _pairManager.GetPairByUID(uid) != null,
                OpenProfile: uid =>
                {
                    var pair = _pairManager.GetPairByUID(uid);
                    if (pair != null)
                    {
                        NavigateTo(new HubLocation(SpheneHubPage.Friends, null, pair, SubPage: 0));
                    }
                }),
            onLikeImage: img => ToggleCommunityImageLike(group.Group, img),
            onImageViewed: img => MarkCommunityImageViewed(group.Group, img));

        if (isAreaBound && CanLeave(group))
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
            DrawLeaveCard(group);
        }

        var toastPos = ImGui.GetWindowPos();
        var toastSize = ImGui.GetWindowSize();
        _communityToast.Draw(_communityEditSession.IsDirty,
            "You have unsaved community changes",
            toastPos.X + toastSize.X * 0.5f,
            toastPos.Y + toastSize.Y - 6f * SpheneUI.Scale,
            new UnsavedChangesToast.Button("Reset", FontAwesomeIcon.Undo,
                SpheneUI.Colors.Accent, true,
                "Drop the staged changes.", ResetHubCommunityEdits),
            new UnsavedChangesToast.Button("Apply", FontAwesomeIcon.Check,
                SpheneUI.Palette.LuminousGold, true,
                "Publish the staged community changes.", () => _ = ApplyHubCommunityEditsAsync(),
                Solid: true));

        if (transition != null && fadeOpacity > 0f)
        {
            _communityLoadingRevealOverlay = () =>
                SpheneUI.Layout.DrawWindowOverlay("##community-loading-reveal", contentMin, contentMax, drawList =>
                {
                    SpheneUI.Loading.RevealVeil(drawList, contentMin, contentMax,
                        SpheneLoadingTheme.Community, 0f, fadeOpacity, transition.Accent);
                    var contentOffset = contentMin - transition.ContentOrigin;
                    var elapsed = (DateTimeOffset.UtcNow - transition.StartedAt).TotalSeconds;
                    SpheneUI.Loading.DrawInRect(drawList,
                        transition.PanelMin + contentOffset, transition.PanelMax + contentOffset,
                        SpheneLoadingTheme.Community, elapsed, transition.Status, transition.Detail,
                        transition.Accent, fadeOpacity, drawBackdrop: false,
                        centerTexture: CommunityLoadingCenterTexture(gid, mediaPreloader), centerTextureExpected: true);
                });
        }
    }

    /// <summary>Workbench-only deterministic hold for visual capture; production callers never set it.</summary>
    internal void DevHoldCommunityMediaLoading(TimeSpan duration)
        => _devCommunityMediaHoldUntil = DateTimeOffset.UtcNow + duration;

    private CommunityMediaPreloader CommunityMediaPreloaderFor(string gid, SyncshellCommunityDto community)
    {
        if (_communityMediaPreloaders.TryGetValue(gid, out var existing))
        {
            if (ReferenceEquals(existing.Community, community))
            {
                return existing.Preloader;
            }
            existing.Preloader.Dispose();
            _communityMediaPreloaders.Remove(gid);
        }

        var preloader = new CommunityMediaPreloader(_communityMedia, _logger);
        preloader.Start(community, "hub-community:");
        _communityMediaPreloaders[gid] = (community, preloader);
        return preloader;
    }

    private void RemoveCommunityMediaPreloader(string gid)
    {
        if (_communityMediaPreloaders.Remove(gid, out var removed))
        {
            removed.Preloader.Dispose();
        }
    }

    private void DisposeCommunityMediaPreloaders()
    {
        foreach (var entry in _communityMediaPreloaders.Values)
        {
            entry.Preloader.Dispose();
        }
        _communityMediaPreloaders.Clear();
    }

    private IDalamudTextureWrap? CommunityLoadingCenterTexture(string gid,
        CommunityMediaPreloader? mediaPreloader = null)
    {
        if (mediaPreloader?.AvatarTextureKey is { } key
            && SpheneUI.Media.TryGetCachedTexture(key) is { } preloadedAvatar)
        {
            return preloadedAvatar;
        }
        return ShellAvatar(gid) ?? SpheneBrandIcons.SpheneLogo();
    }

    private CommunityLoadingVisualState CommunityLoadingVisualFor(string gid, Vector2 contentOrigin, Vector4 accent)
    {
        if (_communityLoadingVisuals.TryGetValue(gid, out var visual))
        {
            return visual;
        }
        visual = new CommunityLoadingVisualState
        {
            StartedAt = DateTimeOffset.UtcNow,
            FadeStartedAt = DateTimeOffset.MinValue,
            ContentOrigin = contentOrigin,
            Accent = accent,
        };
        _communityLoadingVisuals[gid] = visual;
        return visual;
    }

    private static bool HasCapturedCommunityLoadingVisual(CommunityLoadingVisualState visual)
        => visual.PanelMax.X - visual.PanelMin.X > 1f
            && visual.PanelMax.Y - visual.PanelMin.Y > 1f
            && !string.IsNullOrWhiteSpace(visual.Status);

    /// <summary>The shared manage contract the community page and Event Planner both build on.</summary>
    private SyncshellCommunityView.SyncshellCommunityEdit? BuildManageEdit(
        GroupFullInfoDto group, SyncshellCommunityDto effectiveCommunity)
    {
        var community = CommunityFor(group.Group.GID) ?? effectiveCommunity;
        SyncshellCommunityView.SyncshellCommunityEdit? manageEdit;
        if (CanAdminister(group) || CommunityStaffCanManage(group))
        {
            var communityOps = CommunityComposers.CreateOps(group.Group,
                () => CommunityFor(group.Group.GID) ?? community, RefreshCommunity,
                () => StaffMembers(group),
                mutate: p => MutateCommunity(group.Group.GID, p));
            communityOps.Patch = patch => _communityEditSession.Stage(patch);
            manageEdit = new SyncshellCommunityView.SyncshellCommunityEdit
            {
                CanManagePage = CommunityStaffPermission(group, SyncshellStaffPermission.ManagePage),
                CanManageNews = CommunityStaffPermission(group, SyncshellStaffPermission.ManageNews),
                CanManageEvents = CommunityStaffPermission(group, SyncshellStaffPermission.ManageEvents),
                CanManageGallery = CommunityStaffPermission(group, SyncshellStaffPermission.ManageGallery),
                CanManageStaff = CommunityStaffPermission(group, SyncshellStaffPermission.ManageRoles),
                CanEditIdentity = CommunityStaffPermission(group, SyncshellStaffPermission.ManagePage),
                CanSubmit = !CommunityStaffPermission(group, SyncshellStaffPermission.ManageNews)
                    || !CommunityStaffPermission(group, SyncshellStaffPermission.ManageGallery),
                Listed = effectiveCommunity.IsListedPublicly,
                Ops = communityOps,
                OnAddPhoto = () => CommunityComposers.PickPhoto(group.Group,
                    community.Gallery?.Count ?? 0, RefreshCommunity,
                    CommunityStaffPermission(group, SyncshellStaffPermission.ManageGallery)),
                OnBannerClicked = () => CommunityComposers.PickProfileImage(community, group.Group,
                    "hub-community:", true, RefreshCommunity,
                    staged => StageHubCommunityImage(staged, true)),
                OnAvatarClicked = () => CommunityComposers.PickProfileImage(community, group.Group,
                    "hub-community:", false, RefreshCommunity,
                    staged => StageHubCommunityImage(staged, false)),
                OnNameCommitted = v => _communityEditSession.StageAlias(v),
                OnTaglineCommitted = v => _communityEditSession.Stage(
                    c => c with { Profile = c.Profile with { Tagline = v } }),
                OnAboutCommitted = text => _communityEditSession.Stage(
                    c => c with { Profile = c.Profile with { Description = text } }),
                OnRulesCommitted = text => _communityEditSession.Stage(
                    c => c with { RulesText = text }),
                OnSaveNews = (composer, draft) =>
                    CommunityComposers.SaveNews(group.Group, composer, draft, RefreshCommunity,
                        CommunityStaffPermission(group, SyncshellStaffPermission.ManageNews)),
                OnSaveEvent = composer => CommunityComposers.SaveEvent(group.Group, composer,
                    RefreshCommunity,
                    CommunityStaffPermission(group, SyncshellStaffPermission.ManageEvents)),
                OnDeleteNews = post => CommunityComposers.DeleteNews(group.Group, post, RefreshCommunity),
                OnDeleteEvent = ev => CommunityComposers.DeleteEvent(group.Group, ev, RefreshCommunity),
            };
            CommunityComposers.WireEventOps(manageEdit, group.Group,
                CommunityStaffPermission(group, SyncshellStaffPermission.ManageEvents),
                RefreshCommunity);
            CommunityComposers.WireCommentOps(manageEdit, group.Group, RefreshCommunity,
                uid => CommunityNameFor(uid, group, CommunityFor(group.Group.GID)),
                ProfileForUid);
            CommunityComposers.WireReportOps(manageEdit, group.Group);
            CommunityComposers.WireTravelOps(manageEdit, group.Group,
                _lifestreamTravel, _dalamudUtilService, _ipcManager.Lifestream,
                RefreshCommunity);
        }
        else if (group.GroupPairUserInfos.ContainsKey(_apiController.UID))
        {
            // Plain member - RSVP/calendar hooks and member content submissions.
            manageEdit = new SyncshellCommunityView.SyncshellCommunityEdit
            {
                CanSubmit = true,
                OnSaveNews = (composer, draft) => CommunityComposers.SaveNews(
                    group.Group, composer, draft, RefreshCommunity, staff: false),
                OnSaveEvent = composer => CommunityComposers.SaveEvent(
                    group.Group, composer, RefreshCommunity, staff: false),
                OnAddPhoto = () => CommunityComposers.PickPhoto(group.Group,
                    community.Gallery?.Count ?? 0, RefreshCommunity, staff: false),
            };
            CommunityComposers.WireEventOps(manageEdit, group.Group, false, RefreshCommunity);
            CommunityComposers.WireCommentOps(manageEdit, group.Group, RefreshCommunity,
                uid => CommunityNameFor(uid, group, CommunityFor(group.Group.GID)),
                ProfileForUid);
            CommunityComposers.WireReportOps(manageEdit, group.Group);
            CommunityComposers.WireTravelOps(manageEdit, group.Group,
                _lifestreamTravel, _dalamudUtilService, _ipcManager.Lifestream,
                RefreshCommunity);
        }
        else
        {
            return null;
        }

        // Planner hooks - edit routing, organizer picker, inert preview window.
        manageEdit.OnEditEvent = (ev, occ) =>
        {
            if (occ != null)
            {
                _communityPage.EventComposer.OpenOccurrence(ev, occ);
            }
            else
            {
                _communityPage.EventComposer.OpenEdit(ev);
            }
            SwitchDetailTab(group, SyncshellDetailTab.EventPlanner);
        };
        var ownUid = _apiController.UID;
        manageEdit.CanEditEvent = ev => manageEdit.CanManageEvents
            || string.Equals(ev.AuthorUid, ownUid, StringComparison.Ordinal)
            || (ev.OrganizerUids?.Contains(ownUid, StringComparer.Ordinal) ?? false);
        manageEdit.MemberOptions = () => _pairManager.GroupPairs
            .TryGetValue(group, out var pairs)
                ? pairs.Select(p => (p.UserData.UID, p.UserData.PreferredName))
                    .ToList()
                : (IReadOnlyList<(string Uid, string Label)>)[];
        manageEdit.MemberLabel = uid =>
            _pairManager.GetPairByUID(uid)?.UserData.PreferredName ?? "Unknown user";
        manageEdit.MentionCandidates = () =>
        {
            var list = new List<UI.Components.MarkdownComposer.MentionCandidate>();
            if (_pairManager.GroupPairs.TryGetValue(group, out var gps))
            {
                foreach (var p in gps)
                {
                    list.Add(new(p.UserData.UID, p.UserData.PreferredName, "Syncshell member"));
                }
            }
            foreach (var p in _pairManager.DirectPairs)
            {
                if (list.All(m => !string.Equals(m.Uid, p.UserData.UID, StringComparison.Ordinal)))
                {
                    list.Add(new(p.UserData.UID, p.UserData.PreferredName, "Friend"));
                }
            }
            return list;
        };
        manageEdit.OnPreviewEvent = composer => Mediator.Publish(
            new OpenEventPreviewMessage(group.Group, community, group, composer));
        manageEdit.OnViewEvent = ev =>
        {
            SwitchDetailTab(group, SyncshellDetailTab.Community);
            _communityPage.EventId = ev.Id;
        };
        return manageEdit;
    }

    /// <summary>The Event Planner workspace page - shares the manage contract and travel hooks.</summary>
    private void DrawEventPlannerTab(GroupFullInfoDto group)
    {
        EnsureCommunityLoaded(group.Group.GID);
        var community = CommunityFor(group.Group.GID);
        if (community == null)
        {
            SpheneUI.Loading.Inline(SpheneLoadingTheme.Events, "Loading events");
            return;
        }
        var manageEdit = BuildManageEdit(group, community);
        if (manageEdit == null)
        {
            SpheneUI.Text.MutedWrapped(
                "You don't have event permissions in this Syncshell.");
            return;
        }
        if (_pendingEditEventId is { } editEventId)
        {
            var target = community.Events?.FirstOrDefault(e => e.Id == editEventId);
            if (target != null && manageEdit.CanEditEvent?.Invoke(target) == true)
            {
                if (_pendingEditOccurrence is { } occ)
                {
                    _communityPage.EventComposer.OpenOccurrence(target, occ);
                }
                else
                {
                    _communityPage.EventComposer.OpenEdit(target);
                }
            }
            _pendingEditEventId = null;
            _pendingEditOccurrence = null;
        }
        var accent = SyncshellCommunityView.ParseAccent(community.Profile.AccentColor)
            ?? SpheneUI.Palette.CrystalBlue;
        Syncshell.EventPlannerView.Draw(_communityPage, manageEdit,
            CommunityComposers.BuildTravelHooks(group.Group,
                _lifestreamTravel, _dalamudUtilService, _ipcManager.Lifestream),
            community.Events ?? [], accent);
    }

    /// <summary>Stages a picked banner/avatar and drops the cached textures for the preview.</summary>
    private void StageHubCommunityImage(SyncshellCommunityDto staged, bool banner)
        => _communityEditSession.StageImage(staged, banner);

    private void ResetHubCommunityEdits() => _communityEditSession.Reset();

    /// <summary>Commits the staged aggregate + alias; a failed save keeps the draft.</summary>
    private async Task ApplyHubCommunityEditsAsync()
    {
        var group = _communityEditSessionGroup;
        var community = CommunityCache;
        if (group == null || community == null)
        {
            _communityEditSession.Reset();
            return;
        }
        var gid = community.Profile.GroupGID;
        try
        {
            var toSave = _communityEditSession.Effective(community);
            var ok = await _apiController.GroupSetCommunity(
                CommunityComposers.ToUpdateDto(toSave, group)).ConfigureAwait(false);
            if (!ok)
            {
                return;
            }
            var stagedAlias = _communityEditSession.Alias;
            if (!string.IsNullOrWhiteSpace(stagedAlias)
                && !string.Equals(stagedAlias, group.Alias, StringComparison.Ordinal))
            {
                await _apiController.GroupSetAlias(
                    new GroupAliasDto(group, stagedAlias)).ConfigureAwait(false);
            }
            _communityEditSession.Reset();
            await RefreshCommunity().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply syncshell community edits for {GID}", gid);
        }
    }

    /// <summary>Toggles a gallery like and patches the cached community gallery.</summary>
    private async Task<SyncshellGalleryImageDto?> ToggleCommunityImageLike(
        GroupData groupData, SyncshellGalleryImageDto img)
    {
        if (CommunityCache == null || img.Id <= 0)
        {
            return null;
        }
        try
        {
            var result = await _apiController.GroupToggleCommunityGalleryImageLike(
                new SyncshellGalleryImageLikeDto(groupData, img.Id, false, 0))
                .ConfigureAwait(false);
            if (result == null)
            {
                return null;
            }
            var gallery = CommunityCache?.Gallery;
            if (gallery == null)
            {
                return null;
            }
            for (var i = 0; i < gallery.Count; i++)
            {
                if (gallery[i].Id == result.ImageId)
                {
                    gallery[i] = gallery[i] with { LikedByMe = result.Liked, LikeCount = result.Count };
                    return gallery[i];
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to toggle gallery image like");
        }
        return null;
    }

    private void DrawLeaveCard(GroupFullInfoDto group)
    {
        SpheneUI.Layout.SectionCard(() =>
        {
            if (SpheneUI.Controls.Button("Leave Syncshell", danger: true))
            {
                _ = _apiController.GroupLeaveFully(new GroupDto(group.Group));
                NavigateTo(new HubLocation(SpheneHubPage.Syncshells, null, null));
            }
        }, title: "Danger Zone", icon: FontAwesomeIcon.ExclamationTriangle,
            accentColor: SpheneUI.Colors.Danger);
    }

    private void DrawSyncshellMembersTab(GroupFullInfoDto group)
    {
        if (group.Group == null)
        {
            return;
        }
        _pairManager.GroupPairs.TryGetValue(group, out var members);
        var onlineUids = new HashSet<string>(StringComparer.Ordinal);
        if (members != null)
        {
            foreach (var pair in members)
            {
                if (pair.IsOnline && pair.UserData?.UID != null)
                {
                    onlineUids.Add(pair.UserData.UID);
                }
            }
        }

        var selfUid = _apiController.UID;
        var staff = group.GroupPairUserInfos
            .Where(kv => string.Equals(kv.Key, group.OwnerUID, StringComparison.Ordinal) || kv.Value.IsModerator())
            .OrderByDescending(kv => string.Equals(kv.Key, group.OwnerUID, StringComparison.Ordinal))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var regulars = group.GroupPairUserInfos
            .Where(kv => !string.Equals(kv.Key, group.OwnerUID, StringComparison.Ordinal) && !kv.Value.IsModerator())
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var total = staff.Count + regulars.Count;

        var accent = SpheneUI.Palette.CrystalBlue;
        SyncshellCommunityView.Widget("shell-members", "Members", FontAwesomeIcon.Users,
            total, accent, () =>
        {
            SyncshellRoster.PresenceGauge(onlineUids.Count, total, accent);
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            ImGui.AlignTextToFramePadding();
            SpheneUI.Text.Plain($"{onlineUids.Count} of {total} souls present");

            if (total == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Users, "No member info",
                    "Member details are not available for this shell.");
                return;
            }

            var communityHere = CommunityFor(group.Group.GID);
            foreach (var kv in staff.Concat(regulars))
            {
                var isOwner = string.Equals(kv.Key, group.OwnerUID, StringComparison.Ordinal);
                var memberPair = _pairManager.GetPairByUID(kv.Key);
                var label = isOwner ? group.OwnerAliasOrUID
                    : memberPair?.UserData.PreferredName ?? kv.Key;
                var sub = string.Equals(kv.Key, selfUid, StringComparison.Ordinal) ? "you" : null;
                var mProfile = memberPair != null
                    ? _spheneProfileManager.GetSpheneProfile(memberPair.UserData)
                    : null;
                var mAvatar = mProfile != null && mProfile.ImageData.Value.Length > 0
                    ? SpheneUI.Media.Texture($"roster:{group.Group.GID}:{kv.Key}", mProfile.ImageData.Value)
                    : null;
                var memberRoles = SyncshellCommunityView.MemberRoles(communityHere, kv.Key);
                var staffRole = memberRoles.Count > 0 ? memberRoles[0] : null;
                var isMod = kv.Value.IsModerator();
                var roleColor = isOwner ? SpheneUI.Palette.SpheneGold
                    : staffRole != null ? SyncshellRoster.StaffRoleColor(staffRole.ColorArgb, SpheneUI.Palette.EtherealPurple)
                    : isMod ? SpheneUI.Palette.EtherealPurple
                    : SpheneUI.Colors.TextMuted;
                SyncshellRoster.RoleBadge? staffBadge = isOwner
                    ? new(StaffRoleIcons.Owner, SpheneUI.Palette.SpheneGold, "Owner")
                    : isMod || memberRoles.Count > 0
                        ? new(StaffRoleIcons.StaffFallback, SpheneUI.Palette.EtherealPurple, "Staff member")
                        : null;
                var badges = new List<SyncshellRoster.RoleBadge>(memberRoles.Count + 1);
                foreach (var r in memberRoles)
                {
                    badges.Add(new(StaffRoleIcons.Parse(r.Icon),
                        SyncshellRoster.StaffRoleColor(r.ColorArgb, SpheneUI.Palette.EtherealPurple), r.Name));
                }
                if (!isOwner && kv.Value.IsPinned())
                {
                    badges.Add(new(FontAwesomeIcon.Thumbtack, SpheneUI.Colors.TextMuted, "Pinned"));
                }
                SyncshellRoster.MemberRow("hub-m-" + kv.Key, onlineUids.Contains(kv.Key), label, sub,
                    null, roleColor, null, null,
                    mAvatar, mProfile?.ProfileTheme.Value, mProfile?.IsNSFW ?? false,
                    null, badges, staffBadge: staffBadge);
            }
        });

        if (CanLeave(group))
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
            DrawLeaveCard(group);
        }
    }

    private bool CanLeave(GroupFullInfoDto group)
        => !string.Equals(group.OwnerUID, _apiController.UID, StringComparison.Ordinal);

    private Task RefreshCommunity()
        => _communityCacheGid is { } gid ? FetchCommunityAsync(gid, refresh: true) : Task.CompletedTask;

    private async Task FetchCommunityAsync(string gid, bool refresh = false)
    {
        var request = new object();
        lock (_communityGate)
        {
            if (refresh)
            {
                if (!_communityRefreshScheduled.TryAdd(gid, 0)) return;
                _communityLoadingMap[gid] = request;
            }
            else if (!_communityLoadingMap.TryAdd(gid, request)) return;
            _communityFailedAt.TryRemove(gid, out _);
        }
        bool IsCurrent() => _communityLoadingMap.TryGetValue(gid, out var current) && current == request;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (refresh)
            {
                await Task.Delay(CommunityRefreshDebounce).ConfigureAwait(false);
                lock (_communityGate)
                {
                    if (!IsCurrent()) return;
                    _communityRefreshScheduled.TryRemove(gid, out _);
                }
            }
            using var cts = new CancellationTokenSource(CommunityFetchTimeout);
            var fresh = await _apiController
                .GroupGetCommunity(new GroupDto(new GroupData(gid)), cts.Token)
                .ConfigureAwait(false);
            lock (_communityGate)
            {
                if (!IsCurrent()) return;
                if (fresh != null)
                {
                    PutCommunity(gid, fresh);
                    _logger.LogDebug("Community {GID} loaded · {ms}ms · gallery={G} events={E} albums={A}",
                        gid, sw.ElapsedMilliseconds, fresh.Gallery?.Count ?? 0,
                        fresh.Events?.Count ?? 0, fresh.Albums?.Count ?? 0);
                }
                else
                {
                    _communityMap.TryRemove(gid, out _);
                    _communityNoPage[gid] = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_communityGate)
            {
                if (!IsCurrent()) return;
                _communityFailedAt[gid] = DateTimeOffset.UtcNow;
            }
            _logger.LogDebug(ex, "Failed to load syncshell community for {GID} · {ms}ms",
                gid, sw.ElapsedMilliseconds);
        }
        finally
        {
            lock (_communityGate)
            {
                if (IsCurrent()) _communityLoadingMap.TryRemove(gid, out _);
            }
        }
    }

    /// <summary>True while a "no community page" verdict is still fresh - expires so a shell gaining a page re-probes.</summary>
    private bool HasNoPage(string gid)
        => _communityNoPage.TryGetValue(gid, out var stamped)
            && DateTimeOffset.UtcNow - stamped < CommunityNoPageRevalidation;

    private void EnsureCommunityLoaded(string gid)
    {
        _communityCacheGid = gid;
        if (_communityMap.TryGetValue(gid, out var entry))
        {
            entry.LastUsedTicks = Environment.TickCount64;
            // CommunityChanged pushes keep members fresh; a missed push (non-member viewers
            // are outside the push audience) must not pin stale content while the page is open.
            if (DateTimeOffset.UtcNow - entry.FetchedUtc >= CommunityRevalidation
                && (!_communityFailedAt.TryGetValue(gid, out var lastFailed)
                    || DateTimeOffset.UtcNow - lastFailed >= CommunityFailureBackoff))
            {
                _ = FetchCommunityAsync(gid, refresh: true);
            }
            return;
        }
        if (HasNoPage(gid) || _communityLoadingMap.ContainsKey(gid))
        {
            return;
        }
        if (_communityFailedAt.TryGetValue(gid, out var failedAt)
            && DateTimeOffset.UtcNow - failedAt < CommunityFailureBackoff)
        {
            return;
        }
        _ = FetchCommunityAsync(gid);
    }

    /// <summary>Author-name deep-link - self to own profile, pairs to friend page, others to the public surface.</summary>
    private void NavigateToAuthor(string uid)
    {
        if (string.IsNullOrEmpty(uid)) return;
        if (string.Equals(uid, _apiController.UID, StringComparison.Ordinal))
        {
            NavigateTo(new HubLocation(SpheneHubPage.Profile, null, null, SubPage: 0));
            return;
        }
        if (FindPairByUid(uid) is { } authorPair)
        {
            NavigateTo(new HubLocation(SpheneHubPage.Friends, null, authorPair, SubPage: 0));
            return;
        }
        NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
            PublicUid: uid));
    }

    /// <summary>Decodes one public-profile image field; the caller caches per (uid, payload-hash).</summary>
    private static byte[] PublicMedia(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return [];
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return []; }
    }

    /// <summary>Stable content key for a base64 payload via an ordinal hash suffix.</summary>
    private static int ContentKey(string? base64)
        => base64 == null ? 0 : StringComparer.Ordinal.GetHashCode(base64);

    private const string NsfwEnablePopupId = "hub-nsfw-enable";

    /// <summary>Shown in place of gated profile content - explains the gate and offers the opt-in dialog.</summary>
    private void DrawNsfwGatePanel(Vector4 accent)
    {
        SpheneUI.Layout.EmptyState(FontAwesomeIcon.EyeSlash, "NSFW profile",
            "This profile is marked as NSFW - pictures, gallery and posts stay hidden.",
            "Enable NSFW profiles", () => ImGui.OpenPopup(NsfwEnablePopupId),
            FontAwesomeIcon.Eye, accent);
        DrawNsfwEnablePopup();
    }

    /// <summary>One-click opt-in for NSFW profiles - flips the same setting the Appearance page exposes.</summary>
    private void DrawNsfwEnablePopup()
    {
        if (!SpheneUI.Popups.BeginStyled(NsfwEnablePopupId))
        {
            return;
        }
        try
        {
            SpheneUI.Text.MutedWrapped("Show profiles marked as NSFW - including their pictures, gallery and posts.");
            SpheneUI.Text.MutedWrapped("You can turn this back off under Settings -> Appearance -> Profile Settings.");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            if (SpheneUI.Controls.Button("Enable NSFW profiles"))
            {
                SetProfilesAllowNsfw(true);
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Controls.Button("Cancel"))
            {
                ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            SpheneUI.Popups.EndStyled();
        }
    }

    /// <summary>Flips ProfilesAllowNsfw exactly like the Appearance toggle - profile data clears first so every surface redraws consistently.</summary>
    private void SetProfilesAllowNsfw(bool allow)
    {
        if (_configService.Current.ProfilesAllowNsfw == allow) return;
        Mediator.Publish(new ClearProfileDataMessage());
        _configService.Current.ProfilesAllowNsfw = allow;
        _configService.Save();
    }

    /// <summary>Fixed chrome of the public profile page - hero language plus the follow action.</summary>
    private void DrawPublicProfileChrome(Vector4 accent,
        SpheneUI.Profile.HeroHost heroHost)
    {
        var theme = SpheneTheme.Current;
        var (resolved, rawDto) = _publicUid != null
            ? _publicProfiles.EnsureProfile(_publicUid)
            : (true, null);
        if (!resolved)
        {
            SpheneUI.Profile.HeroSkeleton(accent, host: heroHost);
            return;
        }
        var dto = _publicProfiles.RedactIfNsfw(rawDto);
        var name = dto?.User.PreferredName ?? "Profile unavailable";
        // The transient profile data only feeds the hero's field reads and never enters the pair caches.
        var profile = new SpheneProfileData(false, dto?.IsNsfw ?? false,
            dto?.ProfilePictureBase64 ?? string.Empty, string.Empty,
            dto?.Description ?? string.Empty,
            dto?.StatusMessage ?? string.Empty,
            dto?.Tags ?? string.Empty, dto?.BannerImageBase64 ?? string.Empty);
        // Content-keyed caches - a changed payload re-decodes and re-keys the texture.
        var picB64 = dto?.ProfilePictureBase64;
        if (!string.Equals(picB64, _publicAvatarB64, StringComparison.Ordinal))
        {
            _publicAvatarB64 = picB64;
            _publicAvatarBytes = PublicMedia(picB64);
        }
        var bannerB64 = dto?.BannerImageBase64;
        if (!string.Equals(bannerB64, _publicBannerB64, StringComparison.Ordinal))
        {
            _publicBannerB64 = bannerB64;
            _publicBannerBytes = PublicMedia(bannerB64);
        }
        var avatar = _publicAvatarBytes.Length == 0 || _publicUid == null ? null
            : SpheneUI.Media.Texture(
                $"public-avatar:{_publicUid}:{ContentKey(_publicAvatarB64)}",
                () => _publicAvatarBytes);
        var banner = _publicBannerBytes.Length == 0 || _publicUid == null ? null
            : SpheneUI.Media.Texture(
                $"public-banner:{_publicUid}:{ContentKey(_publicBannerB64)}",
                () => _publicBannerBytes);
        var isSelf = dto != null && string.Equals(dto.User.UID, _apiController.UID,
            StringComparison.Ordinal);
        var actions = dto != null
            ? new List<SpheneUI.Profile.HeroAction>
            {
                new(dto.Following ? FontAwesomeIcon.UserCheck : FontAwesomeIcon.UserPlus,
                    dto.Following ? "Following" : "Follow",
                    dto.Following
                        ? "You follow this profile - click to unfollow"
                        : "Follow this profile's public Chronicles - no pair needed",
                    () => TogglePublicFollow(dto),
                    Tint: dto.Following ? SpheneUI.Palette.Success : null),
            }
            : null;
        if (dto != null && !isSelf)
        {
            // Stranger DM entry - the chat lives on this page's Chat tab.
            actions!.Add(new(FontAwesomeIcon.Comment, "Message",
                $"Send {dto.User.AliasOrUID} a direct message - no pair needed",
                () => NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
                    (int)PublicProfileSubPage.Chat, PublicUid: dto.User.UID))));

            var pairUid = dto.User.UID;
            var inboundRequest = _pairManager
                .GetInboundIndividualPairRequestsSnapshot()
                .Any(p => string.Equals(p.UserData.UID, pairUid, StringComparison.Ordinal));
            var outboundRequest = _pairManager
                .GetOutboundIndividualPairRequestsSnapshot()
                .Any(p => string.Equals(p.UserData.UID, pairUid, StringComparison.Ordinal));
            if (inboundRequest)
            {
                actions.Add(new(FontAwesomeIcon.Handshake, "Pair request pending",
                    $"{dto.User.AliasOrUID} sent you a pair request - open Pair Requests to answer",
                    () => Mediator.Publish(new OpenPairRequestsUiMessage()),
                    Tint: SpheneUI.Palette.SpheneGold));
            }
            else if (FindPairByUid(pairUid) == null)
            {
                actions.Add(new(FontAwesomeIcon.Handshake,
                    outboundRequest ? "Pair request sent" : "Send pair request",
                    outboundRequest
                        ? "Your pair request is waiting for a response"
                        : $"Send {dto.User.AliasOrUID} a pair request - paired users can always message each other",
                    () => _ = _apiController.UserAddPair(new(new(pairUid))),
                    Tint: outboundRequest ? SpheneUI.Palette.SpheneGold : null,
                    Enabled: !outboundRequest));
            }
        }
        if (dto != null && !isSelf)
        {
            var profileBlocked = IsBlocked(dto.User.UID);
            actions!.Add(new(profileBlocked ? FontAwesomeIcon.Undo : FontAwesomeIcon.Ban,
                profileBlocked ? "Unblock" : "Block",
                profileBlocked
                    ? $"Unblock {dto.User.AliasOrUID} - they can message you again"
                    : $"Block {dto.User.AliasOrUID} - they can no longer message you",
                () => ToggleBlock(dto.User.UID),
                Tint: profileBlocked ? SpheneUI.Palette.Warning
                    : SpheneUI.Palette.NetworkDisconnected));
        }
        if (dto != null)
        {
            actions!.Add(new(FontAwesomeIcon.Flag, "Report",
                "Report this profile to the admin team",
                () => OpenContentReport(new ReportCreateDto(
                    ReportTargetKind.Profile, 0, ReportReason.Spam,
                    TargetUid: dto.User.UID,
                    ContentSnapshotJson: ReportSnapshot.Profile(dto.User.UID,
                        dto.User.Alias, profile.Description)))));
        }
        SpheneUI.Profile.Hero(name, string.Empty, profile, avatar, banner,
            profile.ProfileTheme.Value, accent, theme.AccentBlue,
            isNsfw: dto?.IsNsfw ?? false,
            drawStats: dto?.FollowerCount is { } pubFollowers
                ? _ => DrawFollowStats(pubFollowers, dto.FollowingCount ?? 0)
                : null,
            actions: actions, host: heroHost);

        // Profile/Chat split - the tab strip mirrors the friend view's pattern.
        // Chat stays reachable on NSFW-gated profiles: contact is not content.
        if (dto != null && !isSelf)
        {
            _publicTabItems.Clear();
            _publicTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.IdCard, "Profile"));
            _publicTabItems.Add(new SpheneUI.Controls.TabItem(FontAwesomeIcon.Comment, "Chat"));
            _publicProfileTab = Math.Clamp(_publicProfileTab, 0,
                _publicTabItems.Count - 1);
            var clickedTab = SpheneUI.Controls.TabBar("##public-tabs",
                _publicTabItems, _publicProfileTab, accent);
            if (clickedTab >= 0 && clickedTab != _publicProfileTab)
            {
                _publicProfileTab = clickedTab;
            }
        }
        else
        {
            _publicProfileTab = 0;
        }
    }

    /// <summary>Optimistic follow/unfollow with a busy guard and rollback.</summary>
    private void TogglePublicFollow(PublicProfileDto dto)
    {
        var uid = dto.User.UID;
        if (_publicFollowBusy != null) return;
        _publicFollowBusy = uid;
        var wantFollow = !dto.Following;
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await _publicProfiles.SetFollowAsync(uid, wantFollow)
                    .ConfigureAwait(false);
                if (!ok)
                {
                    Mediator.Publish(new NotificationMessage(
                        wantFollow ? "Couldn't follow" : "Couldn't unfollow",
                        wantFollow
                            ? "This profile isn't open to new follows right now."
                            : "The unfollow didn't reach the server - try again.",
                        SpheneConfiguration.Models.NotificationType.Warning,
                        TimeSpan.FromSeconds(5)));
                }
            }
            finally { _publicFollowBusy = null; }
        });
    }

    /// <summary>Scrollable body of the public profile page - chronicle rows or the open reader.</summary>
    private void DrawPublicProfilePage(Vector4 accent)
    {
        if (_publicUid == null)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Question,
                "No profile selected",
                "Open a shared profile from People search or an author name.");
            return;
        }
        var uid = _publicUid;
        var (resolved, rawDto) = _publicProfiles.EnsureProfile(uid);
        if (!resolved)
        {
            SpheneUI.Layout.Surface(() =>
            {
                SpheneUI.Fx.SkeletonLine();
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SpheneUI.Fx.SkeletonLine(0.6f);
            }, id: "public-profile-loading");
            return;
        }
        var dto = _publicProfiles.RedactIfNsfw(rawDto);
        if (dto == null)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.UserLock,
                "Profile not public",
                "This profile isn't shared in the Community Hub - it may be private, removed, or not supported by this server.",
                "Back", NavigateBack, FontAwesomeIcon.ArrowLeft, accent);
            return;
        }
        // The Chat tab bypasses the NSFW gate - it carries text only, and a
        // message from an NSFW-profile owner must stay answerable.
        if (_publicProfileTab == (int)PublicProfileSubPage.Chat)
        {
            DrawFriendChat(dto.User, accent);
            return;
        }
        if (_publicProfiles.IsNsfwGated(dto))
        {
            DrawNsfwGatePanel(accent);
            return;
        }
        var displayName = dto.User.PreferredName;
        var avatarWrap = _publicAvatarBytes.Length == 0 ? null
            : SpheneUI.Media.Texture(
                $"public-avatar:{uid}:{ContentKey(_publicAvatarB64)}",
                () => _publicAvatarBytes);
        var chronicles = dto.Chronicles;
        var openPost = _openChronicle is { OwnerUid: var openOwner, Id: var openId }
            && string.Equals(openOwner, uid, StringComparison.Ordinal)
            ? chronicles.FirstOrDefault(b => b.Id == openId) : null;
        if (openPost == null && !string.IsNullOrWhiteSpace(dto.Description))
        {
            var bioProfile = new SpheneProfileData(false, dto.IsNsfw,
                string.Empty, string.Empty, dto.Description, string.Empty,
                string.Empty, string.Empty);
            DrawProfileAboutMe(bioProfile, accent, canEdit: false);
        }
        SpheneUI.Layout.SectionCard(() =>
        {
            if (openPost != null)
            {
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, "Back"))
                {
                    _openChronicle = null;
                }
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                var post = openPost;
                var ops = CommunityComposers.BuildBlogCommentOps(uid, post.Id,
                    () =>
                    {
                        _publicProfiles.InvalidateProfile(uid);
                        return Task.CompletedTask;
                    },
                    authorUid => CommunityNameFor(authorUid, null, null), ProfileForUid);
                MarkChronicleViewed(uid, post.Id);
                Sphene.UI.Chronicles.ChronicleReaderView.Draw(post, uid,
                    displayName, avatarWrap, accent, _blogComments, ops,
                    onAuthorClick: NavigateToAuthor, actions: () =>
                    {
                        if (SpheneUI.Icons.Button(FontAwesomeIcon.Flag))
                        {
                            OpenContentReport(new ReportCreateDto(
                                ReportTargetKind.Blog, post.Id, ReportReason.Spam,
                                OwnerUid: uid,
                                ContentSnapshotJson: ReportSnapshot.Post(
                                    ReportTargetKind.Blog, post.Id, uid,
                                    post.Title, post.Body)));
                        }
                        SpheneUI.AttachTooltip("Report this Chronicle");
                    });
                return;
            }
            if (_openChronicle is { OwnerUid: var staleOwner }
                && string.Equals(staleOwner, uid, StringComparison.Ordinal))
            {
                _openChronicle = null;
                _chronicleNotice = ChronicleMissingNotice;
            }
            if (_chronicleNotice != null)
            {
                SpheneUI.Text.ColoredWrapped(_chronicleNotice, SpheneUI.Palette.Warning);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            }
            if (chronicles.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.BookOpen,
                    "No public Chronicles",
                    "Nothing published publicly yet - public Chronicles will land here.");
                return;
            }
            for (var i = 0; i < chronicles.Count; i++)
            {
                if (i > 0)
                {
                    SpheneUI.Layout.ItemSeparator();
                }
                var captured = chronicles[i];
                var item = new SyncshellCommunityFeedItemDto(
                    string.Empty, null, null, SyncshellFeedItemKind.Blog,
                    captured.Id,
                    string.IsNullOrWhiteSpace(captured.Title)
                        ? "Untitled Chronicle" : captured.Title,
                    null, captured.UpdatedAt,
                    ActorUid: uid, ActorDisplayName: displayName,
                    ThumbnailMediaHash: captured.CoverMediaHash,
                            CommentCount: captured.CommentCount, ViewCount: captured.ViewCount);
                if (FeedItemRow.Draw($"public-chron-{uid}-{captured.Id}", item,
                        "pub:", accent, ChronicleRowMeta(captured),
                        onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                        onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                {
                    NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
                        PublicUid: uid, ChroniclePostId: captured.Id));
                }
            }
        }, title: "Chronicles", icon: FontAwesomeIcon.FeatherAlt,
            accentColor: accent, count: chronicles.Count);

        // Gallery and links only ship when the owner opened them to Everyone (server-masked).
        if (openPost == null && dto.Gallery is { Count: > 0 } gallery)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SyncshellCommunityView.Widget("public-photos", "Photos",
                FontAwesomeIcon.Images, gallery.Count, accent, () =>
                {
                    var top = gallery.OrderByDescending(g => g.CreatedAt)
                        .Take(6).ToList();
                    ToViewerImages(top, _overviewGridScratch, $"pub:{uid}");
                    SyncshellCommunityView.DrawGalleryGrid(_overviewGridScratch,
                        "hubpub:", $"pub:{uid}", onClick: i =>
                        {
                            var img = top[i];
                            ToViewerImages(gallery, _overviewViewerScratch,
                                $"pub:{uid}");
                            var idx = gallery.FindIndex(g => g.Id == img.Id);
                            OpenProfileViewer(_overviewViewerScratch,
                                Math.Max(0, idx), $"pub:{uid}");
                        });
                });
        }
        if (openPost == null && dto.Links is { Count: > 0 } links)
        {
            var valid = links.Where(l => !string.IsNullOrWhiteSpace(l.Url)).ToList();
            if (valid.Count > 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SyncshellCommunityView.Widget("public-links", "Links",
                    FontAwesomeIcon.Link, valid.Count, accent, () =>
                    {
                        SpheneUI.Layout.CardGrid(valid, 170f * SpheneUI.Scale,
                            (link, i) => SyncshellCommunityView.DrawLinkCard(
                                link.Label, link.Url, link.Icon, accent, i));
                    });
            }
        }
    }

    /// <summary>Community > Following - public chronicles from followed profiles only.</summary>
    private void DrawFollowingFeed(Vector4 accent)
    {
        if (!_publicProfiles.Enabled)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Rss,
                "Following isn't available",
                "This server doesn't support public profiles yet - update the server to follow people.");
            return;
        }
        _publicProfiles.EnsureFollowingRequested();
        var items = _publicProfiles.FollowingItems;
        SpheneUI.Layout.SectionCard(() =>
        {
            if (_publicProfiles.FollowingLoading && items.Count == 0)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
            }
            else if (items.Count == 0 && _publicProfiles.FollowingRefreshFailed)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                    "Couldn't load the feed",
                    "The Following feed could not be reached - try again now.",
                    "Retry", () => _ = _publicProfiles.RefreshFollowing(),
                    FontAwesomeIcon.SyncAlt, accent);
            }
            else if (items.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Rss,
                    "Not following anyone yet",
                    "Public Chronicles from profiles you follow land here - find people in the People tab.",
                    "Find people",
                    () => NavigateTo(new HubLocation(SpheneHubPage.Community, null, null, 7)),
                    FontAwesomeIcon.Users, accent);
            }
            else
            {
                for (var i = 0; i < items.Count; i++)
                {
                    // NSFW-author rows redact at read time - a settings flip applies the same frame.
                    var item = _publicProfiles.RedactIfNsfw(items[i]);
                    if (i > 0)
                    {
                        SpheneUI.Layout.ItemSeparator();
                    }
                    if (FeedItemRow.Draw($"follow-{item.Kind}-{item.Id}-{item.ActorUid}",
                            item, "hub:", fallbackAccent: accent,
                            onActorClick: NavigateToAuthor, profileFor: ProfileForUid,
                            onThumbClick: OpenFeedItemPhoto,
                    onLikeClick: ToggleFeedItemLike, onReactionClick: ToggleFeedItemReaction,
                    onCommentClick: OpenFeedComments, liveReactions: LiveFeedRow, isMember: IsCommunityMember, reportFor: FeedItemReportTemplate))
                    {
                        NavigateFeedItem(item);
                    }
                }
                DrawFeedLoadTail("followmore", _publicProfiles.FollowingHasMore,
                    _publicProfiles.FollowingLoading, _publicProfiles.FollowingPageFailed,
                    _publicProfiles.LoadMoreFollowingAsync, accent);
            }
        }, title: "Following", icon: FontAwesomeIcon.Rss,
            description:
                "Public Chronicles from profiles you follow - following is unilateral and grants no pair rights.",
            accentColor: accent);
    }

    private void DrawPeopleSearch(Vector4 accent)
    {
        if (!_publicProfiles.Enabled)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Users,
                "People search isn't available",
                "This server doesn't support public profiles yet - update the server to search people.");
            return;
        }
        SpheneUI.Layout.SectionCard(() =>
        {
            using (ImRaii.PushId("people-search"))
            {
                // EnterReturnsTrue - changed fires once on submit, not per edit.
                var submitted = SpheneUI.Controls.InputTextWithHint("##query",
                    "Search public profiles by name...", ref _publicSearchInput, 64,
                    ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
                var canSearch = !string.IsNullOrWhiteSpace(_publicSearchInput)
                    && (!_publicProfiles.SearchLoading
                        || !string.Equals(_publicSearchInput.Trim(),
                            _publicSearchCommitted, StringComparison.Ordinal));
                using (ImRaii.Disabled(!canSearch))
                {
                    if (SpheneUI.Controls.Button("Search")) submitted = true;
                }
                if (submitted && canSearch)
                {
                    _publicSearchCommitted = _publicSearchInput.Trim();
                    _publicProfiles.Search(_publicSearchCommitted);
                }
            }
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            var results = _publicProfiles.SearchResults;
            if (_publicSearchCommitted == null)
            {
                DrawPeopleSuggestions(accent);
                return;
            }
            // A transport failure is its own state - never reads as "no matches".
            if (_publicProfiles.SearchFailed)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                    "Search unavailable",
                    results.Count == 0
                        ? "The people search could not be reached - try again now."
                        : "The next page could not be loaded - try again now.",
                    "Retry", () => _publicProfiles.Search(_publicSearchCommitted),
                    FontAwesomeIcon.SyncAlt, accent);
                if (results.Count == 0) return;
            }
            else if (results.Count == 0 && _publicProfiles.SearchLoading)
            {
                for (var i = 0; i < 3; i++)
                {
                    SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
                }
                return;
            }
            else if (results.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.UserSlash,
                    "No shared profiles found",
                    "No public profile matches that name - only profiles that opted into the Community Hub appear.");
                return;
            }
            // Bounded revalidation while the tab sits open.
            _publicProfiles.EnsureSearchFresh();
            for (var i = 0; i < results.Count; i++)
            {
                var hit = _publicProfiles.RedactIfNsfw(results[i]);
                if (i > 0)
                {
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                }
                DrawPeopleSearchRow(hit);
            }
            if (_publicProfiles.SearchHasMore)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                using (ImRaii.Disabled(_publicProfiles.SearchLoading))
                {
                    if (SpheneUI.Controls.Button("Load more",
                            new Vector2(-1, 0)))
                    {
                        _publicProfiles.LoadMoreSearch();
                    }
                }
            }
            else if (_publicProfiles.SearchLoading && results.Count > 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                SpheneUI.Fx.SkeletonLine(0.5f);
            }
        }, title: "People", icon: FontAwesomeIcon.Users,
            description:
                "Search profiles shared in the Community Hub by display name.",
            accentColor: accent,
            headerAccessory: (SpheneUI.Controls.ToggleChipWidth("NSFW"), pos =>
            {
                // The NSFW filter pill docks in the card header - same setting as Appearance -> Profile Settings.
                ImGui.SetCursorScreenPos(pos);
                var allowNsfw = _configService.Current.ProfilesAllowNsfw;
                if (SpheneUI.Controls.ToggleChip("NSFW##people-filter", ref allowNsfw))
                {
                    SetProfilesAllowNsfw(allowNsfw);
                }
                SpheneUI.AttachTooltip("Show profiles marked as NSFW");
            }));
    }

    /// <summary>
    /// The unsearched People state - a random pick of opted-in public profiles fetched once
    /// per surface lifetime; the shuffle button re-rolls it. Rows are the same component as search hits.
    /// </summary>
    private void DrawPeopleSuggestions(Vector4 accent)
    {
        if (!_peopleSurfaceActive)
        {
            _peopleSurfaceActive = true;
            _publicProfiles.NotifyPeopleSurfaceEntered();
        }
        _publicProfiles.EnsureSuggestionsRequested();
        var suggestions = _publicProfiles.Suggestions;
        if (suggestions.Count == 0 && _publicProfiles.SuggestionsLoading)
        {
            for (var i = 0; i < 3; i++)
            {
                SpheneUI.Fx.SkeletonLine(0.85f - i * 0.12f);
            }
            return;
        }
        if (_publicProfiles.SuggestionsFailed && suggestions.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.ExclamationTriangle,
                "People list unavailable",
                "The suggestions could not be loaded - try again now.",
                "Retry", () => _ = _publicProfiles.RefreshSuggestions(),
                FontAwesomeIcon.SyncAlt, accent);
            return;
        }
        if (suggestions.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Users,
                "Find people",
                "Profiles shared in the Community Hub show up here by display name.");
            return;
        }

        SpheneUI.Text.Muted("People to discover");
        var shuffleW = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.SyncAlt).X;
        var targetX = ImGui.GetCursorScreenPos().X
            + ImGui.GetContentRegionAvail().X - shuffleW;
        ImGui.SameLine(0f, targetX - ImGui.GetItemRectMax().X);
        using (ImRaii.Disabled(_publicProfiles.SuggestionsLoading))
        {
            if (SpheneUI.Icons.Button(FontAwesomeIcon.SyncAlt))
            {
                _ = _publicProfiles.RefreshSuggestions();
            }
        }
        SpheneUI.AttachTooltip("Show different people");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        for (var i = 0; i < suggestions.Count; i++)
        {
            var hit = _publicProfiles.RedactIfNsfw(suggestions[i]);
            if (i > 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            }
            DrawPeopleSearchRow(hit);
        }
    }

    /// <summary>One search-result row - opens the profile; the follow button is its own hit target.</summary>
    private void DrawPeopleSearchRow(PublicProfileSummaryDto hit)
    {
        // List row inside the card - no own surface (channel splits cannot nest).
        ImGui.PushID($"person-{hit.User.UID}");
        var rowH = 28f * SpheneUI.Scale;
        IDalamudTextureWrap? avatarWrap = null;
        if (_peopleAvatarLogged.Add($"{hit.User.UID}|{hit.AvatarMediaHash ?? "-"}"))
        {
            // One line per distinct (uid, hash) - tells apart "server emitted no hash"
            // from "hash announced, media pipeline must resolve it".
            _logger.LogDebug("People row avatar · {uid} · hash={hash} · mediaSvc={svc}",
                hit.User.UID, hit.AvatarMediaHash ?? "-", _communityMedia != null);
        }
        if (hit.AvatarMediaHash is { } avatarHash && _communityMedia != null)
        {
            var hash = avatarHash;
            avatarWrap = SpheneUI.Media.Texture(
                $"pub-avatar:{hit.User.UID}:{hash}",
                () => _communityMedia.TryGetBytes(hash) ?? []);
        }
        SpheneUI.Media.Avatar(avatarWrap, rowH);
        if (ImGui.IsItemClicked())
        {
            NavigateTo(new HubLocation(SpheneHubPage.PublicProfile,
                null, null, PublicUid: hit.User.UID));
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        // SameLine restores the line-top Y (avatar top) - inline content re-centers
        // against the avatar's midline or it reads top-aligned.
        var rowTop = ImGui.GetItemRectMin().Y;
        var textY = rowTop + (rowH - ImGui.GetTextLineHeight()) * 0.5f;
        ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, textY));
        var clicked = SpheneUI.Text.Link(hit.User.PreferredName);
        SpheneUI.AttachTooltip("View profile");
        if (hit.IsNsfw)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X,
                rowTop + (rowH - ImGui.GetFrameHeight()) * 0.5f));
            SpheneUI.Layout.Badge("NSFW", SpheneUI.Palette.Warning);
        }
        var rightW = ImGui.GetFrameHeight();
        if (SpheneUI.Layout.CardAlignedAvailX() > rightW + 20f * SpheneUI.Scale)
        {
            ImGui.SameLine();
            SpheneUI.Controls.DockToCardEdge(rightW);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X,
                rowTop + (rowH - rightW) * 0.5f));
            if (SpheneUI.Controls.GhostIconButton($"pf-follow-{hit.User.UID}",
                    hit.Following ? FontAwesomeIcon.UserCheck : FontAwesomeIcon.UserPlus,
                    enabled: _publicFollowBusy == null, size: rightW,
                    stateColor: hit.Following ? SpheneUI.Palette.Success : null))
            {
                TogglePublicFollowSummary(hit);
            }
            SpheneUI.AttachTooltip(hit.Following
                ? "Following - click to unfollow"
                : $"Follow {hit.User.PreferredName}'s public Chronicles");
        }
        if (clicked)
        {
            NavigateTo(new HubLocation(SpheneHubPage.PublicProfile, null, null,
                PublicUid: hit.User.UID));
        }
        ImGui.PopID();
    }

    /// <summary>Follow toggle from a search row - same optimistic path as the profile hero.</summary>
    private void TogglePublicFollowSummary(PublicProfileSummaryDto hit)
    {
        if (_publicFollowBusy != null) return;
        _publicFollowBusy = hit.User.UID;
        var wantFollow = !hit.Following;
        _ = Task.Run(async () =>
        {
            try
            {
                await _publicProfiles.SetFollowAsync(hit.User.UID, wantFollow)
                    .ConfigureAwait(false);
            }
            finally { _publicFollowBusy = null; }
        });
    }

    }
