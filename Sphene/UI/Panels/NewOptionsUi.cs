using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.UI.Components;
using Sphene.WebAPI;
using System.Numerics;
using Sphene.UI.Design;

namespace Sphene.UI.Panels;

public class NewOptionsUi : WindowMediatorSubscriberBase
{
    private readonly SpheneConfigService _configService;
    private readonly UiSharedService _uiShared;
    private readonly ApiController _apiController;
    private readonly bool _shouldAutoOpen;
    private bool _hasAutoOpened;
    private bool _waitingDelayAfterClose;
    private DateTime _changelogClosedAtUtc;
    private string? _previewTag;

    public NewOptionsUi(ILogger<NewOptionsUi> logger, SpheneMediator mediator, SpheneConfigService configService, UiSharedService uiShared, PerformanceCollectorService performanceCollectorService, ApiController apiController)
        : base(logger, mediator, "Sphene - New Options###SpheneNewOptions", performanceCollectorService)
    {
        _configService = configService;
        _uiShared = uiShared;
        _apiController = apiController;
        _shouldAutoOpen = UpdateOptionPanel.HasUnseenTag(_configService, supporterFeaturesEnabled: true);
        IsOpen = false;
        Flags = ImGuiWindowFlags.NoCollapse;
        Size = new Vector2(980, 860);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(680, 420),
            MaximumSize = new Vector2(1100, 1400)
        };

        Mediator.Subscribe<ShowReleaseChangelogMessage>(this, _ =>
        {
            if (_hasAutoOpened || !_shouldAutoOpen || !UpdateOptionPanel.HasUnseenTag(_configService, _apiController.SupporterFeaturesEnabled))
            {
                return;
            }

            _waitingDelayAfterClose = false;
            IsOpen = false;
        });

