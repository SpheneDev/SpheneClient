using System.Numerics;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Sphene.UI.Design;

public class ThemeConfiguration
{
    /// <summary>Shallow field copy; nested reference types stay shared.</summary>

    // General Theme Settings
    public float WindowRounding { get; set; } = 10.0f;
    public float ChildRounding { get; set; } = 8.0f;
    public float PopupRounding { get; set; } = 8.0f;
    public float FrameRounding { get; set; } = 8.0f;
    public float ScrollbarRounding { get; set; } = 4.0f;
    public float GrabRounding { get; set; } = 4.0f;
    public float TabRounding { get; set; } = 6.0f;
    
    // CompactUI Specific Settings
    public float CompactWindowRounding { get; set; } = 12.0f;
    public float CompactChildRounding { get; set; } = 12.0f;
    public float CompactPopupRounding { get; set; } = 12.0f;
    public float CompactFrameRounding { get; set; } = 8.0f;
    public float CompactScrollbarRounding { get; set; } = 8.0f;
    public float CompactGrabRounding { get; set; } = 8.0f;
    public float CompactTabRounding { get; set; } = 8.0f;
    public float CompactHeaderRounding { get; set; } = 6.0f;
    
    // Spacing Settings
    public Vector2 WindowPadding { get; set; } = new(16.0f, 12.0f);
    public Vector2 FramePadding { get; set; } = new(6.0f, 3.0f);
    public Vector2 ItemSpacing { get; set; } = new(6.0f, 4.0f);
    public Vector2 ItemInnerSpacing { get; set; } = new(4.0f, 3.0f);
    public float IndentSpacing { get; set; } = 20.0f;
    
    // CompactUI Specific Spacing and Sizing
    public Vector2 CompactWindowPadding { get; set; } = new(8.0f, 8.0f);
    public Vector2 CompactFramePadding { get; set; } = new(4.0f, 3.0f);
    public Vector2 CompactItemSpacing { get; set; } = new(8.0f, 4.0f);
    public Vector2 CompactItemInnerSpacing { get; set; } = new(4.0f, 4.0f);
    public Vector2 CompactCellPadding { get; set; } = new(4.0f, 2.0f);
    public Vector2 CompactChildPadding { get; set; } = new(8.0f, 8.0f);
    public float CompactPairListSeparatorPadding { get; set; } = 0.0f;
    public float CompactPairListContentPadding { get; set; } = 8.0f;
    // Horizontal inset of pair-row content (avatar, buttons) inside the row.
    public float CompactPairRowContentPadding { get; set; } = 4.0f;
    // Pair-row corner radius; -1 = subtle auto corners (child radius capped
    // low so rows stay rounded rectangles instead of reading as capsules).
    public float CompactPairRowRounding { get; set; } = -1.0f;
    // Pair-row hover fill · kept independent from the global CompactHover so
    // list rows can stay subtle while buttons keep a stronger highlight.
    public Vector4 CompactPairRowHover { get; set; } = new(0.55f, 0.62f, 0.85f, 0.10f);
    public float CompactIndentSpacing { get; set; } = 21.0f;
    public float CompactScrollbarSize { get; set; } = 14.0f;
    public float CompactGrabMinSize { get; set; } = 10.0f;
    
    // CompactUI Specific Text Alignment
    public Vector2 CompactButtonTextAlign { get; set; } = new(0.5f, 0.5f);
    public Vector2 CompactSelectableTextAlign { get; set; } = new(0.0f, 0.0f);
    
    // CompactUI Specific Border Thickness
    public float CompactWindowBorderSize { get; set; } = 0.0f;
    public float CompactChildBorderSize { get; set; } = 1.0f;
    public float CompactPopupBorderSize { get; set; } = 1.0f;
    public float CompactFrameBorderSize { get; set; } = 0.0f;
    
    // CompactUI Specific Tooltip and Context Menu Settings
    public float CompactTooltipRounding { get; set; } = 8.0f;
    public float CompactTooltipBorderSize { get; set; } = 1.0f;
    public Vector2 CompactTooltipPadding { get; set; } = new(10.0f, 8.0f);
    public float CompactContextMenuRounding { get; set; } = 8.0f;
    public float CompactContextMenuBorderSize { get; set; } = 1.0f;
    
