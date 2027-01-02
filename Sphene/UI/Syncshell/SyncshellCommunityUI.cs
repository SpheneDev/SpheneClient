using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.API.Dto.Group;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.WebAPI;
using Microsoft.Extensions.Logging;
using Sphene.UI.Components;
using Sphene.UI.Design;
using Sphene.UI.Hub;

namespace Sphene.UI.Syncshell;

/// <summary>Syncshell community window - shown as the join popup or as a persistent community view opened from the pair list or hub.</summary>
public sealed class SyncshellCommunityUI : WindowMediatorSubscriberBase
{
    private readonly SpheneConfigService _configService;
    private readonly ApiController _apiController;
    private readonly SpheneProfileManager _spheneProfileManager;
    private readonly PlayerData.Pairs.PairManager _pairManager;
    private readonly CommunityComposers _composers;
    private readonly Services.DalamudUtilService _dalamudUtilService;
    private readonly Services.LifestreamTravelService _lifestreamTravel;
    private readonly Interop.Ipc.IpcManager _ipcManager;
    private SyncshellCommunityDto _community;
    private readonly Services.CommunityPageReload _reload = new();
    private GroupFullInfoDto? _group;
    private readonly bool _joinPopup;
    private readonly SyncshellCommunityView.CommunityPageState _page = new();
    private readonly CommunityEditSession _editSession = new();
    private readonly UnsavedChangesToast _communityToast = new();
    private readonly CommunityMediaPreloader _mediaPreloader;
    private readonly CommunityMediaLoadingVisualState _mediaLoadingVisual = new();
    private DateTimeOffset _devHoldLoadingUntil = DateTimeOffset.MinValue;
    private (string Gid, bool Favorite)? _favoriteOverride;
    /// <summary>Window-bottom strip left outside the scroll child so the parent's bottom-edge/corner resize zones stay hoverable.</summary>
    private const float ResizeStripUnscaled = 10f;
    private bool _widthInitialized;

    public SyncshellCommunityUI(ILogger<SyncshellCommunityUI> logger, SpheneMediator mediator,
        SpheneConfigService configService, ApiController apiController,
        SpheneProfileManager spheneProfileManager,
        PlayerData.Pairs.PairManager pairManager, SyncshellCommunityDto community,
        GroupFullInfoDto? group, bool joinPopup,
        PerformanceCollectorService performanceCollectorService,
        Services.CommunityMediaClientService communityMedia,
        Services.DalamudUtilService dalamudUtilService,
        Services.LifestreamTravelService lifestreamTravel,
        Interop.Ipc.IpcManager ipcManager, bool previewAsVisitor = false)
        : base(logger, mediator,
            (joinPopup ? $"Welcome to {CommunityDisplayName(group, community)}!###SyncshellCommunityPopup"
                : $"{CommunityDisplayName(group, community)} · Community###SyncshellCommunity"),
            performanceCollectorService)
    {
        _configService = configService;
        _apiController = apiController;
        _spheneProfileManager = spheneProfileManager;
        _pairManager = pairManager;
        _community = community;
        _group = group;
        _joinPopup = joinPopup;
        _dalamudUtilService = dalamudUtilService;
        _lifestreamTravel = lifestreamTravel;
        _ipcManager = ipcManager;
        _composers = new CommunityComposers(apiController, mediator, logger, communityMedia);
        _composers.OnAuthorClick = uid => mediator.Publish(new OpenAuthorProfileMessage(uid));
        _mediaPreloader = new CommunityMediaPreloader(communityMedia, logger);
        _mediaPreloader.Start(community, "syncshell-community:");
        _page.PreviewAsVisitor = previewAsVisitor;
        Mediator.Subscribe<LifestreamTravelStateChangedMessage>(this, (_) =>
            _page.TravelVersion++);
        // Session boundary - the window's whole snapshot belongs to the previous account.
        Mediator.Subscribe<SessionContentWipedMessage>(this, _ => IsOpen = false);
        // Another user's save lands via the pushed change notification -
        // without a reload the open window keeps rendering its stale snapshot.
        Mediator.Subscribe<CommunityChangedMessage>(this, msg =>
        {
            if (string.Equals(msg.Community.Group.GID, _community.Profile.GroupGID,
                    StringComparison.Ordinal))
            {
                _page.Comments.InvalidateForChange(msg.Community);
                // Reaction pushes move counts inside open threads - the page carries no reaction state,
                // so reloading would be pure flicker.
                if (!msg.Community.ReactionsOnly)
                {
                    _ = Reload();
                }
            }
        });

        // The community page's width must match the hub's minimum content width so the venue layout renders identically.
        // Width is locked by min==max. The height range refreshes live in PreDraw.
        // Constraints apply on the first PreDraw because MinContentWidth needs the render thread.
        Flags = ImGuiWindowFlags.NoCollapse;
        IsOpen = true;
    }

