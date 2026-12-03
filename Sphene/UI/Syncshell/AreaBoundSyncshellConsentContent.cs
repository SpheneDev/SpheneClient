using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Sphene.API.Dto.Group;
using Sphene.UI.Components;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Syncshell;

/// <summary>Renders the shared area-bound syncshell consent composition.</summary>
public static class AreaBoundSyncshellConsentContent
{
    /// <summary>Fixed consent window width in base UI units.</summary>
    public const float WindowWidth = 732f;

    /// <summary>Fixed consent window height in base UI units.</summary>
    public const float WindowHeight = 406f;

    /// <summary>Draws the consent body and pinned action footer.</summary>
    public static void Draw(AreaBoundSyncshellConsentContentState state)
    {
        state.ResetActions();
        DrawBrandWatermark();
        var syncshell = state.Syncshell;
        var title = state.IsFirstCityRun
            ? $"Welcome to {CityDisplayName(syncshell)}"
            : "Join area syncshell";

        SpheneUI.Layout.PageHeader(title, "areaconsent", () =>
        {
            SpheneUI.Text.MutedWrapped(state.IsPublicCitySyncshell
                ? "One acceptance covers the public city syncshells in Limsa Lominsa, Gridania and Ul'dah across all worlds."
                : "Join the syncshell bound to this location - it pairs you with everyone inside it.",
                ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
        });

        var availableWidth = ImGui.GetContentRegionAvail().X;
        if (availableWidth >= 680f * SpheneUI.Scale)
        {
            DrawWideLayout(state);
        }
        else
        {
            DrawCompactLayout(state);
        }
    }

    private static void DrawWideLayout(AreaBoundSyncshellConsentContentState state)
    {
        var scale = SpheneUI.Scale;
        var available = ImGui.GetContentRegionAvail();
        var gap = 12f * scale;
        var minimumRightWidth = 380f * scale;
        var leftWidth = MathF.Max(250f * scale, available.X * 0.39f);
        leftWidth = MathF.Min(leftWidth, available.X - gap - minimumRightWidth);
        leftWidth = MathF.Max(220f * scale, leftWidth);
        var rightWidth = MathF.Max(260f * scale, available.X - leftWidth - gap);
        var columnsHeight = MathF.Max(160f * scale, available.Y);
        var origin = ImGui.GetCursorScreenPos();

        if (ImGui.BeginChild("##areaconsent-left", new Vector2(leftWidth, columnsHeight), false))
        {
            DrawInformationColumn(state);
        }
        ImGui.EndChild();

        ImGui.SetCursorScreenPos(origin + new Vector2(leftWidth + gap, 0f));
        if (ImGui.BeginChild("##areaconsent-right", new Vector2(rightWidth, columnsHeight), false,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            DrawRulesAndDecisionColumn(state);
        }
        ImGui.EndChild();
        ImGui.SetCursorScreenPos(origin + new Vector2(0f, columnsHeight));
    }

    private static void DrawCompactLayout(AreaBoundSyncshellConsentContentState state)
    {
        DrawInformationColumn(state, includeSettings: false);
        var footerHeight = EstimateDecisionFooterHeight(state, includeSettings: true);
        DrawRulesArea(state, footerHeight);
        PinToFooter(footerHeight);
        SpheneUI.Layout.Separator();
        DrawSettings(state);
        DrawRulesConsentToggle(state);
        DrawError(state);
        DrawActionButtons(state);
    }

    private static void DrawInformationColumn(AreaBoundSyncshellConsentContentState state, bool includeSettings = true)
    {
        var syncshell = state.Syncshell;
        if (state.IsFirstCityRun)
        {
            SpheneUI.Layout.Callout(
                "City syncshells are public area channels. You join while inside the city and leave automatically when departing.",
                FontAwesomeIcon.InfoCircle, SpheneUI.Palette.CrystalBlue,
                title: "First city syncshell");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }

        SpheneUI.Layout.SectionCard(() =>
        {
            SpheneUI.Text.Plain(syncshell.Group.AliasOrGID);
            SpheneUI.Text.Muted(state.IsPublicCitySyncshell
                ? "Public city syncshell · shared city consent"
                : $"Area syncshell · ID: {syncshell.Group.GID}");
            if (syncshell.IsLocked)
            {
                SpheneUI.Text.Colored("This syncshell is locked. Joining is disabled.", ImGuiColors.DalamudRed);
            }
        }, title: "Syncshell", icon: FontAwesomeIcon.Users);

        if (!includeSettings) return;

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        SpheneUI.Layout.Separator();
        DrawSettings(state);
    }

    private static void DrawSettings(AreaBoundSyncshellConsentContentState state)
    {
        var autoShowConsent = state.AutoShowConsent;
        if (SpheneUI.Controls.Toggle("Show area syncshell join prompts", ref autoShowConsent))
        {
            state.AutoShowConsent = autoShowConsent;
            state.SettingsChanged = true;
        }
        var enableCityJoinRequests = state.EnableCityJoinRequests;
        if (state.IsFirstCityRun && SpheneUI.Controls.Toggle("Enable city syncshell join requests", ref enableCityJoinRequests))
        {
            state.EnableCityJoinRequests = enableCityJoinRequests;
            state.SettingsChanged = true;
        }
    }

    private static void DrawRulesAndDecisionColumn(AreaBoundSyncshellConsentContentState state)
    {
        var footerHeight = EstimateDecisionFooterHeight(state, includeSettings: false);
        DrawRulesArea(state, footerHeight);
        PinToFooter(footerHeight);
        SpheneUI.Layout.Separator();
        DrawRulesConsentToggle(state);
        DrawError(state);
        DrawActionButtons(state);
    }

    private static void DrawRulesArea(AreaBoundSyncshellConsentContentState state, float footerHeight)
    {
        var syncshell = state.Syncshell;
        if (!state.RequiresRulesAcceptance || string.IsNullOrEmpty(syncshell.Settings.JoinRules))
        {
            state.RulesAccepted = true;
            SpheneUI.Layout.Callout("This syncshell does not define additional rules.",
                FontAwesomeIcon.InfoCircle, SpheneUI.Palette.CrystalBlue, title: "Rules");
            return;
        }

        SpheneUI.Text.SectionHeader("Rules");
        var availableHeight = ImGui.GetContentRegionAvail().Y;
        var rulesHeight = MathF.Max(72f * SpheneUI.Scale, availableHeight - footerHeight);
        if (SpheneUI.Layout.BeginScrollArea("RulesText", new Vector2(0, rulesHeight), border: true,
                contentPadding: new Vector2(10f, 8f) * SpheneUI.Scale))
        {
            MarkdownRenderer.RenderMarkdown(syncshell.Settings.JoinRules);
        }
        SpheneUI.Layout.EndScrollArea();
    }

    private static float EstimateDecisionFooterHeight(AreaBoundSyncshellConsentContentState state, bool includeSettings)
    {
        var buttonHeight = ImGui.GetFrameHeight();
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var separatorHeight = SpheneUI.Metrics.Gap * 2f + SpheneUI.Scale;
        var height = separatorHeight + spacing + buttonHeight + spacing + buttonHeight + spacing * 2f;
        if (includeSettings)
        {
            height += buttonHeight + spacing;
            if (state.IsFirstCityRun) height += buttonHeight + spacing;
        }
        if (!string.IsNullOrEmpty(state.ErrorMessage))
        {
            height += ImGui.GetTextLineHeightWithSpacing() + 16f * SpheneUI.Scale + spacing;
        }
        return height;
    }

    private static void PinToFooter(float footerHeight)
    {
        var remainingSpace = ImGui.GetContentRegionAvail().Y - footerHeight;
        if (remainingSpace > 0)
        {
            ImGui.Dummy(new Vector2(0, remainingSpace));
        }
    }

    private static void DrawRulesConsentToggle(AreaBoundSyncshellConsentContentState state)
    {
        var syncshell = state.Syncshell;
        if (!state.RequiresRulesAcceptance || string.IsNullOrEmpty(syncshell.Settings.JoinRules)) return;

        var rulesAccepted = state.RulesAccepted;
        if (SpheneUI.Controls.Toggle(state.IsPublicCitySyncshell
                ? "I accept the city syncshell rules"
                : "I accept the rules and agree to follow them", ref rulesAccepted))
        {
            state.RulesAccepted = rulesAccepted;
        }
    }

    private static void DrawError(AreaBoundSyncshellConsentContentState state)
    {
        if (!string.IsNullOrEmpty(state.ErrorMessage))
        {
            SpheneUI.Layout.Callout(state.ErrorMessage, FontAwesomeIcon.ExclamationTriangle, SpheneUI.Colors.Danger);
        }
    }

    private static void DrawActionButtons(AreaBoundSyncshellConsentContentState state)
    {
        var syncshell = state.Syncshell;
        var canAccept = !syncshell.IsLocked && (!state.RequiresRulesAcceptance || state.RulesAccepted);
        var buttonSize = new Vector2((SpheneUI.Controls.BoundedAvailX() - ImGui.GetStyle().ItemSpacing.X) * 0.5f, 0f);
        if (SpheneUI.Controls.PrimaryButton("Accept and Join", FontAwesomeIcon.Check, size: buttonSize, enabled: canAccept))
        {
            state.AcceptClicked = true;
        }
        if (!canAccept)
        {
            SpheneUI.AttachTooltip(syncshell.IsLocked
                ? "This syncshell is locked. Joining is disabled."
                : "You must accept the rules to join this syncshell");
        }
        ImGui.SameLine();
        if (SpheneUI.Controls.Button("Not Now", buttonSize))
        {
            state.DeclineClicked = true;
        }
    }

    private static string CityDisplayName(AreaBoundSyncshellDto syncshell)
    {
        var alias = syncshell.Group.AliasOrGID;
        var firstSeparator = alias.IndexOf(' ', StringComparison.Ordinal);
        return firstSeparator > 0 ? alias[..firstSeparator] : alias;
    }
    private static void DrawBrandWatermark()
    {
        var logo = SpheneBrandIcons.SpheneLogo();
        if (logo == null) return;

        var windowMin = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var side = MathF.Min(windowSize.X * 0.58f, windowSize.Y * 0.58f);
        if (side < 80f) return;

        var center = windowMin + new Vector2(windowSize.X * 0.76f, windowSize.Y * 0.42f);
        var half = new Vector2(side * 0.5f);
        var tint = new Vector4(1f, 1f, 1f, 0.055f);
        SpheneUI.Media.ImageInRect(ImGui.GetWindowDrawList(), logo,
            center - half, center + half, ImageFit.Stretch, tint);
    }

}
