using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the live CompactUI interaction state (expanded folders,
/// profile-bar fold, pair-list scroll offset) written by the production window
/// draw into <see cref="DevBridgeCompactUiInteraction"/>. Owner clicks in game
/// must be mirrored into the workbench rendering, so changes reported by the
/// interaction sink mark this provider dirty outside of mediator messages.</summary>
[PresentationDependency("cui.open-tags")]
[PresentationDependency("cui.window-fold")]
[PresentationDependency("cui.scroll")]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
[PresentationTrigger(typeof(CompactUiChange))]
internal sealed class CompactUiStatePresentationProvider : PresentationProviderBase
{
    public CompactUiStatePresentationProvider(ILogger<CompactUiStatePresentationProvider> logger, SpheneMediator mediator)
        : base(logger, mediator)
    {
        DevBridgeCompactUiInteraction.Changed += MarkDirty;
        SubscribeDirty<StructuralRefreshUiMessage>();
        SubscribeDirty<CompactUiChange>();
    }

    public override string ProviderId => DevBridgePresentationContract.CompactUiStateProvider;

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
        return Serialize(new PresentationCompactUiState([.. openTags], snapshot.WindowFolded, snapshot.ListScrollY));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DevBridgeCompactUiInteraction.Changed -= MarkDirty;
        base.Dispose(disposing);
    }
}
