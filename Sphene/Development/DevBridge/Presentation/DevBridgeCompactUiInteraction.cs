namespace Sphene.Development.DevBridge.Presentation;

/// <summary>Last reported live CompactUI interaction state (expanded folders,
/// profile-bar fold, pair-list scroll offset), written on the UI thread from
/// inside the production window draw and read by the compact-ui-state
/// presentation projection. Dev-bridge only; never persisted.</summary>
internal static class DevBridgeCompactUiInteraction
{
    private static readonly System.Threading.Lock Gate = new();
    private static string[] _openTags = [];
    private static bool _windowFolded;
    private static float _listScrollY;

    /// <summary>Raised when the reported interaction state actually changed;
    /// subscribed by the compact-ui-state provider to mark itself dirty.</summary>
    public static event Action? Changed;

    public static (string[] OpenTags, bool WindowFolded, float ListScrollY) Snapshot
    {
        get { lock (Gate) return (_openTags, _windowFolded, _listScrollY); }
    }

    /// <summary>Records the interaction state observed during the current
    /// production CompactUI draw. Folder toggles and scroll changes do not
    /// emit mediator messages, so the change detection lives here.</summary>
    public static void Report(IReadOnlyList<string> openTags, bool windowFolded)
    {
        lock (Gate)
        {
            var changed = windowFolded != _windowFolded || openTags.Count != _openTags.Length;
            if (!changed)
            {
                for (var i = 0; i < openTags.Count; i++)
                {
                    if (!string.Equals(openTags[i], _openTags[i], StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed) return;
            var next = new string[openTags.Count];
            for (var i = 0; i < openTags.Count; i++) next[i] = openTags[i];
            _openTags = next;
            _windowFolded = windowFolded;
        }
        Changed?.Invoke();
    }

    /// <summary>Records the pair-list scroll offset from inside the production
    /// "list" scroll child, where ScrollY is actually meaningful.</summary>
    public static void ReportScroll(float listScrollY)
    {
        lock (Gate)
        {
            // Sub-pixel scroll jitter carries no visual meaning.
            if (MathF.Abs(listScrollY - _listScrollY) < 0.01f) return;
            _listScrollY = listScrollY;
        }
        Changed?.Invoke();
    }
}