    // Progress Bar Preview Settings
    [JsonIgnore]
    public bool ShowProgressBarPreview { get; set; } = false;
    [JsonIgnore]
    public float ProgressBarPreviewFill { get; set; } = 75.0f; // 0-100%
    
    // Update Hint Preview/Control
    [JsonIgnore]
    [ThemeRuntime]
    public bool ForceShowUpdateHint { get; set; } = false;
    public Vector4 CompactUpdateHintColor { get; set; } = new(1.0f, 0.8f, 0.2f, 1.0f);
    public float CompactUpdateHintHeight { get; set; } = 28.0f;
    public float CompactUpdateHintPaddingY { get; set; } = 4.0f;
    
    // Progress Bar Appearance Settings
    public float ProgressBarRounding { get; set; } = 4.0f;
    public float CompactProgressBarHeight { get; set; } = 20.0f;
    public float CompactProgressBarWidth { get; set; } = 200.0f;
    public Vector4 CompactProgressBarBackground { get; set; } = new(0.1f, 0.1f, 0.15f, 0.8f);
    public Vector4 CompactProgressBarForeground { get; set; } = new(0.2f, 0.4f, 0.8f, 1.0f);
    public Vector4 CompactProgressBarBorder { get; set; } = new(0.3f, 0.3f, 0.4f, 1.0f);
    public bool ProgressBarUseGradient { get; set; } = false;
    public Vector4 ProgressBarGradientStart { get; set; } = new(0.55f, 0.36f, 0.97f, 1.0f);
    public Vector4 ProgressBarGradientEnd { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);
    
    // Transmission Progress Bar Settings (bars under players)
    public float TransmissionBarRounding { get; set; } = 2.0f;
    public float CompactTransmissionBarHeight { get; set; } = 8.0f;
    public float CompactTransmissionBarWidth { get; set; } = 120.0f;
    public bool AutoTransmissionBarWidth { get; set; } = true;
    public Vector4 CompactTransmissionBarBackground { get; set; } = new(0.1f, 0.1f, 0.15f, 0.8f);
    public Vector4 CompactTransmissionBarForeground { get; set; } = new(0.3f, 0.6f, 0.9f, 1.0f);
    public Vector4 CompactTransmissionBarBorder { get; set; } = new(0.3f, 0.3f, 0.4f, 1.0f);
    public bool TransmissionUseGradient { get; set; } = true;
    public Vector4 TransmissionGradientStart { get; set; } = new(0.2f, 0.5f, 0.9f, 1.0f);
    public Vector4 TransmissionGradientEnd { get; set; } = new(0.3f, 0.7f, 1.0f, 1.0f);
    
    // Separate per-bar styling toggle
    public bool SeparateTransmissionBarStyles { get; set; } = true;
    
    // Upload bar specific settings
    public float UploadTransmissionBarRounding { get; set; } = 4.0f;
    public float UploadTransmissionBarHeight { get; set; } = 12.0f;
    public Vector4 UploadTransmissionBarBackground { get; set; } = new(0.1f, 0.1f, 0.15f, 0.8f);
    public Vector4 UploadTransmissionBarForeground { get; set; } = new(0.2f, 0.5f, 0.9f, 1.0f);
    public Vector4 UploadTransmissionBarBorder { get; set; } = new(0.3f, 0.3f, 0.4f, 1.0f);
    public Vector4 UploadTransmissionGradientStart { get; set; } = new(0.483f, 0.200f, 0.900f, 1.000f);
    public Vector4 UploadTransmissionGradientEnd { get; set; } = new(1.000f, 0.610f, 0.300f, 1.000f);
    
    // Download bar specific settings
    public float DownloadTransmissionBarRounding { get; set; } = 4.0f;
    public float DownloadTransmissionBarHeight { get; set; } = 12.0f;
    public Vector4 DownloadTransmissionBarBackground { get; set; } = new(0.1f, 0.1f, 0.15f, 0.8f);
    public Vector4 DownloadTransmissionBarForeground { get; set; } = new(0.3f, 0.6f, 0.9f, 1.0f);
    public Vector4 DownloadTransmissionBarBorder { get; set; } = new(0.3f, 0.3f, 0.4f, 1.0f);
    public Vector4 DownloadTransmissionGradientStart { get; set; } = new(0.482f, 0.200f, 0.902f, 1.000f);
    public Vector4 DownloadTransmissionGradientEnd { get; set; } = new(0.300f, 1.000f, 0.803f, 1.000f);
    
