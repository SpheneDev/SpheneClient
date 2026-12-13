using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Sphene.Interop.Ipc;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Panels;

/// <summary>One-per-session consent window shown when BypassEmote's live
/// bypass mode diverges from the configured Sphene preference - meaning the
/// mode was changed outside Sphene. Explains what EmoteSwap actually does,
/// offers to switch back to the preferred mode, to adopt the external choice
/// as the new preference, or to jump to the Sphene settings page where the
/// preference lives.</summary>
public sealed class BypassEmoteModePromptUi : WindowMediatorSubscriberBase
{
    private const int ModeDirectPlay = 0;
    private const int ModeEmoteSwap = 1;

    private readonly IpcManager _ipcManager;
    private readonly SpheneConfigService _configService;
    private int _actualMode = ModeEmoteSwap;

    public BypassEmoteModePromptUi(ILogger<BypassEmoteModePromptUi> logger,
        SpheneMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        IpcManager ipcManager,
        SpheneConfigService configService)
        : base(logger, mediator, "BypassEmote Mode###SpheneBypassEmoteModePrompt", performanceCollectorService)
    {
        _ipcManager = ipcManager;
        _configService = configService;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(460f * ImGuiHelpers.GlobalScale, 0f),
            MaximumSize = new Vector2(460f * ImGuiHelpers.GlobalScale, float.MaxValue),
        };
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize;

        Mediator.Subscribe<BypassEmoteModePromptMessage>(this, message =>
        {
            _actualMode = message.ActualMode;
            IsOpen = true;
            _logger.LogDebug("BypassEmote mode prompt opened: actual={actual}, preferred={preferred}",
                _actualMode, _configService.Current.BypassEmoteModePreference);
        });
    }

    protected override void DrawInternal()
    {
        var preferred = _configService.Current.BypassEmoteModePreference;
        var apiAvailable = _ipcManager.BypassEmote.APIAvailable;

        SpheneUI.Text.ColoredWrapped(
            $"BypassEmote is currently set to {ModeName(_actualMode)} - the mode was changed outside Sphene.",
            ImGuiColors.DalamudYellow);
        SpheneUI.Layout.VerticalSpace();

        SpheneUI.Text.Wrapped($"Direct Play{(preferred == ModeDirectPlay ? " (recommended)" : string.Empty)}");
        SpheneUI.Text.Bullet("Replays the real emote through Sphene for your pairs - exact animation, no Penumbra needed.");
        SpheneUI.Text.Bullet("Leaves your real emotes untouched - no swapped animations sticking around.");

        SpheneUI.Layout.VerticalSpace();
        SpheneUI.Text.Wrapped($"Emote Swap{(preferred == ModeEmoteSwap ? " (preferred in your settings)" : string.Empty)}");
        SpheneUI.Text.Bullet("Swaps the animation of a regular emote via Penumbra mods - requires Penumbra on your side and your pairs'.");
        SpheneUI.Text.Bullet("Swaps can persist on the emote they ride on, so emotes you legitimately play may show a different animation.");

        SpheneUI.Layout.VerticalSpace();
        SpheneUI.Layout.Separator();
        SpheneUI.Layout.VerticalSpace();

        using (ImRaii.Disabled(!apiAvailable))
        {
            if (SpheneUI.Controls.PrimaryButton($"Switch to {ModeName(preferred)}", FontAwesomeIcon.Check))
            {
                _ipcManager.BypassEmote.ApplyBypassMode(preferred);
                IsOpen = false;
            }
        }
        if (!apiAvailable)
        {
            SpheneUI.AttachTooltip("BypassEmote is not reachable right now.");
        }

        ImGui.SameLine();
        if (SpheneUI.Controls.Button($"Keep {ModeName(_actualMode)}"))
        {
            _ipcManager.BypassEmote.SetPreferredMode(_actualMode);
            _logger.LogInformation("BypassEmote mode preference adopted from plugin: {mode}", ModeName(_actualMode));
            IsOpen = false;
        }

        ImGui.SameLine();
        if (SpheneUI.Controls.Button("Open Settings", new Vector2(0, 0)))
        {
            Mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Settings,
                SettingsSub: (int)SettingsUi.SettingsPage.Home));
            IsOpen = false;
        }
        SpheneUI.AttachTooltip("Opens Sphene Settings - the preference lives in the plugins section on the overview page.");

        SpheneUI.Text.ColoredWrapped("Undecided? Closing this window keeps everything as is - Sphene will ask again next session.", ImGuiColors.DalamudGrey);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Mediator.UnsubscribeAll(this);
        }
        base.Dispose(disposing);
    }

    private static string ModeName(int mode)
        => mode == ModeEmoteSwap ? "Emote Swap" : "Direct Play";
}
