using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.UI.Design;
using Sphene.WebAPI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sphene.UI.Components;

/// <summary>
/// Renders pending individual pair requests (incoming and outgoing) -
/// the shared content behind the standalone PairRequestsUi window, the Friends page card in the hub and the notification inbox;
/// rows share the friends-list renderer, hosts decide the framing.
/// </summary>
internal static class PairRequestsSection
{
    /// <summary>True when inbound or outbound requests are waiting.</summary>
    public static bool HasPendingRequests(PairManager pairManager)
        => pairManager.GetInboundIndividualPairRequestsSnapshot().Count > 0
            || pairManager.GetOutboundIndividualPairRequestsSnapshot().Count > 0;

    /// <summary>Pending request count (inbound + outbound) for badges.</summary>
    public static int PendingCount(PairManager pairManager)
        => pairManager.GetInboundIndividualPairRequestsSnapshot().Count
            + pairManager.GetOutboundIndividualPairRequestsSnapshot().Count;

    /// <summary>Draws both request groups and their action rows.</summary>
    public static void Draw(PairManager pairManager, ApiController apiController,
        SpheneMediator mediator, SpheneProfileManager profiles)
    {
        var incoming = pairManager.GetInboundIndividualPairRequestsSnapshot();
        var outgoing = pairManager.GetOutboundIndividualPairRequestsSnapshot();

        if (incoming.Count == 0 && outgoing.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.UserCheck, "No pending requests",
                "Incoming and outgoing pair requests land here.");
            return;
        }

        if (incoming.Count > 0)
        {
            SpheneUI.Text.SectionHeader($"Incoming ({incoming.Count})");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            foreach (var pair in incoming)
            {
                DrawRequestRow(pair, pairManager, apiController, mediator, profiles);
            }
        }