    // Transmission Preview Controls (CompactUI preview location)
    [JsonIgnore]
    public bool ShowTransmissionPreview { get; set; } = false;
    [JsonIgnore]
    public float TransmissionPreviewUploadFill { get; set; } = 60.0f; // 0-100%
    [JsonIgnore]
    public float TransmissionPreviewDownloadFill { get; set; } = 40.0f; // 0-100%
    
    // Window Background Blur (Dalamud blur-behind, main viewport only)
    public bool EnableWindowBlur { get; set; } = true;
    public float WindowBlurStrength { get; set; } = 0.05f;
    public bool CompactEnableWindowBlur { get; set; } = true;
    public float CompactWindowBlurStrength { get; set; } = 0.05f;

    // Border Settings
    public float WindowBorderSize { get; set; } = 0f;
    public float ChildBorderSize { get; set; } = 0f;
    public float PopupBorderSize { get; set; } = 1.5f;
    public float FrameBorderSize { get; set; } = 0.0f;
    
    // Scrollbar Settings
    public float ScrollbarSize { get; set; } = 16.0f;
    public float GrabMinSize { get; set; } = 12.0f;
    
    // Basic Color Settings (as Vector4 for RGBA)
    public Vector4 PrimaryDark { get; set; } = new(0.1f, 0.1f, 0.15f, 0.8f);
    public Vector4 SecondaryDark { get; set; } = new(0.15f, 0.15f, 0.2f, 0.8f);
    public Vector4 AccentBlue { get; set; } = new(0.545f, 0.361f, 0.965f, 1.0f);
    public Vector4 AccentCyan { get; set; } = new(0.659f, 0.333f, 0.969f, 1.0f);
    public Vector4 TextPrimary { get; set; } = new(0.9f, 0.9f, 0.9f, 1.0f);
    public Vector4 TextSecondary { get; set; } = new(0.7f, 0.7f, 0.7f, 1.0f);
    public Vector4 Border { get; set; } = new(0.3f, 0.3f, 0.4f, 1.0f);
    public Vector4 Hover { get; set; } = new(0.42f, 0.28f, 0.75f, 1.0f);
    public Vector4 Active { get; set; } = new(0.55f, 0.36f, 0.97f, 1.0f);
    public Vector4 HeaderBg { get; set; } = new(0.55f, 0.36f, 0.97f, 0.0f);
    
