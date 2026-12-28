using System.Numerics;

namespace Sphene.UI.Components.Popup;

public interface IPopupHandler
{
    Vector2 PopupSize { get; }
    bool ShowClose { get; }

    void DrawContent();

    /// <summary>
    /// Runs every frame while this handler is current - also while the popup itself is
    /// closed. For overlays that must draw and eat input while the modal is hidden
    /// (e.g. a screen-region picker). Default: no overlay.
    /// </summary>
    void DrawOverlay() { }

    /// <summary>
    /// One-shot reopen request consumed by PopupHandler - handlers that temporarily
    /// closed the popup (region picker) flip it back on without resetting their state.
    /// </summary>
    bool ConsumeReopenRequest() => false;
}
