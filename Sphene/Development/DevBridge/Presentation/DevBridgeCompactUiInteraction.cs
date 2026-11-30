namespace Sphene.Development.DevBridge.Presentation;

/// <summary>Last reported live CompactUI interaction state (expanded folders,
/// profile-bar fold, pair-list scroll offset, top-tab selection, filter,
/// popup/modal state, per-group name-display toggles, note-edit field, profile
/// popout and window open/focus flags), written on the UI thread from inside
/// the production window draw and read by the window-interaction presentation
/// projection. Dev-bridge only; never persisted.</summary>
internal static class DevBridgeCompactUiInteraction
{
    private static readonly System.Threading.Lock Gate = new();
    private static string[] _openTags = [];
    private static bool _windowFolded;
    private static float _listScrollY;
    private static string? _activeTab;
    private static string? _filter;
    private static bool _hasAddPairDraft;
    private static bool _globalControlsCooling;
    private static string[] _openPopupIds = [];
    private static string[] _showGidIds = [];
    private static string? _noteEditId;
    private static bool _windowOpen;
    private static bool _windowFocused;
    private static string? _windowName;
    private static string? _popoutUid;
    private static bool? _popoutLeft;
    private static bool _stuckToSettings;
    private static bool _addPairNoteModal;
    private static string? _addPairNoteUid;

    /// <summary>Raised when the reported interaction state actually changed;
    /// subscribed by the window-interaction provider to mark itself dirty.</summary>
    public static event Action? Changed;

    public sealed record SnapshotData(
        string[] OpenTags,
        bool WindowFolded,
        float ListScrollY,
        string? ActiveTab,
        string? Filter,
        bool HasAddPairDraft,
        bool GlobalControlsCooling,
        string[] OpenPopupIds,
        string[] ShowGidIds,
        string? NoteEditId,
        bool WindowOpen,
        bool WindowFocused,
        string? WindowName,
        string? PopoutUid,
        bool? PopoutLeft,
        bool StuckToSettings,
        bool AddPairNoteModal,
        string? AddPairNoteUid);

    public static SnapshotData Snapshot
    {
        get
        {
            lock (Gate)
            {
                return new SnapshotData(
                    _openTags, _windowFolded, _listScrollY,
                    _activeTab, _filter, _hasAddPairDraft, _globalControlsCooling,
                    _openPopupIds, _showGidIds, _noteEditId,
                    _windowOpen, _windowFocused, _windowName,
                    _popoutUid, _popoutLeft, _stuckToSettings,
                    _addPairNoteModal, _addPairNoteUid);
            }
        }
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

    /// <summary>Records top-tab/filter state reported by the production
    /// TopTabMenu - the tab selection, filter text and popup visibility are
    /// renderer-local fields that never reach mediator messages.</summary>
    public static void ReportTabState(string activeTab, string? filter,
        bool hasAddPairDraft, bool globalControlsCooling, IReadOnlyList<string> openPopupIds)
    {
        lock (Gate)
        {
            var changed = !string.Equals(activeTab, _activeTab, StringComparison.Ordinal)
                || !string.Equals(filter, _filter, StringComparison.Ordinal)
                || hasAddPairDraft != _hasAddPairDraft
                || globalControlsCooling != _globalControlsCooling
                || openPopupIds.Count != _openPopupIds.Length;
            if (!changed)
            {
                for (var i = 0; i < openPopupIds.Count; i++)
                {
                    if (!string.Equals(openPopupIds[i], _openPopupIds[i], StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed) return;
            var next = new string[openPopupIds.Count];
            for (var i = 0; i < openPopupIds.Count; i++) next[i] = openPopupIds[i];
            _activeTab = activeTab;
            _filter = filter;
            _hasAddPairDraft = hasAddPairDraft;
            _globalControlsCooling = globalControlsCooling;
            _openPopupIds = next;
        }
        Changed?.Invoke();
    }

    /// <summary>Records per-group name-display toggles and the group note-edit
    /// entry from the production IdDisplayHandler singleton.</summary>
    public static void ReportNameMode(IReadOnlyCollection<string> showGidIds, string? noteEditId)
    {
        var normalizedEdit = string.IsNullOrEmpty(noteEditId) ? null : noteEditId;
        lock (Gate)
        {
            var changed = !string.Equals(normalizedEdit, _noteEditId, StringComparison.Ordinal)
                || showGidIds.Count != _showGidIds.Length;
            if (!changed)
            {
                var i = 0;
                foreach (var id in showGidIds)
                {
                    if (!string.Equals(id, _showGidIds[i], StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                    i++;
                }
            }
            if (!changed) return;
            var next = new string[showGidIds.Count];
            var j = 0;
            foreach (var id in showGidIds) next[j++] = id;
            _showGidIds = next;
            _noteEditId = normalizedEdit;
        }
        Changed?.Invoke();
    }

    /// <summary>Records window-level flags and overlay state the CompactUI
    /// window owns: open/focused flags, window title, profile-popout target,
    /// settings-stick and the add-pair note modal.</summary>
    public static void ReportWindowState(bool open, bool focused, string? windowName,
        string? popoutUid, bool? popoutLeft, bool stuckToSettings,
        bool addPairNoteModal, string? addPairNoteUid)
    {
        lock (Gate)
        {
            if (open == _windowOpen
                && focused == _windowFocused
                && string.Equals(windowName, _windowName, StringComparison.Ordinal)
                && string.Equals(popoutUid, _popoutUid, StringComparison.Ordinal)
                && popoutLeft == _popoutLeft
                && stuckToSettings == _stuckToSettings
                && addPairNoteModal == _addPairNoteModal
                && string.Equals(addPairNoteUid, _addPairNoteUid, StringComparison.Ordinal))
            {
                return;
            }
            _windowOpen = open;
            _windowFocused = focused;
            _windowName = windowName;
            _popoutUid = popoutUid;
            _popoutLeft = popoutLeft;
            _stuckToSettings = stuckToSettings;
            _addPairNoteModal = addPairNoteModal;
            _addPairNoteUid = addPairNoteUid;
        }
        Changed?.Invoke();
    }
}