    // Extended Color Settings for complete customization
    // Window Colors
    public Vector4 WindowBg { get; set; } = new(0.06f, 0.06f, 0.07f, 0.94f);
    public Vector4 ChildBg { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    public Vector4 PopupBg { get; set; } = new(0.08f, 0.08f, 0.08f, 0.94f);
    public Vector4 BorderShadow { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    
    // Frame Colors
    public Vector4 FrameBg { get; set; } = new(0.27f, 0.20f, 0.45f, 0.54f);
    public Vector4 FrameBgHovered { get; set; } = new(0.66f, 0.33f, 0.97f, 0.40f);
    public Vector4 FrameBgActive { get; set; } = new(0.66f, 0.33f, 0.97f, 0.67f);
    
    // Title Bar Colors
    public Vector4 TitleBg { get; set; } = new(0.04f, 0.04f, 0.04f, 1.0f);
    public Vector4 TitleBgActive { get; set; } = new(0.30f, 0.22f, 0.50f, 1.0f);
    public Vector4 TitleBgCollapsed { get; set; } = new(0.0f, 0.0f, 0.0f, 0.51f);
    
    // Menu Colors
    public Vector4 MenuBarBg { get; set; } = new(0.14f, 0.14f, 0.14f, 1.0f);
    
    // Scrollbar Colors
    public Vector4 ScrollbarBg { get; set; } = new(0.02f, 0.02f, 0.02f, 0.53f);
    public Vector4 ScrollbarGrab { get; set; } = new(0.31f, 0.31f, 0.31f, 1.0f);
    public Vector4 ScrollbarGrabHovered { get; set; } = new(0.41f, 0.41f, 0.41f, 1.0f);
    public Vector4 ScrollbarGrabActive { get; set; } = new(0.51f, 0.51f, 0.51f, 1.0f);
    
    // Check Mark Colors
    public Vector4 CheckMark { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);

    // Slider Colors
    public Vector4 SliderGrab { get; set; } = new(0.55f, 0.36f, 0.92f, 1.0f);
    public Vector4 SliderGrabActive { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);

    // Button Colors
    public Vector4 Button { get; set; } = new(0.66f, 0.33f, 0.97f, 0.40f);
    public Vector4 ButtonHovered { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);
    public Vector4 ButtonActive { get; set; } = new(0.55f, 0.30f, 0.95f, 1.0f);

    // Header Colors
    public Vector4 Header { get; set; } = new(0.66f, 0.33f, 0.97f, 0.31f);
    public Vector4 HeaderHovered { get; set; } = new(0.66f, 0.33f, 0.97f, 0.80f);
    public Vector4 HeaderActive { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);
    
    // Separator Colors
    public Vector4 Separator { get; set; } = new(0.43f, 0.43f, 0.50f, 0.50f);
    public Vector4 SeparatorHovered { get; set; } = new(0.55f, 0.36f, 0.97f, 0.78f);
    public Vector4 SeparatorActive { get; set; } = new(0.55f, 0.36f, 0.97f, 1.0f);
    
    // Resize Grip Colors
    public Vector4 ResizeGrip { get; set; } = new(0.66f, 0.33f, 0.97f, 0.20f);
    public Vector4 ResizeGripHovered { get; set; } = new(0.66f, 0.33f, 0.97f, 0.67f);
    public Vector4 ResizeGripActive { get; set; } = new(0.66f, 0.33f, 0.97f, 0.95f);

    // Tab Colors
    public Vector4 Tab { get; set; } = new(0.36f, 0.24f, 0.60f, 0.86f);
    public Vector4 TabHovered { get; set; } = new(0.66f, 0.33f, 0.97f, 0.80f);
    public Vector4 TabActive { get; set; } = new(0.45f, 0.28f, 0.75f, 1.0f);
    public Vector4 TabUnfocused { get; set; } = new(0.07f, 0.10f, 0.15f, 0.97f);
    public Vector4 TabUnfocusedActive { get; set; } = new(0.28f, 0.20f, 0.45f, 1.0f);
    
    // Table Colors
    public Vector4 TableHeaderBg { get; set; } = new(0.19f, 0.19f, 0.20f, 1.0f);
    public Vector4 TableBorderStrong { get; set; } = new(0.31f, 0.31f, 0.35f, 1.0f);
    public Vector4 TableBorderLight { get; set; } = new(0.23f, 0.23f, 0.25f, 1.0f);
    public Vector4 TableRowBg { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    public Vector4 TableRowBgAlt { get; set; } = new(1.0f, 1.0f, 1.0f, 0.06f);
    
    // Text Colors
    public Vector4 TextDisabled { get; set; } = new(0.5f, 0.5f, 0.5f, 1.0f);
    public Vector4 TextSelectedBg { get; set; } = new(0.66f, 0.33f, 0.97f, 0.35f);
    
    // Drag Drop Colors
    public Vector4 DragDropTarget { get; set; } = new(1.0f, 1.0f, 0.0f, 0.90f);
    
    // Navigation Colors
    public Vector4 NavHighlight { get; set; } = new(0.66f, 0.33f, 0.97f, 1.0f);
    public Vector4 NavWindowingHighlight { get; set; } = new(1.0f, 1.0f, 1.0f, 0.70f);
    public Vector4 NavWindowingDimBg { get; set; } = new(0.80f, 0.80f, 0.80f, 0.20f);
    
    // Modal Colors
    public Vector4 ModalWindowDimBg { get; set; } = new(0.80f, 0.80f, 0.80f, 0.35f);
    
    // CompactUI Specific Colors (separate from normal windows)
    public Vector4 CompactWindowBg { get; set; } = new(0.08f, 0.08f, 0.12f, 0.9f);
    public Vector4 CompactChildBg { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    public Vector4 CompactPopupBg { get; set; } = new(0.1f, 0.1f, 0.15f, 0.95f);
    public Vector4 CompactTitleBg { get; set; } = new(0.06f, 0.06f, 0.1f, 1.0f);
    public Vector4 CompactTitleBgActive { get; set; } = new(0.1f, 0.2f, 0.4f, 1.0f);
    public Vector4 CompactFrameBg { get; set; } = new(0.12f, 0.2f, 0.35f, 0.6f);
    public Vector4 CompactButton { get; set; } = new(0.1f, 0.15f, 0.25f, 0.8f);
    public Vector4 CompactButtonHovered { get; set; } = new(0.15f, 0.25f, 0.4f, 0.9f);
    public Vector4 CompactButtonActive { get; set; } = new(0.2f, 0.35f, 0.55f, 1.0f);
    public Vector4 CompactHeaderBg { get; set; } = new(0.08f, 0.15f, 0.3f, 0.8f); // Window header with buttons
    public Vector4 CompactControlPanelBg { get; set; } = new(0.08f, 0.15f, 0.3f, 0.8f); // Header card with UID/Incognito
    public Vector4 CompactBorder { get; set; } = new(0.3f, 0.5f, 0.8f, 0.8f);
    public Vector4 CompactText { get; set; } = new(0.9f, 0.9f, 0.9f, 1.0f);
    public Vector4 CompactTextSecondary { get; set; } = new(0.7f, 0.7f, 0.7f, 1.0f);
    public Vector4 CompactAccent { get; set; } = new(0.2f, 0.4f, 0.8f, 1.0f);
    public Vector4 CompactHover { get; set; } = new(0.3f, 0.5f, 0.9f, 0.8f);
    public Vector4 CompactActive { get; set; } = new(0.4f, 0.6f, 1.0f, 0.9f);
    public Vector4 CompactHeaderText { get; set; } = new(0.8f, 0.6f, 0.2f, 1.0f); // Golden header text for CompactUI

    // CompactUI Specific Status Colors
    public Vector4 CompactServerStatusConnected { get; set; } = new(0.2f, 0.8f, 0.4f, 1.0f); // Green for connected
    public Vector4 CompactServerStatusWarning { get; set; } = new(1.0f, 0.8f, 0.2f, 1.0f); // Yellow for warnings
    public Vector4 CompactServerStatusError { get; set; } = new(0.8f, 0.2f, 0.2f, 1.0f); // Red for errors
    
    // CompactUI Action Button Colors (for syncshell buttons, etc.)
    public Vector4 CompactActionButton { get; set; } = new(0.15f, 0.3f, 0.6f, 0.8f); // Blue action buttons
    public Vector4 CompactActionButtonHovered { get; set; } = new(0.2f, 0.4f, 0.7f, 0.9f); // Lighter blue on hover
    public Vector4 CompactActionButtonActive { get; set; } = new(0.25f, 0.5f, 0.8f, 1.0f); // Even lighter blue when pressed
    
    // CompactUI Syncshell Button Colors (separate from general action buttons)
    public Vector4 CompactSyncshellButton { get; set; } = new(0.3f, 0.5f, 0.9f, 0.4f); // Syncshell buttons
    public Vector4 CompactSyncshellButtonHovered { get; set; } = new(0.4f, 0.6f, 1.0f, 0.6f); // Syncshell buttons on hover
    public Vector4 CompactSyncshellButtonActive { get; set; } = new(0.5f, 0.7f, 1.0f, 0.8f); // Syncshell buttons when pressed
    
    // CompactUI Navigation and Header Text Colors
    public Vector4 CompactPanelTitleText { get; set; } = new(0.8f, 0.6f, 0.2f, 1.0f); // Golden panel title text
    public Vector4 CompactConnectedText { get; set; } = new(0.7f, 0.9f, 0.7f, 1.0f); // Light green for connected pairs count
    
    // CompactUI Syncshell State Text Colors
    public Vector4 CompactAllSyncshellsText { get; set; } = new(0.9f, 0.9f, 0.9f, 1.0f); // White for "All Syncshells" text
    public Vector4 CompactOfflinePausedText { get; set; } = new(0.8f, 0.6f, 0.4f, 1.0f); // Orange for "Offline / Paused by other" text
    public Vector4 CompactOfflineSyncshellText { get; set; } = new(0.7f, 0.5f, 0.5f, 1.0f); // Light red for "Offline Syncshell Users" text
    public Vector4 CompactVisibleText { get; set; } = new(0.6f, 0.9f, 0.6f, 1.0f); // Light green for "Visible" text
    public Vector4 CompactPairsText { get; set; } = new(0.8f, 0.8f, 1.0f, 1.0f); // Light blue for "Pairs" text
    
    // CompactUI-only overrides for colors that normally come from the general theme.
    // Defaults mirror the general-theme values so the default look stays identical.
    public Vector4 CompactBorderShadow { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    public Vector4 CompactTitleBgCollapsed { get; set; } = new(0.0f, 0.0f, 0.0f, 0.51f);
    public Vector4 CompactMenuBarBg { get; set; } = new(0.14f, 0.14f, 0.14f, 1.0f);
    public Vector4 CompactTextSelectedBg { get; set; } = new(0.26f, 0.59f, 0.98f, 0.35f);
    public Vector4 CompactScrollbarBg { get; set; } = new(0.02f, 0.02f, 0.02f, 0.53f);
    public Vector4 CompactSeparator { get; set; } = new(0.43f, 0.43f, 0.50f, 0.50f);
    public Vector4 CompactSeparatorHovered { get; set; } = new(0.10f, 0.40f, 0.75f, 0.78f);
    public Vector4 CompactSeparatorActive { get; set; } = new(0.10f, 0.40f, 0.75f, 1.00f);
    public Vector4 CompactTab { get; set; } = new(0.18f, 0.35f, 0.58f, 0.86f);
    public Vector4 CompactTabUnfocused { get; set; } = new(0.07f, 0.10f, 0.15f, 0.97f);
    public Vector4 CompactTabUnfocusedActive { get; set; } = new(0.14f, 0.26f, 0.42f, 1.0f);
    public Vector4 CompactTableHeaderBg { get; set; } = new(0.19f, 0.19f, 0.20f, 1.0f);
    public Vector4 CompactTableRowBg { get; set; } = new(0.0f, 0.0f, 0.0f, 0.0f);
    public Vector4 CompactTableRowBgAlt { get; set; } = new(1.0f, 1.0f, 1.0f, 0.06f);
    public Vector4 CompactDragDropTarget { get; set; } = new(1.0f, 1.0f, 0.0f, 0.90f);
    public Vector4 CompactNavWindowingHighlight { get; set; } = new(1.0f, 1.0f, 1.0f, 0.70f);
    public Vector4 CompactNavWindowingDimBg { get; set; } = new(0.80f, 0.80f, 0.80f, 0.20f);
    public Vector4 CompactModalWindowDimBg { get; set; } = new(0.80f, 0.80f, 0.80f, 0.35f);

    // CompactUI Header Settings
    public bool CompactShowImGuiHeader { get; set; } = false; // Show ImGui header instead of custom header
    
    // Event to notify when theme changes
    public event Action? ThemeChanged;

    // Per-button style overrides
    public Dictionary<string, ButtonStyleOverride> ButtonStyles { get; set; } = new(StringComparer.Ordinal);

    // === ICON THEME SETTINGS (persisted with theme) ===
    public float IconGlobalAlpha { get; set; } = 1.0f;
    public float IconRainbowSpeed { get; set; } = 1.0f;

    public bool IconShowModTransferBadge { get; set; } = true;
    public bool IconShowPairRequestBadge { get; set; } = true;
    public bool IconShowNotificationBadge { get; set; } = true;

    // PERMANENT (Background) Event
    public uint IconPermColor { get; set; } = 0xFFE86699u;
    public float IconPermAlpha { get; set; } = 0.3f;
    public bool IconPermEffectPulse { get; set; } = true;
    public bool IconPermEffectGlow { get; set; } = true;
    public bool IconPermEffectBounce { get; set; } = false;
    public bool IconPermEffectRainbow { get; set; } = false;
    public float IconPermPulseMinRadius { get; set; } = 0.46f;
    public float IconPermPulseMaxRadius { get; set; } = 0.6f;
    public float IconPermGlowIntensity { get; set; } = 0.3f;
    public float IconPermGlowRadius { get; set; } = 1.2f;
    public float IconPermBounceIntensity { get; set; } = 0.12f;
    public float IconPermBounceSpeed { get; set; } = 1.5f;

    // MOD TRANSFER Event
    public uint IconModTransferColor { get; set; } = 0xFFE00060u;
    public float IconModTransferAlpha { get; set; } = 0.6f;
    public bool IconModTransferEffectPulse { get; set; } = true;
    public bool IconModTransferEffectGlow { get; set; } = false;
    public bool IconModTransferEffectBounce { get; set; } = false;
    public bool IconModTransferEffectRainbow { get; set; } = true;
    public float IconModTransferPulseMinRadius { get; set; } = 0.46f;
    public float IconModTransferPulseMaxRadius { get; set; } = 0.6f;
    public float IconModTransferGlowIntensity { get; set; } = 0.6f;
    public float IconModTransferGlowRadius { get; set; } = 1.2f;
    public float IconModTransferBounceIntensity { get; set; } = 0.12f;
    public float IconModTransferBounceSpeed { get; set; } = 1.5f;

    // PAIR REQUEST Event
    public uint IconPairRequestColor { get; set; } = 0xFFB469FFu;
    public float IconPairRequestAlpha { get; set; } = 0.6f;
    public bool IconPairRequestEffectPulse { get; set; } = true;
    public bool IconPairRequestEffectGlow { get; set; } = false;
    public bool IconPairRequestEffectBounce { get; set; } = false;
    public bool IconPairRequestEffectRainbow { get; set; } = true;
    public float IconPairRequestPulseMinRadius { get; set; } = 0.46f;
    public float IconPairRequestPulseMaxRadius { get; set; } = 0.6f;
    public float IconPairRequestGlowIntensity { get; set; } = 0.6f;
    public float IconPairRequestGlowRadius { get; set; } = 1.2f;
    public float IconPairRequestBounceIntensity { get; set; } = 0.12f;
    public float IconPairRequestBounceSpeed { get; set; } = 1.5f;

    // NOTIFICATION (General) Event
    public uint IconNotificationColor { get; set; } = 0xFF0099FFu;
    public float IconNotificationAlpha { get; set; } = 0.6f;
    public bool IconNotificationEffectPulse { get; set; } = true;
    public bool IconNotificationEffectGlow { get; set; } = false;
    public bool IconNotificationEffectBounce { get; set; } = false;
    public bool IconNotificationEffectRainbow { get; set; } = true;
    public float IconNotificationPulseMinRadius { get; set; } = 0.46f;
    public float IconNotificationPulseMaxRadius { get; set; } = 0.6f;
    public float IconNotificationGlowIntensity { get; set; } = 0.6f;
    public float IconNotificationGlowRadius { get; set; } = 1.2f;
    public float IconNotificationBounceIntensity { get; set; } = 0.12f;
    public float IconNotificationBounceSpeed { get; set; } = 1.5f;

    // Icon event durations (seconds, 0 = never expire)
    public int IconModTransferEffectDurationSeconds { get; set; } = 60;
    public int IconPairRequestEffectDurationSeconds { get; set; } = 60;
    public int IconNotificationEffectDurationSeconds { get; set; } = 60;
    public int IconModTransferBadgeDurationSeconds { get; set; } = 60;
    public int IconPairRequestBadgeDurationSeconds { get; set; } = 60;
    public int IconNotificationBadgeDurationSeconds { get; set; } = 60;

    // Method to trigger theme change notification
    public void NotifyThemeChanged()
    {
        ThemeChanged?.Invoke();
    }

    private static readonly PropertyInfo[] ThemeProperties = typeof(ThemeConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite)
        .ToArray();

    /// <summary>
    /// Copies every theme property from <paramref name="source"/> into this instance.
    /// Properties marked with <see cref="ThemeRuntimeAttribute"/> are skipped, and
    /// <see cref="ButtonStyles"/> is deep-copied so presets are never shared by reference.
    /// </summary>
    public void ApplyFrom(ThemeConfiguration source) => ApplyFrom(source, includeRuntime: false);

    private void ApplyFrom(ThemeConfiguration source, bool includeRuntime)
    {
        foreach (var prop in ThemeProperties)
        {
            if (!includeRuntime && prop.GetCustomAttribute<ThemeRuntimeAttribute>() is not null) continue;

            if (prop.PropertyType == typeof(Dictionary<string, ButtonStyleOverride>))
            {
                var dict = (Dictionary<string, ButtonStyleOverride>?)prop.GetValue(source);
                prop.SetValue(this, dict?.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal)
                    ?? new Dictionary<string, ButtonStyleOverride>(StringComparer.Ordinal));
                continue;
            }

            prop.SetValue(this, prop.GetValue(source));
        }
    }

    // Create a copy of the current configuration
    public ThemeConfiguration Clone()
    {
        var clone = new ThemeConfiguration();
        clone.ApplyFrom(this, includeRuntime: true);
        return clone;
    }

    // Reset to the property-declared default values
    public void ResetToDefaults()
    {
        ApplyFrom(new ThemeConfiguration());
        NotifyThemeChanged();
    }
}