    protected override bool ChromeHasTitleBar => false;
    protected override bool DrawCollapsedDuringFold => true;

    /// <summary>
    /// Locks the window width (min.X == max.X) while the height range tracks the live work area -
    /// re-applied after the base pass. UpdateCollapse still owns the constraints during the fold,
    /// so this only runs fully open.
    /// </summary>
    public override void PreDraw()
    {
        base.PreDraw();
        if (!_widthInitialized)
        {
            _widthInitialized = true;
            SizeConstraints = new()
            {
                MinimumSize = new(SpheneHubUi.MinContentWidth, 520),
                MaximumSize = new(SpheneHubUi.MinContentWidth, 10000)
            };
        }
        if (SpheneUI.Chrome.CollapseAmount(WindowName) <= 0f
            && SizeConstraints is { } constraints)
        {
            constraints.MaximumSize = new Vector2(constraints.MinimumSize.X,
                SpheneUI.Chrome.WorkAreaMax.Y);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mediaPreloader.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void DrawInternal()
    {
        var heroRect = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
        // Footer reserve must match what the join-popup footer really draws -
        // a generous flat value left dead space under the controls.
        var footerReserve = _joinPopup
            ? SpheneUI.Metrics.Gap * 2f + SpheneUI.Scale
                + SpheneUI.Spacing.X2.Scaled
                + ImGui.GetFrameHeight()
                + ImGui.GetStyle().ItemSpacing.Y * 2f
            : 0f;

        ImGui.SetCursorScreenPos(new Vector2(heroRect.Item1.X,
            ImGui.GetCursorScreenPos().Y));
        var contentMin = ImGui.GetCursorScreenPos();
        var scrollSize = new Vector2(heroRect.Item2.X,
            SpheneUI.Layout.FillToViewBottomHeight(
                footerReserve + ResizeStripUnscaled * SpheneUI.Scale));
        var contentMax = contentMin + scrollSize;
        var scale = SpheneUI.Scale;
        var mediaReady = _mediaPreloader.IsComplete
            && DateTimeOffset.UtcNow >= _devHoldLoadingUntil;
        CommunityMediaLoadingVisualState? transition = null;
        var fadeOpacity = 0f;
        if (mediaReady && _mediaLoadingVisual.HasCapturedPanel)
        {
            if (_mediaLoadingVisual.FadeStartedAt == DateTimeOffset.MinValue)
            {
                _mediaLoadingVisual.FadeStartedAt = DateTimeOffset.UtcNow;
            }
            fadeOpacity = SpheneAethergateTiming.ConnectionFadeOpacity(
                DateTimeOffset.UtcNow - _mediaLoadingVisual.FadeStartedAt);
            if (fadeOpacity > 0f)
            {
                transition = _mediaLoadingVisual;
            }
        }
        Action? overlay = null;
        if (SpheneUI.Layout.BeginScrollArea("SyncshellCommunityContent", scrollSize,
                noPadding: true, contentInset: 12f * SpheneUI.Scale, edgeToEdge: true))
        {
            if (!mediaReady)
            {
                DrawMediaLoadingPanel(contentMin);
                overlay = () => SyncshellCommunityView.DrawChromeOverlay(heroRect,
                    () => IsOpen = false,
                    () => SpheneUI.Chrome.ToggleFold(WindowName),
                    SpheneUI.Chrome.FoldCollapsed(WindowName), scale,
                    null, _page.PreviewAsVisitor);
            }
            else
            {
            _editSession.PruneNoOps(_community, _group?.Group.Alias);
            var effectiveCommunity = _editSession.Effective(_community);
            var effectiveGroup = _editSession.Alias is { } stagedAlias && _group != null
                && !string.Equals(stagedAlias, _group.Group.Alias, StringComparison.Ordinal)
                    ? _group with { Group = _group.Group with { Alias = stagedAlias } }
                    : _group;
            var joinLabel = effectiveCommunity.EffectiveJoinPolicy switch
            {
                SyncshellJoinPolicy.Public => "Join this syncshell",
                SyncshellJoinPolicy.PasswordProtected => "Join with password",
                SyncshellJoinPolicy.ApprovalRequired => "Apply for membership",
                SyncshellJoinPolicy.InviteOnly => "Invite required",
                SyncshellJoinPolicy.Closed => "Membership closed",
                _ => "Join this syncshell",
            };
            var isFavorite = _favoriteOverride is { } o
                && string.Equals(o.Gid, effectiveCommunity.Profile.GroupGID, StringComparison.Ordinal)
                ? o.Favorite : effectiveCommunity.CallerFavorited;
            var isAreaPreview = effectiveCommunity.IsAreaBound && _group == null;
            (FontAwesomeIcon, string)[]? tiles = _group == null && !_joinPopup
                ? (isAreaPreview
                    ? [(isFavorite ? FontAwesomeIcon.StarHalfAlt : FontAwesomeIcon.Star,
                            isFavorite ? "Following" : "Follow"),
                        (FontAwesomeIcon.Copy, "Copy ID")]
                    : [(isFavorite ? FontAwesomeIcon.StarHalfAlt : FontAwesomeIcon.Star,
                            isFavorite ? "Following" : "Follow"),
                        (FontAwesomeIcon.UserPlus, joinLabel),
                        (FontAwesomeIcon.Copy, "Copy ID")])
                : null;
            // Manage affordances open contextual editors on the page (anchored flyouts, inline expands, image picker). The visitor preview suppresses the whole contract -
            // nothing reaches the server.
            var baseEdit = BuildManageEdit();
            var manageEdit = _page.PreviewAsVisitor ? null : baseEdit;
            var travelHooks = _composers.BuildTravelHooks(
                effectiveGroup?.Group ?? new GroupData(effectiveCommunity.Profile.GroupGID),
                _lifestreamTravel, _dalamudUtilService, _ipcManager.Lifestream);
            overlay = SyncshellCommunityView.DrawContent(effectiveCommunity, effectiveGroup, "syncshell-community:",
                manageEdit,
                travel: travelHooks,
                actionTiles: tiles,
                onActionTile: index =>
                {
                    var tileGid = _community.Profile.GroupGID;
                    if (index == 0)
                    {
                        ToggleFavorite(tileGid, !isFavorite);
                    }
                    else if (index == 1 && isAreaPreview)
                    {
                        ImGui.SetClipboardText(tileGid);
                    }
                    else if (index == 1)
                    {
                        Mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Syncshells,
                            SyncshellSub: SyncshellHubSubPage.Join,
                            JoinGid: tileGid));
                    }
                    else if (index == 2)
                    {
                        ImGui.SetClipboardText(tileGid);
                    }
                },
                heroBleed: heroRect, onClose: () => IsOpen = false,
                onFold: () => SpheneUI.Chrome.ToggleFold(WindowName),
                foldCollapsed: SpheneUI.Chrome.FoldCollapsed(WindowName),
                page: _page,
                onViewerPopout: (imgs, i) => Mediator.Publish(
                    new OpenSyncshellImageViewerMessage(imgs, i, _community.Profile.GroupGID)),
                members: new SyncshellCommunityView.CommunityMemberHooks(
                    GetProfile: uid => _spheneProfileManager.GetSpheneProfile(new UserData(uid)),
                    GetDisplayName: uid => CommunityNameFor(uid),
                    CanOpenProfile: uid => _pairManager.GetPairByUID(uid) != null,
                    OpenProfile: uid =>
                    {
                        var pair = _pairManager.GetPairByUID(uid);
                        if (pair != null)
                        {
                            Mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: pair));
                        }
                    }),
                onLikeImage: _group == null ? null : ToggleImageLike,
                onImageViewed: _group == null ? null : MarkImageViewed,
                areaTravel: isAreaPreview ? BuildAreaTravel(travelHooks) : null,
                onPreviewToggle: baseEdit == null ? null
                    : () => _page.PreviewAsVisitor = !_page.PreviewAsVisitor,
                previewActive: _page.PreviewAsVisitor);
            }
        }
        SpheneUI.Layout.EndScrollArea();

        // Deferred pinned header + hero chrome -
        // the overlay opens its own input-taking child parked over the pinned zone so tabs/pens/banner get a real hover
        // context. Positioning is saved/restored for the join-popup footer.
        if (overlay != null)
        {
            var resumeCursor = ImGui.GetCursorScreenPos();
            overlay();
            ImGui.SetCursorScreenPos(resumeCursor);
        }

        if (transition != null && fadeOpacity > 0f)
        {
            SpheneUI.Layout.DrawWindowOverlay("##syncshell-community-media-reveal",
                contentMin, contentMax, drawList =>
                {
                    SpheneUI.Loading.RevealVeil(drawList, contentMin, contentMax,
                        SpheneLoadingTheme.Community, 0f, fadeOpacity, transition.Accent);
                    var contentOffset = contentMin - transition.ContentOrigin;
                    var elapsed = (DateTimeOffset.UtcNow - transition.StartedAt).TotalSeconds;
                    SpheneUI.Loading.DrawInRect(drawList,
                        transition.PanelMin + contentOffset, transition.PanelMax + contentOffset,
                        SpheneLoadingTheme.Community, elapsed, transition.Status, transition.Detail,
                        transition.Accent, fadeOpacity, drawBackdrop: false,
                        centerTexture: MediaLoadingCenterTexture(), centerTextureExpected: true);
                });
        }

        var toastBottom = heroRect.Item1.Y + heroRect.Item2.Y
            - footerReserve - 6f * SpheneUI.Scale;
        var toastCenterX = heroRect.Item1.X + heroRect.Item2.X * 0.5f;
        _communityToast.Draw(_editSession.IsDirty,
            "You have unsaved community changes", toastCenterX, toastBottom,
            new UnsavedChangesToast.Button("Reset", FontAwesomeIcon.Undo,
                SpheneUI.Colors.Accent, true,
                "Drop the staged changes.", ResetCommunityEdits),
            new UnsavedChangesToast.Button("Apply", FontAwesomeIcon.Check,
                SpheneUI.Palette.LuminousGold, true,
                "Publish the staged community changes.", () => _ = ApplyCommunityEdits(),
                Solid: true));

        if (!_joinPopup)
        {
            return;
        }

        SpheneUI.Layout.Separator();
        SpheneUI.Layout.Space(SpheneUI.Spacing.X2);

        var gotItW = SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.Check, "Got it!");
        SpheneUI.Layout.ActionBar(gotItW, () =>
        {
            if (SpheneUI.Controls.PrimaryButton("Got it!", FontAwesomeIcon.Check))
            {
                IsOpen = false;
            }
        },
        _ =>
        {
            var showWelcomeMessages = _configService.Current.ShowAreaBoundSyncshellWelcomeMessages;
            if (SpheneUI.Controls.Toggle("Show welcome messages", ref showWelcomeMessages))
            {
                _configService.Current.ShowAreaBoundSyncshellWelcomeMessages = showWelcomeMessages;
                _configService.Save();
            }
            SpheneUI.AttachTooltip("Uncheck this to disable welcome messages for area-bound syncshells");
        });
    }

    private void DrawMediaLoadingPanel(Vector2 contentOrigin)
    {
        var gid = _community.Profile.GroupGID;
        var accent = SyncshellCommunityView.ParseAccent(_community.Profile.AccentColor)
            ?? SpheneUI.Palette.CrystalBlue;
        var elapsed = (DateTimeOffset.UtcNow - _mediaLoadingVisual.StartedAt).TotalSeconds;
        var flavor = SpheneUI.Loading.FlavorLine(SpheneLoadingTheme.Community, elapsed, gid) + "...";
        _mediaLoadingVisual.Status = "Opening the community page";
        _mediaLoadingVisual.Detail = $"{flavor} · {_mediaPreloader.ProgressDetail}";
        SpheneUI.Loading.PanelFill(SpheneLoadingTheme.Community, _mediaLoadingVisual.Status,
            out var panelMin, out var panelMax, _mediaLoadingVisual.Detail, gid, accent,
            centerTexture: MediaLoadingCenterTexture(), centerTextureExpected: true);
        _mediaLoadingVisual.PanelMin = panelMin;
        _mediaLoadingVisual.PanelMax = panelMax;
        _mediaLoadingVisual.ContentOrigin = contentOrigin;
        _mediaLoadingVisual.Accent = accent;
    }

    private IDalamudTextureWrap? MediaLoadingCenterTexture()
    {
        if (_mediaPreloader.AvatarTextureKey is { } key
            && SpheneUI.Media.TryGetCachedTexture(key) is { } shellLogo)
        {
            return shellLogo;
        }
        return SpheneBrandIcons.SpheneLogo();
    }

    /// <summary>Workbench-only deterministic hold for visual capture; production callers never set it.</summary>
    internal void DevHoldMediaLoading(TimeSpan duration)
        => _devHoldLoadingUntil = DateTimeOffset.UtcNow + duration;

    /// <summary>Stages a picked banner/avatar into the edit session - content-versioned texture keys pick up the new image.</summary>
    /// <summary>Bookmarks the shell for the Followed surface - purely local viewer state; the hub list reloads via the published change message.</summary>
    private void ToggleFavorite(string gid, bool favorite)
    {
        _favoriteOverride = (gid, favorite);
        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.GroupSetSyncshellFavorite(
                    new GroupDto(new GroupData(gid)), favorite).ConfigureAwait(false);
                Mediator.Publish(new SyncshellFavoritesChangedMessage());
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Favorite toggle failed for {Gid}", gid);
                _favoriteOverride = null;
            }
        });
    }


    /// <summary>Window-title name for viewers without a GroupFullInfoDto - the DTO's display alias wins over the raw GID.</summary>
    private static string CommunityDisplayName(GroupFullInfoDto? group,
        SyncshellCommunityDto community)
        => group?.Group.AliasOrGID
            ?? (string.IsNullOrWhiteSpace(community.GroupAlias)
                ? community.Profile.GroupGID : community.GroupAlias);

    /// <summary>
    /// Non-member area CTA: bound locations become Lifestream destinations via the shared mapper;
    /// travel results surface as a toast on terminal failures.
    /// </summary>
    private SyncshellCommunityView.CommunityAreaTravel BuildAreaTravel(
        SyncshellCommunityView.CommunityTravelHooks hooks)
        => new(
            LoadDestinations: hooks.LoadBoundLocations is { } load
                ? async () =>
                {
                    var locs = await load().ConfigureAwait(false);
                    var list = new List<EventDestinationDto>();
                    if (locs != null)
                    {
                        foreach (var l in locs)
                        {
                            if (Interop.Ipc.LifestreamAddressMapping.FromLocationInfo(l) is { } d)
                            {
                                list.Add(d);
                            }
                        }
                    }
                    return (IReadOnlyList<EventDestinationDto>)list;
                }
                : null,
            RequestTravel: hooks.RequestTravel,
            ShowOnMap: hooks.ShowOnMap,
            OnTravelResult: st =>
            {
                if (st.State is LifestreamTravelState.TravelFailed
                    or LifestreamTravelState.Unavailable
                    or LifestreamTravelState.DestinationUnsupported)
                {
                    Mediator.Publish(new NotificationMessage("Travel unavailable",
                        st.Detail ?? "Lifestream could not start travel to this area.",
                        SpheneConfiguration.Models.NotificationType.Warning,
                        TimeSpan.FromSeconds(5)));
                }
            });

    private void StageCommunityImage(SyncshellCommunityDto staged, bool banner)
        => _editSession.StageImage(staged, banner);

    private void ResetCommunityEdits() => _editSession.Reset();

    /// <summary>Commits the staged aggregate as one GroupSetCommunity plus the staged alias, then reloads; a failed save keeps the draft.</summary>
    private async Task ApplyCommunityEdits()
    {
        if (_group == null)
        {
            _editSession.Reset();
            return;
        }
        var gid = _community.Profile.GroupGID;
        try
        {
            var toSave = _editSession.Effective(_community);
            var ok = await _apiController.GroupSetCommunity(
                CommunityComposers.ToUpdateDto(toSave, _group.Group)).ConfigureAwait(false);
            if (!ok)
            {
                return;
            }
            var stagedAlias = _editSession.Alias;
            if (!string.IsNullOrWhiteSpace(stagedAlias)
                && !string.Equals(stagedAlias, _group.Group.Alias, StringComparison.Ordinal))
            {
                var aliasOk = await _apiController.GroupSetAlias(
                    new GroupAliasDto(_group.Group, stagedAlias)).ConfigureAwait(false);
                if (aliasOk)
                {
                    _group = _group with { Group = _group.Group with { Alias = stagedAlias } };
                }
            }
            _editSession.Reset();
            await Reload().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply syncshell community edits for {GID}", gid);
        }
    }

    /// <summary>Applies a trusted workbench/live snapshot without issuing a server reload.</summary>
    internal void DevApplyCommunitySnapshot(SyncshellCommunityDto community, GroupFullInfoDto? group)
    {
        _community = community;
        _group = group;
        _editSession.Reset();
        _favoriteOverride = null;
    }

    /// <summary>Refetches the aggregate after a contextual edit so the page re-renders.</summary>
    private async Task Reload()
    {
        var gid = _community.Profile.GroupGID;
        try
        {
            await _reload.Run(() => _apiController.GroupGetCommunity(new GroupDto(new GroupData(gid))), page =>
            {
                if (page != null) _community = page;
                else IsOpen = false;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to reload syncshell community for {GID}", gid);
        }
    }

    /// <summary>
    /// Manage contract for this window - content edits run through anchored composers inline;
    /// only structural editors still route to the admin window.
    /// </summary>
    private SyncshellCommunityView.SyncshellCommunityEdit? BuildManageEdit()
    {
        var group = _group?.Group;
        if (group == null)
        {
            return null;
        }
        var community = _community;
        var uid = _apiController.UID;
        var isAdmin = string.Equals(_group!.OwnerUID, uid, StringComparison.Ordinal)
            || _group.GroupUserInfo.IsModerator();
        // Every assigned job's flags union - mirrors the server's bits.
        var staffBits = SyncshellCommunityView.MemberPermissionBits(community, uid);
        bool Perm(SyncshellStaffPermission flag) =>
            isAdmin || (staffBits & flag) != SyncshellStaffPermission.None;
        var any = isAdmin || staffBits != SyncshellStaffPermission.None;
        if (!any)
        {
            // Plain member - RSVP/calendar hooks + review-queue submissions.
            var memberEdit = new SyncshellCommunityView.SyncshellCommunityEdit
            {
                CanSubmit = true,
                OnSaveNews = (composer, draft) => _composers.SaveNews(group, composer, draft,
                    Reload, staff: false),
                OnSaveEvent = composer => _composers.SaveEvent(group, composer, Reload,
                    staff: false),
                OnAddPhoto = () => _composers.PickPhoto(group, community.Gallery?.Count ?? 0,
                    Reload, staff: false),
            };
            _composers.WireEventOps(memberEdit, group, false, Reload);
            _composers.WireCommentOps(memberEdit, group, Reload, CommunityNameFor,
                CommentProfile);
            _composers.WireReportOps(memberEdit, group);
            _composers.WireTravelOps(memberEdit, group, _lifestreamTravel,
                _dalamudUtilService, _ipcManager.Lifestream, Reload);
            WirePlannerHooks(memberEdit, group);
            return memberEdit;
        }
        var communityOps = _composers.CreateOps(group, () => _community, Reload, StaffMembers,
            mutate: p => { if (_community != null) _community = p(_community); });
        communityOps.Patch = patch => _editSession.Stage(patch);
        var edit = new SyncshellCommunityView.SyncshellCommunityEdit
        {
            CanManagePage = Perm(SyncshellStaffPermission.ManagePage),
            CanManageNews = Perm(SyncshellStaffPermission.ManageNews),
            CanManageEvents = Perm(SyncshellStaffPermission.ManageEvents),
            CanManageGallery = Perm(SyncshellStaffPermission.ManageGallery),
            CanManageStaff = Perm(SyncshellStaffPermission.ManageRoles),
            CanEditIdentity = Perm(SyncshellStaffPermission.ManagePage),
            CanSubmit = !Perm(SyncshellStaffPermission.ManageNews)
                || !Perm(SyncshellStaffPermission.ManageGallery),
            Listed = _editSession.Effective(community).IsListedPublicly,
            Ops = communityOps,
            OnSaveNews = (composer, draft) => _composers.SaveNews(group, composer, draft, Reload,
                Perm(SyncshellStaffPermission.ManageNews)),
            OnSaveEvent = composer => _composers.SaveEvent(group, composer, Reload,
                Perm(SyncshellStaffPermission.ManageEvents)),
            OnAddPhoto = () => _composers.PickPhoto(group, community.Gallery?.Count ?? 0, Reload,
                Perm(SyncshellStaffPermission.ManageGallery)),
            OnBannerClicked = () => _composers.PickProfileImage(_community, group,
                "syncshell-community:", true, Reload,
                staged => StageCommunityImage(staged, true)),
            OnAvatarClicked = () => _composers.PickProfileImage(_community, group,
                "syncshell-community:", false, Reload,
                staged => StageCommunityImage(staged, false)),
            OnNameCommitted = v => _editSession.StageAlias(v),
            OnTaglineCommitted = v => _editSession.Stage(
                c => c with { Profile = c.Profile with { Tagline = v } }),
            OnDeleteNews = post => _composers.DeleteNews(group, post, Reload),
            OnDeleteEvent = ev => _composers.DeleteEvent(group, ev, Reload),
        };
        edit.OnAboutCommitted = text => _editSession.Stage(
            c => c with { Profile = c.Profile with { Description = text } });
        edit.OnRulesCommitted = text => _editSession.Stage(
            c => c with { RulesText = text });
        _composers.WireEventOps(edit, group, Perm(SyncshellStaffPermission.ManageEvents), Reload);
        _composers.WireCommentOps(edit, group, Reload, CommunityNameFor,
            CommentProfile);
        _composers.WireReportOps(edit, group);
        _composers.WireTravelOps(edit, group, _lifestreamTravel,
            _dalamudUtilService, _ipcManager.Lifestream, Reload);
        WirePlannerHooks(edit, group);
        return edit;
    }

    /// <summary>
    /// The Event Planner hooks - the standalone window has no planner page,
    /// so "Edit event" deep-links into the hub's planner tab carrying the event id.
    /// </summary>
    private void WirePlannerHooks(SyncshellCommunityView.SyncshellCommunityEdit edit,
        GroupData group)
    {
        edit.OnEditEvent = (ev, occ) => Mediator.Publish(new OpenSpheneHubMessage(
            SpheneHubPage.Syncshells, group.GID,
            DetailTab: (int)Hub.SpheneHubUi.SyncshellDetailTab.EventPlanner,
            EditEventId: ev.Id,
            EditOccurrence: occ));
        edit.MemberOptions = () => _pairManager.GroupPairs
            .TryGetValue(_group!, out var pairs)
                ? pairs.Select(p => (p.UserData.UID, p.UserData.PreferredName)).ToList()
                : (IReadOnlyList<(string Uid, string Label)>)[];
        edit.MemberLabel = uid =>
            _pairManager.GetPairByUID(uid)?.UserData.PreferredName ?? "Unknown user";
        edit.MentionCandidates = () =>
        {
            var list = new List<UI.Components.MarkdownComposer.MentionCandidate>();
            if (_group != null && _pairManager.GroupPairs.TryGetValue(_group, out var gps))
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
        var ownUid = _apiController.UID;
        edit.CanEditEvent = ev => edit.CanManageEvents
            || string.Equals(ev.AuthorUid, ownUid, StringComparison.Ordinal)
            || (ev.OrganizerUids?.Contains(ownUid, StringComparer.Ordinal) ?? false);
        edit.OnPreviewEvent = composer => Mediator.Publish(
            new OpenEventPreviewMessage(group, _editSession.Effective(_community),
                _group, composer));
        edit.OnViewEvent = ev => _page.EventId = ev.Id;
    }

    /// <summary>Member list for the staff subpage's assignment picker - owner excluded.</summary>
    /// <summary>Community name resolution: pair preferred name, server-provided identity rows, then the profile cache. Never a uid.</summary>
    private string? CommunityNameFor(string uid)
    {
        var name = SyncshellCommunityView.HumanName(_pairManager.GetPairByUID(uid)?.UserData);
        if (name != null) return name;
        name = _group?.MemberIdentities != null
            && _group.MemberIdentities.TryGetValue(uid, out var g)
            ? SyncshellCommunityView.HumanName(g) : null;
        if (name != null) return name;
        name = SyncshellCommunityView.HumanName(_community.MemberIdentities?
            .FirstOrDefault(u => string.Equals(u.UID, uid, StringComparison.Ordinal)));
        return name ?? _spheneProfileManager.GetPreferredName(uid);
    }

    private SpheneProfileData CommentProfile(string uid)
        => _spheneProfileManager.GetSpheneProfile(new UserData(uid));

    private IReadOnlyList<SyncshellCommunityView.CommunityStaffMember> StaffMembers()
        => _group == null
            ? []
            : _group.GroupPairUserInfos
                .Where(kv => !string.Equals(kv.Key, _group.OwnerUID, StringComparison.Ordinal))
                .OrderByDescending(kv => kv.Value.IsModerator())
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new SyncshellCommunityView.CommunityStaffMember(kv.Key,
                    CommunityNameFor(kv.Key) ?? "Unknown user",
                    kv.Value.IsModerator()))
                .ToList();

    /// <summary>Toggles the like on the server, then patches this window's community copy.</summary>
    private async Task<SyncshellGalleryImageDto?> ToggleImageLike(SyncshellGalleryImageDto img)
    {
        if (_group == null || img.Id <= 0)
        {
            return null;
        }
        try
        {
            var result = await _apiController.GroupToggleCommunityGalleryImageLike(
                new SyncshellGalleryImageLikeDto(_group.Group, img.Id, false, 0))
                .ConfigureAwait(false);
            if (result == null)
            {
                return null;
            }
            var gallery = _community.Gallery;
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

    /// <summary>Fire-and-forget "seen" marker for a community photo - the uploader's own reads never count.</summary>
    private void MarkImageViewed(SyncshellGalleryImageDto img)
    {
        if (_group == null || img.Id <= 0
            || string.Equals(img.UploadedByUid, _apiController.UID, StringComparison.Ordinal))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _apiController.GroupMarkCommunityGalleryImageViewed(
                    new SyncshellGalleryImageRequestDto(_group.Group, img.Id))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to mark gallery image {Id} viewed", img.Id);
            }
        });
    }

    /// <summary>The folded strip: a thin slice of the hero - banner backdrop, expand chevron, shell name, close.</summary>
    protected override void DrawCollapsedContent()
    {
        var scale = SpheneUI.Scale;
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var inner = pos;
        var innerMax = pos + size;
        var rounding = ImGui.GetStyle().WindowRounding;
        var dl = ImGui.GetWindowDrawList();

        var banner = _community.Profile.BannerMediaHash == null
                && string.IsNullOrEmpty(_community.Profile.BannerImageBase64)
            ? null
            : SpheneUI.Media.Texture($"syncshell-community:banner:{_community.Profile.GroupGID}:{SyncshellCommunityView.MediaVersion(_community.Profile.BannerMediaHash, _community.Profile.BannerImageBase64)}",
                SyncshellCommunityView.ResolveBytes(_community.Profile.BannerMediaHash,
                    _community.Profile.BannerImageBase64));
        if (banner != null)
        {
            ImGui.PushClipRect(pos, pos + size, false);
            SpheneUI.Media.ImageInRect(dl, banner, inner, innerMax, ImageFit.Cover,
                rounding: rounding, corners: ImDrawFlags.RoundCornersAll);
            dl.AddRectFilled(inner, innerMax,
                SpheneUI.ColorUtils.ToU32(new Vector4(0f, 0f, 0f, 0.45f)),
                rounding, ImDrawFlags.RoundCornersAll);
            ImGui.PopClipRect();
        }

        // Pixel-identical to DrawHeroChrome so fold + close never move across the transition.
        var chip = ImGui.GetFrameHeight() + 8f * scale;
        var pad = 12f * scale;
        var closeX = innerMax.X - pad - chip;
        var expandX = closeX - 8f * scale - chip;
        var rowY = pos.Y + (size.Y - chip) * 0.5f;

        var name = CommunityDisplayName(_group, _community);
        var nameX = inner.X + 8f * scale;
        ImGui.SetCursorScreenPos(new Vector2(nameX, pos.Y + (size.Y - ImGui.GetTextLineHeight()) * 0.5f));
        var nameAvail = expandX - 6f * scale - nameX;
        var nameShown = SpheneUI.Text.Ellipsize(name, MathF.Max(0f, nameAvail));
        SpheneUI.Text.Plain(nameShown);
        if (nameShown.Length != name.Length)
        {
            SpheneUI.AttachTooltip(name);
        }

        ImGui.SetCursorScreenPos(new Vector2(expandX, rowY));
        if (SyncshellCommunityView.ChromeChipButton(FontAwesomeIcon.ChevronDown, "Expand",
                scale, chip))
        {
            SpheneUI.Chrome.ToggleFold(WindowName);
        }

        ImGui.SetCursorScreenPos(new Vector2(closeX, rowY));
        if (SyncshellCommunityView.ChromeChipButton(FontAwesomeIcon.Times, "Close", scale, chip))
        {
            IsOpen = false;
        }
    }

    public override void OnClose()
    {
        Mediator.Publish(new RemoveWindowMessage(this));
    }
}