        Mediator.Subscribe<ReleaseChangelogClosedMessage>(this, _ =>
        {
            if (_hasAutoOpened || !_shouldAutoOpen || !UpdateOptionPanel.HasUnseenTag(_configService, _apiController.SupporterFeaturesEnabled))
            {
                return;
            }

            _waitingDelayAfterClose = true;
            _changelogClosedAtUtc = DateTime.UtcNow;
            IsOpen = false;
        });

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
        {
            if (_hasAutoOpened || !_shouldAutoOpen || !UpdateOptionPanel.HasUnseenTag(_configService, _apiController.SupporterFeaturesEnabled))
            {
                return;
            }

            var changelogOpen = IsReleaseChangelogOpen();
            if (changelogOpen)
            {
                _waitingDelayAfterClose = false;
                IsOpen = false;
                return;
            }

            if (!_waitingDelayAfterClose)
            {
                return;
            }

            if ((DateTime.UtcNow - _changelogClosedAtUtc).TotalSeconds >= 3)
            {
                IsOpen = true;
                _hasAutoOpened = true;
                _waitingDelayAfterClose = false;
            }
        });

        Mediator.Subscribe<OpenNewOptionsPreviewMessage>(this, msg =>
        {
            _previewTag = msg.Tag;
            IsOpen = true;
        });
    }

    public override void OnClose()
    {
        base.OnClose();
        _previewTag = null;
    }

    /// <summary>The page's "?" help lives in the chrome title bar next to
    /// the close button - the window title already names the page, so no
    /// in-content header row carries the affordance.</summary>
    protected override IReadOnlyList<SpheneUI.Chrome.TitleBarButton>? ChromeRightButtons
    {
        get
        {
            var buttons = new List<SpheneUI.Chrome.TitleBarButton>
            {
                new(FontAwesomeIcon.Question, "About this page",
                    () => SpheneUI.Popups.ToggleFlyout("pagehelp:newoptions"))
            };
            if (ShowCloseButton)
            {
                buttons.Add(new SpheneUI.Chrome.TitleBarButton(FontAwesomeIcon.Times, "Close", () => IsOpen = false));
            }

            return buttons;
        }
    }

    protected override void DrawInternal()
    {
        var previewGroup = _previewTag == null
            ? null
            : UpdateOptionPanel.GetReleaseGroup(_previewTag, _apiController.SupporterFeaturesEnabled);

        if (previewGroup == null)
        {
            if (IsReleaseChangelogOpen())
            {
                IsOpen = false;
                return;
            }

            if (!UpdateOptionPanel.HasUnseenTag(_configService, _apiController.SupporterFeaturesEnabled))
            {
                IsOpen = false;
                return;
            }
        }

        SpheneUI.Text.MutedWrapped(previewGroup == null
            ? "These settings were added in recent updates - review and adjust what you need."
            : $"Development preview of the options added in {previewGroup.Tag} - closing this window does not change your seen state.");

        // The title bar's "?" button anchors this flyout - hosting it here
        // keeps it alive regardless of which branch returns below.
        if (SpheneUI.Popups.BeginFlyout("pagehelp:newoptions"))
        {
            SpheneUI.Text.MutedWrapped("New settings from recent updates, grouped by category. Every change applies immediately and most options can also be found in the Sphene settings. Confirming only hides this window until a future update adds new options.", ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
            SpheneUI.Popups.EndFlyout();
        }

        var footerHeight = ImGui.GetFrameHeightWithSpacing()
            + (ImGui.GetTextLineHeightWithSpacing() * 2f)
            + (ImGui.GetStyle().ItemSpacing.Y * 3f)
            + (ImGui.GetStyle().FramePadding.Y * 2f)
            + (ImGuiHelpers.GlobalScale * 4f);
        if (SpheneUI.Layout.BeginScrollArea("NewOptionsPane",
            new Vector2(-1, SpheneUI.Layout.FillToViewBottomHeight(footerHeight))))
        {
            if (previewGroup != null)
            {
                DrawReleaseGroup(previewGroup);
            }
            else
            {
                var pendingReleaseGroups = UpdateOptionPanel.GetPendingReleaseGroups(_configService, _apiController.SupporterFeaturesEnabled);
                for (var i = 0; i < pendingReleaseGroups.Count; i++)
                {
                    DrawReleaseGroup(pendingReleaseGroups[i]);

                    if (i < pendingReleaseGroups.Count - 1)
                    {
                        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                        SpheneUI.Layout.Separator();
                        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    }
                }
            }
        }
        SpheneUI.Layout.EndScrollArea();

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        SpheneUI.Layout.Separator();
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (previewGroup != null)
        {
            SpheneUI.Text.MutedWrapped("Preview mode - the seen state of your installation is not changed.");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
            if (SpheneUI.Controls.Button("Close preview", new Vector2(-1, 0)))
            {
                IsOpen = false;
            }

            return;
        }

        SpheneUI.Text.MutedWrapped("After confirmation this window stays hidden until new settings are added.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        if (SpheneUI.Controls.Button("I reviewed everything, confirm", new Vector2(-1, 0)))
        {
            UpdateOptionPanel.MarkCurrentTagAsSeen(_configService, _apiController.SupporterFeaturesEnabled);
            IsOpen = false;
        }
    }

    private void DrawReleaseGroup(UpdateOptionPanel.ReleaseOptionGroup releaseGroup)
    {
        SpheneUI.Text.Muted($"Added in {releaseGroup.Tag}");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        var categories = UpdateOptionPanel.GroupByCategory(releaseGroup.Links);
        var wide = categories.Count > 1
            && ImGui.GetContentRegionAvail().X >= 860f * SpheneUI.Scale;
        if (!wide)
        {
            for (var categoryIndex = 0; categoryIndex < categories.Count; categoryIndex++)
            {
                if (categoryIndex > 0)
                {
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                }

                DrawCategoryCard(releaseGroup.Tag, categories[categoryIndex]);
            }

            return;
        }

        var splitIndex = (categories.Count + 1) / 2;
        using var columns = SpheneUI.Layout.BeginWeightedCardColumns($"newoptions-grid-{releaseGroup.Tag}", [0.5f, 0.5f]);
        if (!columns)
        {
            return;
        }

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        for (var i = 0; i < splitIndex; i++)
        {
            if (i > 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            }

            DrawCategoryCard(releaseGroup.Tag, categories[i]);
        }

        ImGui.TableSetColumnIndex(1);
        for (var i = splitIndex; i < categories.Count; i++)
        {
            if (i > splitIndex)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            }

            DrawCategoryCard(releaseGroup.Tag, categories[i]);
        }
    }

    private void DrawCategoryCard(string tag, (UpdateOptionPanel.CategoryInfo Info, IReadOnlyList<UpdateOptionPanel.Link> Links) category)
    {
        var (info, links) = category;
        SpheneUI.Layout.HeadedRowGroup(info.Title, () =>
        {
            for (var linkIndex = 0; linkIndex < links.Count; linkIndex++)
            {
                var link = links[linkIndex];
                // Single-row entries title themselves in the control row,
                // so only multi-control entries need the group heading.
                if (!UpdateOptionPanel.IsSingleRowEntry(link))
                {
                    var hint = UpdateOptionPanel.GetDefaultHint(link);
                    SpheneUI.Layout.SettingsGroup(UpdateOptionPanel.GetTitle(link),
                        firstGroup: linkIndex == 0,
                        inlineHint: string.IsNullOrEmpty(hint) ? null : hint);
                }
                UpdateOptionPanel.DrawByLink(link, _configService, _uiShared, Mediator, _apiController.SupporterFeaturesEnabled);
            }
        }, info.Icon, info.Description, id: $"newoptions-{tag}-{info.Category}");
    }

    private bool IsReleaseChangelogOpen()
    {
        var isOpen = false;
        Mediator.Publish(new QueryWindowOpenStateMessage(typeof(ReleaseChangelogUi), open => isOpen = open));
        return isOpen;
    }
}
