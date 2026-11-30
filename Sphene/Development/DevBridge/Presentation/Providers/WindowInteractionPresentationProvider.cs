using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the live window/surface interaction state into the
/// generalized window-interaction provider. One record per tracked window
/// instance; the CompactUI record carries its surface-specific detail as a
/// typed <see cref="PresentationCompactUiState"/> extension so the provider
/// stays the single source of CompactUI interaction state. Owner clicks in
/// game must be mirrored into the workbench rendering, so changes reported
/// by the interaction sink mark this provider dirty outside of mediator
/// messages.</summary>
[PresentationDependency("cui.open-tags")]
[PresentationDependency("cui.window-fold")]
[PresentationDependency("cui.scroll")]
[PresentationDependency("cui.top-tab")]
[PresentationDependency("cui.filter-text")]
[PresentationDependency("cui.popups")]
[PresentationDependency("cui.name-mode")]
[PresentationDependency("cui.note-edit")]
[PresentationDependency("cui.popout")]
[PresentationDependency("cui.add-pair-draft")]
[PresentationDependency("cui.window-state")]
[PresentationDependency("window.open-state")]
[PresentationDependency("window.unsaved-indicators")]
[PresentationDependency("cui.add-pair-validation")]
[PresentationDependency("cui.global-controls")]
[PresentationDependency("cui.incognito-cooldown")]
[PresentationDependency("window.extension-registry")]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
[PresentationTrigger(typeof(CompactUiChange))]
internal sealed class WindowInteractionPresentationProvider : PresentationProviderBase
{
    /// <summary>Stable window id the workbench uses to locate the CompactUI
    /// record inside the generalized window-interaction snapshot.</summary>
    internal const string CompactUiWindowId = PresentationWindowIds.CompactUi;

    public WindowInteractionPresentationProvider(ILogger<WindowInteractionPresentationProvider> logger, SpheneMediator mediator)
        : base(logger, mediator)
    {
        DevBridgeCompactUiInteraction.Changed += MarkDirty;
        SubscribeDirty<StructuralRefreshUiMessage>();
        SubscribeDirty<CompactUiChange>();
    }

    public override string ProviderId => DevBridgePresentationContract.WindowInteractionProvider;

    protected override string? BuildStateJson()
    {
        RefreshState = "ready";
        IsPartial = false;
        var snapshot = DevBridgeCompactUiInteraction.Snapshot;
        // Open entries mix tag names and syncshell GIDs; the workbench keys its
        // group folders by the sanitized pseudonym, so every id is emitted in
        // both forms - unmatched pseudonyms harmlessly widen the open set.
        var openTags = new List<string>(snapshot.OpenTags.Length * 2);
        foreach (var tag in snapshot.OpenTags)
        {
            openTags.Add(tag);
            var pseudonym = PresentationSanitizer.GroupPseudonym(tag);
            if (!string.Equals(pseudonym, tag, StringComparison.Ordinal)) openTags.Add(pseudonym);
        }
        var showGid = new string[snapshot.ShowGidIds.Length];
        for (var i = 0; i < snapshot.ShowGidIds.Length; i++)
            showGid[i] = PresentationSanitizer.GroupPseudonym(snapshot.ShowGidIds[i]);
        var extension = new PresentationCompactUiState(
            [.. openTags],
            snapshot.WindowFolded,
            snapshot.ListScrollY,
            ShowGidForGroups: showGid,
            NoteEditGroupPseudonym: snapshot.NoteEditId == null ? null : PresentationSanitizer.GroupPseudonym(snapshot.NoteEditId),
            ProfilePopoutOpen: snapshot.PopoutUid != null,
            ProfilePopoutPseudonym: snapshot.PopoutUid == null ? null : PresentationSanitizer.Pseudonym(snapshot.PopoutUid),
            ProfilePopoutLeft: snapshot.PopoutLeft,
            StuckToSettings: snapshot.StuckToSettings,
            AddPairNoteModalOpen: snapshot.AddPairNoteModal,
            AddPairNotePseudonym: snapshot.AddPairNoteUid == null ? null : PresentationSanitizer.Pseudonym(snapshot.AddPairNoteUid),
            HasAddPairDraft: snapshot.HasAddPairDraft,
            GlobalControlsCooling: snapshot.GlobalControlsCooling,
            TrustedFilter: snapshot.Filter);
        var geometryValid = DevBridgeCompactUiGeometry.Valid;
        var window = new PresentationWindowState(
            CompactUiWindowId,
            PresentationWindowIds.MainInstance,
            DisplayName: snapshot.WindowName,
            Open: snapshot.WindowOpen,
            Focused: snapshot.WindowFocused,
            PositionX: geometryValid ? DevBridgeCompactUiGeometry.Position.X : null,
            PositionY: geometryValid ? DevBridgeCompactUiGeometry.Position.Y : null,
            SizeX: geometryValid ? DevBridgeCompactUiGeometry.Size.X : null,
            SizeY: geometryValid ? DevBridgeCompactUiGeometry.Size.Y : null,
            MinSizeX: 425f,
            MinSizeY: 400f,
            UiScale: DevBridgeCompactUiGeometry.FontGlobalScale,
            ActiveTab: snapshot.ActiveTab,
            SelectedEntityPseudonym: snapshot.PopoutUid == null ? null : PresentationSanitizer.Pseudonym(snapshot.PopoutUid),
            FilterActive: !string.IsNullOrEmpty(snapshot.Filter),
            OpenPopupIds: snapshot.OpenPopupIds,
            Unsaved: snapshot.HasAddPairDraft,
            ExtensionKind: PresentationWindowExtensionKinds.CompactUiState,
            ExtensionsJson: Serialize(extension));
        return Serialize(new PresentationWindowInteractionState([window]));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DevBridgeCompactUiInteraction.Changed -= MarkDirty;
        base.Dispose(disposing);
    }
}