        if (outgoing.Count > 0)
        {
            if (incoming.Count > 0)
            {
                SpheneUI.Layout.Separator();
            }
            SpheneUI.Text.SectionHeader($"Outgoing ({outgoing.Count})");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            foreach (var pair in outgoing)
            {
                DrawOutgoingRow(pair, apiController, mediator, profiles);
            }
        }
    }

    internal static void DrawRequestRow(Pair pair, PairManager pairManager,
        ApiController apiController, SpheneMediator mediator, SpheneProfileManager profiles)
    {
        var uid = pair.UserData.UID;
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        var unseen = pairManager.IsInboundIndividualPairRequestUnseen(uid);
        var accent = unseen ? SpheneUI.Palette.SpheneGold : RowAccent(profiles, pair);
        DrawRowCard(pair, profiles,
            unseen ? "New pair request" : "Pair request",
            unseen ? SpheneUI.Palette.SpheneGold : SpheneUI.Colors.TextMuted,
            FontAwesomeIcon.UserPlus,
            unseen ? [(FontAwesomeIcon.UserPlus, SpheneUI.Palette.SpheneGold)] : null,
            accent, 3, mediator,
            indexFromRight =>
            {
                switch (indexFromRight)
                {
                    case 3:
                        if (SpheneUI.Controls.GhostIconButton($"##req-open{uid}",
                                FontAwesomeIcon.User, size: ImGui.GetFrameHeight()))
                        {
                            mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: pair));
                        }
                        SpheneUI.AttachTooltip("Open Profile");
                        break;
                    case 2:
                        if (SpheneUI.Controls.GhostIconButton($"##req-accept{uid}",
                                FontAwesomeIcon.Check, size: ImGui.GetFrameHeight(),
                                stateColor: ImGuiColors.HealerGreen))
                        {
                            pairManager.MarkInboundIndividualPairRequestSeen(uid);
                            pairManager.AllowFutureInboundPairRequests(uid);
                            _ = apiController.UserAddPair(new(new(uid)));
                        }
                        SpheneUI.AttachTooltip("Accept Pair");
                        break;
                    case 1:
                        if (SpheneUI.Controls.GhostIconButton($"##req-decline{uid}",
                                FontAwesomeIcon.Times, size: ImGui.GetFrameHeight(),
                                stateColor: ImGuiColors.DalamudRed))
                        {
                            pairManager.SuppressFutureInboundPairRequests(uid);
                        }
                        SpheneUI.AttachTooltip("Decline Pair");
                        break;
                }
            });
    }

    private static void DrawOutgoingRow(Pair pair, ApiController apiController,
        SpheneMediator mediator, SpheneProfileManager profiles)
    {
        var uid = pair.UserData.UID;
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        DrawRowCard(pair, profiles, "Awaiting reply", SpheneUI.Colors.TextMuted,
            FontAwesomeIcon.Clock, null, RowAccent(profiles, pair), 2, mediator,
            indexFromRight =>
            {
                switch (indexFromRight)
                {
                    case 2:
                        if (SpheneUI.Controls.GhostIconButton($"##req-open{uid}",
                                FontAwesomeIcon.User, size: ImGui.GetFrameHeight()))
                        {
                            mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: pair));
                        }
                        SpheneUI.AttachTooltip("Open Profile");
                        break;
                    case 1:
                        if (SpheneUI.Controls.GhostIconButton($"##req-cancel{uid}",
                                FontAwesomeIcon.Times, size: ImGui.GetFrameHeight(),
                                stateColor: ImGuiColors.DalamudRed))
                        {
                            _ = apiController.UserRemovePair(new(new(uid)));
                        }
                        SpheneUI.AttachTooltip("Cancel Request");
                        break;
                }
            });
    }

    /// <summary>One request row rendered through the shared friends-list row
    /// renderer - callers paint action buttons via <paramref name="drawAction"/>.
    /// </summary>
    private static void DrawRowCard(Pair pair, SpheneProfileManager profiles,
        string presence, Vector4 presenceColor, FontAwesomeIcon presenceIcon,
        IReadOnlyList<(FontAwesomeIcon Icon, Vector4 Color)>? avatarBadges,
        Vector4 accent, int actionCount, SpheneMediator mediator,
        Action<int> drawAction)
    {
        var uid = pair.UserData.UID;
        var scale = SpheneUI.Scale;
        var rowH = 46f * scale;
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();
        var actPad = 10f * scale;
        var actGap = 6f * scale;
        var actBtn = ImGui.GetFrameHeight();
        var actionsW = actPad + actBtn * actionCount + actGap * (actionCount - 1f);

        // The row button stops short of the action strip - an InvisibleButton submitted first would claim the hover id.
        ImGui.SetCursorScreenPos(pos);
        var rowId = ImGui.GetID($"##pairreq-{uid}");
        var clicked = ImGui.InvisibleButton($"##pairreq-{uid}",
            new Vector2(width - actionsW, rowH));
        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        var t = SpheneUI.Fx.HoverT(rowId, hovered);

        var profile = profiles.GetSpheneProfile(pair.UserData);
        var rowImage = pair.UserData.IsSupporter && profile.RowImageData.Value.Length > 0
            ? SpheneUI.Media.Animated($"reqrow:{uid}", profile.RowImageData.Value)
            : null;
        var displayName = !string.IsNullOrEmpty(pair.PlayerName)
            ? pair.PlayerName : pair.UserData.PreferredName;

        SpheneUI.Profile.FriendRow(drawList, pos, width, rowH,
            new SpheneUI.Profile.FriendRowContent(
                RequestAvatar(profiles, pair.UserData), displayName,
                presence, presenceColor, profile.StatusMessage, profile.IsNSFW,
                PresenceIcon: presenceIcon, AvatarBadges: avatarBadges),
            accent, hovered, t, profile.ProfileTheme.Value, rowImage,
            8f * scale, rightInset: actionsW, showChevron: false);

        if (clicked)
        {
            mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: pair));
        }

        using var actionScope = ImRaii.PushId($"req-actions-{uid}");
        for (var i = actionCount; i >= 1; i--)
        {
            ImGui.SetCursorScreenPos(new Vector2(
                pos.X + width - actPad - actBtn * i - actGap * (i - 1f),
                pos.Y + (rowH - actBtn) * 0.5f));
            drawAction(i);
        }
        ImGui.SetCursorScreenPos(pos + new Vector2(0f, rowH + 2f * scale));
    }

    private static Vector4 RowAccent(SpheneProfileManager profiles, Pair pair)
        => profiles.GetSpheneProfile(pair.UserData).ProfileTheme.Value
            .AccentColor(SpheneUI.Palette.SpheneGold);

    private static IDalamudTextureWrap? RequestAvatar(SpheneProfileManager profiles,
        API.Data.UserData user)
    {
        var data = profiles.GetAvatarProfile(user)?.ImageData.Value;
        return data is { Length: > 0 } bytes
            ? SpheneUI.Media.Texture($"pairreq:{user.UID}", bytes)
            : null;
    }
}
