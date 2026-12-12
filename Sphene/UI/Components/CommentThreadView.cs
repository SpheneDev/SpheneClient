using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Sphene.API.Data.Enum;
using Sphene.API.Data;
using Sphene.API.Dto.Group;
using Sphene.Services;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Components;

/// <summary>
/// Shared comment thread widget - mounted under news posts, event detail and
/// blog pages. Owns per-target state (roots page, reply caches, composer and
/// edit buffers); every network call goes through <see cref="CommentOps"/>
/// supplied by the host so community and blog surfaces share one impl.
/// Depth-2 threading mirrors the server: replies page flat under their
/// depth-0 root, but each carries the comment it actually answered -
/// replies to replies render a "Replying to" attribution line.
/// </summary>
public sealed class CommentThreadView
{
    /// <summary>Host-bound async operations for one comment surface.</summary>
    public sealed class CommentOps
    {
        public Func<long?, Task<CommentPageDto?>>? LoadRoots { get; set; }
        public Func<long, long?, Task<CommentPageDto?>>? LoadReplies { get; set; }
        public Func<CommentUpsertDto, Task<CommunityCommentDto?>>? Save { get; set; }
        public Func<long, Task<bool>>? Delete { get; set; }
        public Func<CommentModerationDto, Task<CommunityCommentDto?>>? Moderate { get; set; }
        public Func<ReactionSetDto, Task>? SetReaction { get; set; }
        public Func<ReactionTargetKind, long, ReactionSummaryDto?>? ReadReactions { get; set; }
        public Func<ReportCreateDto, Task<bool>>? Report { get; set; }
        public Func<string, string?>? DisplayName { get; set; }
        /// <summary>Resolves the author's community profile for the inline
        /// avatar - null keeps the text-only fallback.</summary>
        public Func<string, SpheneProfileData?>? Profile { get; set; }
        /// <summary>Author-name deep-link - when set, non-deleted author
        /// names render as profile links instead of plain text.</summary>
        public Action<string>? OnAuthorClick { get; set; }
        /// <summary>Member/friend identities for @-mention suggestions -
        /// forwarded from the host edit ops; null hides the picker.</summary>
        public Func<IReadOnlyList<MarkdownComposer.MentionCandidate>>? MentionCandidates { get; set; }
    }

    private sealed class ThreadState
    {
        /// <summary>Serializes every read and write of the collections and
        /// flags below - Draw iterates them on the UI thread while load,
        /// patch and focus-walk completions apply off-thread. Every apply
        /// takes this gate for a tiny section; Draw holds it across the
        /// render so a completion can never modify a collection mid-foreach.</summary>
        public readonly Lock Gate = new();
        public int Generation;
        public long RetryAt;
        public bool Loaded, Loading;
        public List<CommunityCommentDto> Roots = [];
        public readonly Dictionary<long, List<CommunityCommentDto>> Replies = [];
        public readonly HashSet<long> Expanded = [];
        public long? NextCursor;
        public string Draft = string.Empty;
        public bool ComposerOpen;
        public long? ReplyTo;
        public string ReplyDraft = string.Empty;
        public long? EditingId;
        public string EditDraft = string.Empty;
        /// <summary>Deep-link target - scrolls to this comment once loaded;
        /// auto-paginates roots/replies while searching. Survives Reset so a
        /// mid-flight invalidate cannot lose the destination.</summary>
        public long? PendingFocusCommentId;
        /// <summary>One focus-driven page fetch at a time.</summary>
        public bool FocusBusy;
        /// <summary>Roots whose reply pages came back empty during a focus
        /// walk - a stale ReplyCount must not retrigger fetches forever.</summary>
        public readonly HashSet<long> FocusExhaustedRoots = [];
        /// <summary>Set by a soft invalidation - the next Draw refetches in
        /// the background and swaps the content atomically, so a push or an
        /// own write never collapses the visible thread back to the loader.</summary>
        public bool RefreshPending;
        /// <summary>One background refresh at a time.</summary>
        public bool Refreshing;

        /// <summary>Drops all loaded content so the next Draw refetches.
        /// Expander state and in-progress drafts survive.</summary>
        public void Reset()
        {
            lock (Gate)
            {
                Generation++;
                RetryAt = 0;
                FocusBusy = false;
                Loaded = false;
                Loading = false;
                Roots = [];
                Replies.Clear();
                NextCursor = null;
                FocusExhaustedRoots.Clear();
                RefreshPending = false;
                Refreshing = false;
            }
        }

        /// <summary>Marks the loaded content stale - the next Draw runs a
        /// background refresh that swaps the new page in atomically instead
        /// of dropping everything to the loading placeholder first. Threads
        /// that never loaded fall back to <see cref="Reset"/>.</summary>
        public void Refresh()
        {
            lock (Gate)
            {
                if (Loaded) RefreshPending = true;
                else Reset();
            }
        }
    }

    /// <summary>Replies rendered inline before the "Show N more"
    /// affordance kicks in - matches the server's 3-per-root preview
    /// slice, so typical threads never need an extra fetch.</summary>
    private const int PreviewReplyLimit = 3;

    /// <summary>Author avatar edge size - the thread rail and the reply
    /// indent are derived from it, so the rail passes through the
    /// avatar column's center like reddit's gutter line.</summary>
    private const float AuthorAvatarSize = 28f;

    /// <summary>Guards <see cref="_threads"/> - entries are looked up on the
    /// UI thread while invalidations can arrive on mediator threads.</summary>
#if SPHENE_DEV_BRIDGE
    private static long _nextDevRegistryInstanceId;
    private readonly long _devRegistryInstanceId = System.Threading.Interlocked.Increment(ref _nextDevRegistryInstanceId);
#endif
    private readonly Lock _threadsGate = new();
    private readonly Dictionary<string, ThreadState> _threads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MarkdownComposer> _composers = new(StringComparer.Ordinal);

    private (CommentTargetKind Kind, long Id)? _pendingDiscussion;
    /// <summary>Frame time the armed destination was first seen drawing -
    /// stamped on the UI thread inside Draw (the setter also runs from
    /// mediator-driven navigation, where ImGui.GetTime is not safe).</summary>
    private double _pendingDiscussionArmedAt = -1;

    /// <summary>The host arms this destination on navigation. It is consumed
    /// only once the matching thread has loaded and a short grace period has
    /// passed, and the scroll is re-applied every frame meanwhile - a post
    /// whose media is still loading must still land on its comments, not
    /// above them. A manual wheel scroll cancels the auto-scroll early.
    /// Also works before the roots load, including a discussion that has no
    /// first comment.</summary>
    public (CommentTargetKind Kind, long Id)? PendingDiscussion
    {
        get => _pendingDiscussion;
        set
        {
            _pendingDiscussion = value;
            _pendingDiscussionArmedAt = -1;
        }
    }

    private static void ScrollToDiscussion()
        => ImGui.SetScrollFromPosY(ImGui.GetCursorScreenPos().Y - ImGui.GetWindowPos().Y, 0.12f);

    /// <summary>Marks the cached thread for one target stale - the next Draw
    /// refreshes it in the background and swaps content atomically, keeping
    /// the last page visible instead of flashing a loader. Threads that never
    /// loaded reset plainly.</summary>
    public void Invalidate(CommentTargetKind kind, long targetId)
    {
        lock (_threadsGate)
        {
            if (_threads.TryGetValue($"{(int)kind}:{targetId}", out var st)) st.Refresh();
#if SPHENE_DEV_BRIDGE
            Development.DevBridge.Presentation.DevBridgeCommentThreadRegistry.Remove(
                _devRegistryInstanceId, kind.ToString(), targetId);
#endif
        }
    }

    /// <summary>Marks every cached thread stale - for pushes without a
    /// precise target (reaction changes) and whole-profile refreshes. Loaded
    /// threads refresh silently; empty ones reset to the loader.</summary>
    public void InvalidateAll()
    {
        lock (_threadsGate)
        {
            foreach (var st in _threads.Values) st.Refresh();
#if SPHENE_DEV_BRIDGE
            Development.DevBridge.Presentation.DevBridgeCommentThreadRegistry.RemoveAll(_devRegistryInstanceId);
#endif
        }
    }

#if SPHENE_UI_WORKBENCH
    /// <summary>Seeds an already-loaded production cache snapshot in the
    /// workbench. No network operation is emulated; this is the mirrored end
    /// state of a thread the owner opened in production.</summary>
    internal void DevClearThreads()
    {
        lock (_threadsGate)
        {
            foreach (var st in _threads.Values) st.Reset();
            _threads.Clear();
        }
    }

    internal void DevSeedThread(CommentTargetKind kind, long targetId,
        IReadOnlyList<CommunityCommentDto> roots,
        IReadOnlyDictionary<long, List<CommunityCommentDto>> replies)
    {
        var key = $"{(int)kind}:{targetId}";
        ThreadState st;
        lock (_threadsGate)
        {
            if (!_threads.TryGetValue(key, out st!)) _threads[key] = st = new ThreadState();
        }
        lock (st.Gate)
        {
            st.Generation++;
            st.RetryAt = 0;
            st.Loading = false;
            st.Loaded = true;
            st.Roots = roots.ToList();
            st.Replies.Clear();
            foreach (var kv in replies) st.Replies[kv.Key] = kv.Value.ToList();
            foreach (var kv in replies)
            {
                if (kv.Value.Count > PreviewReplyLimit) st.Expanded.Add(kv.Key);
            }
            st.NextCursor = null;
        }
    }
#endif

    /// <summary>Arms a comment deep-link - the next Draw walks the thread to
    /// the comment (auto-expanding its root for replies) and scrolls to it.
    /// Comments still on unloaded pages are fetched first.</summary>
    public void FocusComment(CommentTargetKind kind, long targetId, long commentId)
    {
        var key = $"{(int)kind}:{targetId}";
        ThreadState st;
        lock (_threadsGate)
        {
            if (!_threads.TryGetValue(key, out st!))
            {
                _threads[key] = st = new ThreadState();
            }
        }
        lock (st.Gate)
        {
            st.PendingFocusCommentId = commentId;
        }
    }

    /// <summary>Invalidates the thread matching a pushed community change;
    /// pushes without a mappable section/target (page-wide refreshes) drop
    /// every thread for safety. Reaction-only pushes never drop content -
    /// they move counts, so only the reaction summaries of the affected
    /// thread invalidate and the lazy loader refetches them live.</summary>
    public void InvalidateForChange(CommunityChangedDto change)
    {
        if (change.ReactionsOnly) return;
        var kind = change.Section switch
        {
            SyncshellCommunitySection.News => CommentTargetKind.News,
            SyncshellCommunitySection.Events => CommentTargetKind.Event,
            _ => (CommentTargetKind?)null
        };
        if (kind is { } k && change.ContentId is { } id)
        {
            Invalidate(k, id);
        }
        else
        {
            InvalidateAll();
        }
    }

    /// <summary>Draws the thread for one target. <paramref name="commentCount"/>
    /// is the host row's denormalized count (badge); <paramref name="locked"/>
    /// the host's thread-lock flag.</summary>
    public void Draw(CommentTargetKind kind, long targetId, string? ownerUid,
        string? groupGid, CommentOps ops, bool locked, int commentCount,
        int? viewCount = null)
    {
        var key = $"{(int)kind}:{targetId}";
        ThreadState st;
        lock (_threadsGate)
        {
            if (!_threads.TryGetValue(key, out st!))
            {
                _threads[key] = st = new ThreadState();
            }
        }
        lock (st.Gate)
        {
            if (!st.Loaded && !st.Loading && Environment.TickCount64 >= st.RetryAt && ops.LoadRoots != null)
            {
                st.Loading = true;
                var captured = st;
                var generation = st.Generation;
                _ = Task.Run(async () =>
                {
                    var page = await ops.LoadRoots(null).ConfigureAwait(false);
                    // Apply inside the gate - Draw iterates these same
                    // collections on the UI thread every frame.
                    lock (captured.Gate)
                    {
                        if (captured.Generation != generation) return;
                        if (page != null)
                        {
                            captured.Roots = page.Roots;
                            captured.NextCursor = page.NextCursor;
                            foreach (var kv in page.ReplyPreviews ?? [])
                            {
                                captured.Replies[kv.Key] = kv.Value;
                            }
                        }
                        captured.Loaded = page != null;
                        if (page == null) captured.RetryAt = Environment.TickCount64 + 5000;
                        captured.Loading = false;
                    }
                });
            }
            if (st.RefreshPending && !st.Refreshing && !st.Loading
                && ops.LoadRoots != null)
            {
                RefreshThread(ops, st);
            }
            if (PendingDiscussion == (kind, targetId))
            {
                st.PendingFocusCommentId = null;
                if (_pendingDiscussionArmedAt < 0) _pendingDiscussionArmedAt = ImGui.GetTime();
                var armedFor = ImGui.GetTime() - _pendingDiscussionArmedAt;
                // Re-apply every frame while armed: content above the thread
                // (post cover, markdown images) can still be loading and would
                // shift a one-shot scroll off the discussion. Consume only once
                // the thread itself has loaded (plus a short grace window for
                // late media), on a manual wheel scroll, or after a timeout so
                // a failed load can never pin the scroll forever.
                ScrollToDiscussion();
                if (MathF.Abs(ImGui.GetIO().MouseWheel) > 0.001f
                    || armedFor > 8f
                    || (st.Loaded && armedFor > 0.5f))
                {
                    PendingDiscussion = null;
                }
            }
            ResolveFocus(ops, st);
            DrawThread(kind, targetId, ownerUid, groupGid, ops, locked,
                commentCount, viewCount, key, st);
#if SPHENE_DEV_BRIDGE
            Development.DevBridge.Presentation.DevBridgeCommentThreadRegistry.Report(
                _devRegistryInstanceId, kind.ToString(), targetId, ownerUid, groupGid, st.Loaded, st.Loading,
                st.NextCursor, st.Roots, st.Replies);
#endif
        }
    }

    /// <summary>The actual thread render - the caller holds
    /// <paramref name="st"/>'s <see cref="ThreadState.Gate"/>, so every
    /// collection this iterates is frozen against off-thread applies.</summary>
    private void DrawThread(CommentTargetKind kind, long targetId, string? ownerUid,
        string? groupGid, CommentOps ops, bool locked, int commentCount,
        int? viewCount, string key, ThreadState st)
    {
        ImGui.PushID($"cmt-{key}");
        var statsShown = DrawTargetReactions(kind, targetId, ownerUid, groupGid,
            ops, commentCount, viewCount, ScrollToDiscussion);
        if (!statsShown)
        {
            // read-only surfaces get no stats capsule - the muted line is
            // their only count display; with stats the pill carries it
            SpheneUI.Text.Muted(locked
                ? $"{commentCount} comments · locked"
                : $"{commentCount} comment{(commentCount == 1 ? string.Empty : "s")}");
        }
        else if (locked)
        {
            SpheneUI.Text.Muted("locked");
        }
        // the comment opener docks at the right edge of the target's
        // reaction row - one line, engagement left / composer entry right
        if (!locked && ops.Save != null && !st.ComposerOpen)
        {
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            var openW = SpheneUI.Controls.SegAutoWidth("Comment",
                FontAwesomeIcon.Comment, ImGui.GetFrameHeight());
            SpheneUI.Controls.DockToCardEdge(openW);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Comment, "Comment"))
            {
                st.ComposerOpen = true;
            }
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        if (locked)
        {
            SpheneUI.Text.Colored("This thread is locked by moderation.",
                SpheneUI.Palette.Warning);
        }
        else if (ops.Save != null && st.ComposerOpen)
        {
            var composer = ComposerFor(key, ops);
            var draft = st.Draft;
            composer.Draw("##new", ref draft, 4000, 70f * SpheneUI.Scale);
            st.Draft = draft;
            // action row below the input: the emoji trigger sits with the
            // submit/cancel buttons, not at the input's right edge
            composer.DrawEmojiTrigger();
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(st.Draft)))
            {
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.PaperPlane, "Comment"))
                {
                    Submit(kind, targetId, ownerUid, groupGid, ops, st, null);
                    // optimistic close - the draft survives a failed
                    // save, so reopening restores the text
                    st.ComposerOpen = false;
                }
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Cancel"))
            {
                st.ComposerOpen = false;
            }
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (st.Loading && st.Roots.Count == 0)
        {
            SpheneUI.Text.Muted("Loading comments...");
        }
        else if (st.Roots.Count == 0)
        {
            SpheneUI.Text.Muted("No comments yet.");
        }

        foreach (var root in st.Roots)
        {
            var rootTop = ImGui.GetCursorScreenPos();
            DrawComment(root, kind, targetId, ownerUid, groupGid, ops, st,
                locked);
            var replies = st.Replies.GetValueOrDefault(root.Id) ?? [];
            var expanded = st.Expanded.Contains(root.Id);
            var shown = expanded ? replies.Count : Math.Min(replies.Count, PreviewReplyLimit);
            if (shown > 0 || root.ReplyCount > 0)
            {
                // the thread rail runs avatar-to-avatar: from the root
                // avatar's bottom edge down the gutter to the last
                // reply's avatar center, with a short elbow into each
                // reply avatar - the reddit thread line
                var railX = rootTop.X + AuthorAvatarSize * 0.5f;
                var railTop = rootTop.Y + AuthorAvatarSize;
                using var indent = ImRaii.PushIndent(AuthorAvatarSize);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                var stubMids = new List<float>(shown);
                for (var i = 0; i < shown; i++)
                {
                    stubMids.Add(ImGui.GetCursorScreenPos().Y
                        + AuthorAvatarSize * 0.5f);
                    DrawComment(replies[i], kind, targetId, ownerUid, groupGid, ops, st,
                        locked);
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                }
                var remaining = root.ReplyCount - shown;
                if (remaining > 0 && ops.LoadReplies != null
                    && SpheneUI.Icons.TextButton(FontAwesomeIcon.AngleDown,
                        $"Show {remaining} more repl{(remaining == 1 ? "y" : "ies")}"))
                {
                    st.Expanded.Add(root.Id);
                    if (replies.Count < root.ReplyCount)
                    {
                        var next = replies.Count > 0 ? replies[^1].Id : (long?)null;
                        LoadMoreReplies(ops, st, root.Id, next);
                    }
                }
                if (shown > 0)
                {
                    var dl = ImGui.GetWindowDrawList();
                    var railCol = SpheneUI.ColorUtils.ToU32(
                        SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Border, 0.7f));
                    var railW = MathF.Max(1.5f, 1.25f * SpheneUI.Scale);
                    // each elbow is a quarter-circle turning the
                    // vertical rail right into the reply's avatar edge -
                    // arc π/2→π sweeps the bottom-left quadrant, rounded
                    // never a hard corner
                    var elbowR = 6f * SpheneUI.Scale;
                    // the vertical rail ends on the last reply's elbow -
                    // nothing below it exists to connect to
                    var railBot = stubMids[^1] - elbowR;
                    dl.AddLine(new Vector2(railX, railTop),
                        new Vector2(railX, railBot), railCol, railW);
                    foreach (var mid in stubMids)
                    {
                        // +1px on the elbow's x so the arc's left vertex
                        // lands on the rail's right edge, not its center -
                        // owner-visible 1px-left seam otherwise
                        dl.PathArcTo(new Vector2(railX + elbowR + 1f, mid - elbowR),
                            elbowR, MathF.PI * 0.5f, MathF.PI, 8);
                        dl.PathStroke(railCol, ImDrawFlags.None, railW);
                        dl.AddLine(new Vector2(railX + elbowR + 1f, mid),
                            new Vector2(railX + AuthorAvatarSize * 0.5f, mid),
                            railCol, railW);
                    }
                    // clicking the rail collapses the thread back to the
                    // preview slice - the same affordance reddit carries
                    var resume = ImGui.GetCursorScreenPos();
                    ImGui.SetCursorScreenPos(new Vector2(
                        railX - 5f * SpheneUI.Scale, railTop));
                    if (ImGui.InvisibleButton("##rail",
                            new Vector2(10f * SpheneUI.Scale,
                                railBot - railTop)))
                    {
                        st.Expanded.Remove(root.Id);
                    }
                    SpheneUI.AttachTooltip("Collapse replies");
                    ImGui.SetCursorScreenPos(resume);
                }
            }
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }

        if (st.NextCursor != null && ops.LoadRoots != null
            && SpheneUI.Icons.TextButton(FontAwesomeIcon.AngleDoubleDown, "Older comments"))
        {
            LoadMoreRoots(ops, st);
        }
        ImGui.PopID();
    }

    private void DrawComment(CommunityCommentDto c, CommentTargetKind kind, long targetId,
        string? ownerUid, string? groupGid, CommentOps ops, ThreadState st,
        bool locked)
    {
        ImGui.PushID($"c{c.Id}");
        // deep-link landing - one-shot scroll so the comment sits a third
        // down the window, then the pending target clears
        if (st.PendingFocusCommentId == c.Id)
        {
            ImGui.SetScrollHereY(0.35f);
            st.PendingFocusCommentId = null;
        }
        var authorUid = c.Author?.UID;
        var name = (authorUid == null ? null : ops.DisplayName?.Invoke(authorUid))
            ?? AuthorName(c.Author) ?? "Unknown user";
        var state = c.State;

        // only the message text keeps a background card - the header and
        // the footer ride bare on the host surface, the reddit way -
        // deleted/hidden placeholders keep the same inset-card shape
        if (state is CommentState.ModeratorRemoved or CommentState.AuthorDeleted
            || (state == CommentState.ModeratorHidden && c.Body == null))
        {
            SpheneUI.Layout.InnerCard(() =>
                SpheneUI.Text.Muted(state == CommentState.AuthorDeleted
                    ? $"[{name}] deleted this comment"
                    : state == CommentState.ModeratorRemoved
                        ? $"[{name}] comment removed by moderation"
                        : $"[{name}] comment hidden by moderation"),
                $"cbody{c.Id}",
                padding: SpheneUI.Spacing.X8,
                fill: SpheneUI.ColorUtils.LerpColor(
                    SpheneUI.Layout.NavRailBandColor(), Vector4.Zero, 0.18f),
                borderAlpha: 0.25f);
            ImGui.PopID();
            return;
        }

        // header line: avatar + vertically centered name/stamp - bare
        // on the host surface; SameLine lands back on the avatar's top
        // edge, so each following item re-applies the offset via nameTop.
        // Avatar and name are the profile deep-link - no button chrome.
        var authorClick = authorUid != null ? ops.OnAuthorClick : null;
        if (DrawAuthorAvatar(authorUid, ops, AuthorAvatarSize))
        {
            if (authorClick != null)
            {
                if (ImGui.IsItemClicked()) authorClick(authorUid!);
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                }
                SpheneUI.AttachTooltip("View profile");
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY()
                + (AuthorAvatarSize - ImGui.GetTextLineHeight()) * 0.5f);
        }
        if (authorClick != null)
        {
            // Author names wear the author's own profile accent - the feed
            // idiom: full color at rest, underline + hand on hover, click
            // opens the profile. Viewers without a resolved profile fall
            // back to the theme accent, matching the shell rows' fallback.
            var authorAccent = authorUid != null && ops.Profile != null
                ? ops.Profile(authorUid)?.ProfileTheme.Value.AccentColor(SpheneUI.Colors.Accent)
                    ?? SpheneUI.Colors.Accent
                : SpheneUI.Colors.Accent;
            if (DrawAccentAuthorLink(name, authorAccent)) authorClick(authorUid!);
            SpheneUI.AttachTooltip("View profile");
        }
        else
        {
            SpheneUI.Text.Plain(name);
        }
        var nameTop = ImGui.GetItemRectMin().Y;
        ImGui.SameLine();
        // GetItemRectMin is screen-space - SetCursorPosY takes
        // window-local coords and would drop the stamp off-view
        ImGui.SetCursorScreenPos(new Vector2(
            ImGui.GetCursorScreenPos().X, nameTop));
        var stamp = c.EditedAt != null
            ? $"{c.CreatedAt:MMM d, HH:mm} · edited"
            : $"{c.CreatedAt:MMM d, HH:mm}";
        SpheneUI.Text.Muted($"· {stamp}");
        if (state == CommentState.ModeratorHidden)
        {
            ImGui.SameLine();
            ImGui.SetCursorScreenPos(new Vector2(
                ImGui.GetCursorScreenPos().X, nameTop));
            SpheneUI.Text.Colored("[hidden]", SpheneUI.Palette.Warning);
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        // body, footer and the reply composer sit under the name column
        // (avatar + gap) - the rail runs free through the avatar gutter
        using (ImRaii.PushIndent(AuthorAvatarSize + SpheneUI.Spacing.X4.Scaled))
        {
            // replies to replies name their anchor - the thread renders flat
            // under the root, so the answered comment's author carries the
            // context the rail cannot
            if (c.RootId is { } listRoot && c.ParentId is { } anchor
                && anchor != listRoot)
            {
                var anchorName = "a comment";
                if (st.Replies.TryGetValue(listRoot, out var thread)
                    && thread.FirstOrDefault(r => r.Id == anchor) is { } parent)
                {
                    anchorName = (parent.Author?.UID is { } puid
                            ? ops.DisplayName?.Invoke(puid) : null)
                        ?? AuthorName(parent.Author) ?? "a comment";
                }
                SpheneUI.Text.Muted($"Replying to {anchorName}");
            }
            if (st.EditingId == c.Id && ops.Save != null)
            {
                // own id scope: the composer's Save/Cancel/emoji widgets must
                // not collide with same-labelled widgets of the footer
                ImGui.PushID("editbox");
                var editComposer = ComposerFor($"edit{c.Id}", ops);
                var draft = st.EditDraft;
                editComposer.Draw("##e", ref draft, 4000, 50f * SpheneUI.Scale);
                st.EditDraft = draft;
                editComposer.DrawEmojiTrigger();
                ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Check, "Save"))
                {
                    var dto = new CommentUpsertDto(kind, targetId, ownerUid, groupGid,
                        st.EditDraft, null, c.Id);
                    var captured = st;
                    // the server returns the updated comment - patch it in
                    // place instead of refetching the whole thread
                    _ = Task.Run(async () =>
                    {
                        var saved = await ops.Save(dto).ConfigureAwait(false);
                        if (saved == null) return;
                        lock (captured.Gate)
                        {
                            PatchComment(captured, saved);
                            captured.EditingId = null;
                            captured.EditDraft = string.Empty;
                        }
                    });
                }
                ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Cancel"))
                {
                    st.EditingId = null;
                }
                ImGui.PopID();
            }
            else
            {
                // the only card left: the message text in a darker inset
                // well - own comments carry the accent seam on it
                SpheneUI.Layout.InnerCard(() =>
                    SpheneUI.Emoji.Plain(c.Body ?? string.Empty),
                    $"cbody{c.Id}",
                    c.IsMine ? SpheneUI.Colors.Accent : null,
                    padding: SpheneUI.Spacing.X8,
                    fill: SpheneUI.ColorUtils.LerpColor(
                        SpheneUI.Layout.NavRailBandColor(), Vector4.Zero, 0.18f),
                    borderAlpha: 0.25f);
            }

            DrawCommentFooter(c, kind, targetId, ownerUid, groupGid, ops,
                st, locked);

            if (st.ReplyTo == c.Id && ops.Save != null)
            {
                // own id scope: the submit "Reply" button shares its label
                // with the footer's reply opener under the comment's PushID -
                // a duplicate ImGui id misdelivers the click (the opener
                // toggles the composer shut and wipes the draft instead of
                // sending), so the composer block gets its own scope
                ImGui.PushID("replybox");
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                var replyComposer = ComposerFor($"r{c.Id}", ops);
                var draft = st.ReplyDraft;
                replyComposer.Draw("##rp", ref draft, 4000, 50f * SpheneUI.Scale);
                st.ReplyDraft = draft;
                // action row below the input: the emoji trigger sits with
                // Reply/Cancel, so the submit button always lands on the
                // row's own line instead of overhanging the input edge
                replyComposer.DrawEmojiTrigger();
                ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                using (ImRaii.Disabled(string.IsNullOrWhiteSpace(st.ReplyDraft)))
                {
                    if (SpheneUI.Icons.TextButton(FontAwesomeIcon.PaperPlane, "Reply"))
                    {
                        // anchor on the comment actually answered - the
                        // server derives the depth-0 root for paging itself
                        Submit(kind, targetId, ownerUid, groupGid, ops, st,
                            c.Id);
                    }
                }
                ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Cancel"))
                {
                    st.ReplyTo = null;
                }
                ImGui.PopID();
            }
        }
        ImGui.PopID();
    }

    /// <summary>The footer row's right-docked action cluster - own
    /// edit/delete, staff moderation and the report flag, drawn just
    /// left of the reply button.</summary>
    private static List<(FontAwesomeIcon Icon, string Tip, Action Act)> BuildCommentActions(
        CommunityCommentDto c, CommentTargetKind kind, long targetId,
        string? ownerUid, string? groupGid, CommentOps ops, ThreadState st)
    {
        var right = new List<(FontAwesomeIcon Icon, string Tip, Action Act)>();
        if (c.IsMine && ops.Save != null && c.State == CommentState.Visible)
        {
            right.Add((FontAwesomeIcon.Pen, "Edit", () =>
            {
                st.EditingId = c.Id;
                st.EditDraft = c.Body ?? string.Empty;
            }));
            if (ops.Delete != null)
            {
                right.Add((FontAwesomeIcon.Trash, "Delete", () =>
                {
                    var captured = c.Id;
                    var capturedSt = st;
                    _ = Task.Run(async () =>
                    {
                        if (await ops.Delete(captured).ConfigureAwait(false))
                        {
                            // server keeps a tombstone - mirror it locally
                            lock (capturedSt.Gate)
                            {
                                PatchComment(capturedSt, c with
                                {
                                    State = CommentState.AuthorDeleted, Body = null
                                });
                                if (c.RootId is { } rootId)
                                {
                                    BumpRootReplyCount(capturedSt, rootId, -1);
                                }
                            }
                        }
                    });
                }));
            }
        }
        if (c.CanModerate && ops.Moderate != null)
        {
            void Mod(int action, string tip, FontAwesomeIcon icon)
                => right.Add((icon, tip, () =>
                {
                    var dto = new CommentModerationDto(kind, targetId, c.Id,
                        action, null, null, null);
                    var capturedSt = st;
                    _ = Task.Run(async () =>
                    {
                        var result = await ops.Moderate!(dto).ConfigureAwait(false);
                        if (result != null)
                        {
                            lock (capturedSt.Gate)
                            {
                                PatchComment(capturedSt, result);
                            }
                        }
                    });
                }));
            if (c.State == CommentState.Visible)
            {
                // Owner-scope hides may be restored by the owner; other
                // scopes require staff - the server enforces either way.
                Mod(0, "Hide comment", FontAwesomeIcon.EyeSlash);
                Mod(2, "Remove comment", FontAwesomeIcon.TimesCircle);
            }
            else if (c.State == CommentState.ModeratorHidden)
            {
                Mod(1, "Restore comment", FontAwesomeIcon.Undo);
            }
        }
        if (!c.IsMine && ops.Report != null)
        {
            right.Add((FontAwesomeIcon.Flag, "Report", () =>
            {
                var dto = new ReportCreateDto(ReportTargetKind.Comment, c.Id,
                    ReportReason.Spam, ownerUid, null,
                    groupGid != null ? new Sphene.API.Data.GroupData(groupGid) : null);
                _ = Task.Run(async () => await ops.Report(dto).ConfigureAwait(false));
            }));
        }

        return right;
    }

    /// <summary>The comment's bottom row - reaction chips (or the
    /// passive strip on own comments) flow left; the management icons
    /// and the reply affordance dock at the row's right edge.</summary>
    private static void DrawCommentFooter(CommunityCommentDto c,
        CommentTargetKind kind, long targetId, string? ownerUid,
        string? groupGid, CommentOps ops, ThreadState st, bool locked)
    {
        // own comments cannot be reacted to - they only display what
        // others cast, and only once a reaction exists; replies carry
        // Reply too - a reply-to-reply still attaches to the root
        var showReactions = !locked && ops.SetReaction != null && !c.IsMine;
        var showReply = !locked && ops.Save != null;
        var actions = BuildCommentActions(c, kind, targetId, ownerUid,
            groupGid, ops, st);
        if (!showReactions && !showReply && !c.IsMine && actions.Count == 0)
        {
            return;
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var replyW = showReply
            ? SpheneUI.Controls.SegAutoWidth("Reply", FontAwesomeIcon.Reply,
                ImGui.GetFrameHeight())
            : 0f;
        var rightW = replyW;
        if (actions.Count > 0)
        {
            // the icon cluster sits just left of the Reply button
            if (showReply) rightW += SpheneUI.Spacing.X8.Scaled;
            foreach (var a in actions)
            {
                rightW += SpheneUI.Icons.ButtonSize(a.Icon).X
                    + SpheneUI.Spacing.X4.Scaled;
            }
        }
        SpheneUI.Layout.ActionBar(MathF.Max(0f, rightW),
            drawRight: () =>
            {
                for (var i = 0; i < actions.Count; i++)
                {
                    if (i > 0)
                    {
                        ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                    }
                    if (SpheneUI.Icons.Button(actions[i].Icon))
                    {
                        actions[i].Act();
                    }
                    SpheneUI.AttachTooltip(actions[i].Tip);
                }
                // nothing docks without the reply affordance - drawing
                // the button anyway would overhang the bound and clip
                if (!showReply) return;
                if (actions.Count > 0)
                {
                    ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
                }
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Reply, "Reply"))
                {
                    st.ReplyTo = st.ReplyTo == c.Id ? null : c.Id;
                    st.ReplyDraft = string.Empty;
                }
            },
            drawLeft: _ =>
            {
                if (c.IsMine)
                {
                    ReactionBar.DrawReadOnly(ReactionTargetKind.Comment, c.Id,
                        ops.ReadReactions?.Invoke(ReactionTargetKind.Comment, c.Id));
                }
                else if (showReactions)
                {
                    DrawCommentReactions(c, ops);
                }
            });
    }

    private static void DrawCommentReactions(CommunityCommentDto c, CommentOps ops)
    {
        var summary = ops.ReadReactions?.Invoke(ReactionTargetKind.Comment, c.Id);
        ReactionBar.DrawInline(ReactionTargetKind.Comment, c.Id, summary,
            (emoji, set) =>
            {
                var dto = new ReactionSetDto(ReactionTargetKind.Comment, c.Id,
                    ReactionKind.Like, set, Emoji: emoji, Toggle: true);
                _ = ops.SetReaction!(dto);
            });
    }

    private static bool DrawTargetReactions(CommentTargetKind kind, long targetId,
        string? ownerUid, string? groupGid, CommentOps ops,
        int commentCount, int? viewCount, Action onComments)
    {
        if (ops.SetReaction == null || ops.ReadReactions == null) return false;
        var rk = kind switch
        {
            CommentTargetKind.News => ReactionTargetKind.News,
            CommentTargetKind.Event => ReactionTargetKind.Event,
            _ => ReactionTargetKind.Blog,
        };
        ReactionBar.DrawInline(rk, targetId, ops.ReadReactions(rk, targetId), (emoji, set) =>
        {
            var dto = new ReactionSetDto(rk, targetId, ReactionKind.Like, set, null, ownerUid,
                groupGid != null ? new Sphene.API.Data.GroupData(groupGid) : null,
                Emoji: emoji, Toggle: true);
            _ = ops.SetReaction(dto);
        }, commentCount, viewCount, onComments);
        ImGui.SameLine(0f, SpheneUI.Spacing.X12.Scaled);
        return true;
    }

    private static void Submit(CommentTargetKind kind, long targetId, string? ownerUid,
        string? groupGid, CommentOps ops, ThreadState st, long? parentId)
    {
        var body = parentId != null ? st.ReplyDraft : st.Draft;
        var dto = new CommentUpsertDto(kind, targetId, ownerUid, groupGid, body, parentId);
        _ = Task.Run(async () =>
        {
            var saved = await ops.Save!(dto).ConfigureAwait(false);
            if (saved == null) return;
            lock (st.Gate)
            {
                if (parentId == null)
                {
                    st.Draft = string.Empty;
                    if (!st.Roots.Any(root => root.Id == saved.Id)) st.Roots.Insert(0, saved);
                }
                else
                {
                    st.ReplyDraft = string.Empty;
                    st.ReplyTo = null;
                    // replies page under their depth-0 RootId - the saved
                    // DTO carries it; ParentId can point at a nested reply
                    // whose key owns no list.
                    var listKey = saved.RootId ?? parentId.Value;
                    if (!st.Replies.TryGetValue(listKey, out var replies))
                    {
                        st.Replies[listKey] = replies = [];
                    }
                    if (!replies.Any(reply => reply.Id == saved.Id))
                    {
                        replies.Add(saved);
                        BumpRootReplyCount(st, listKey, +1);
                    }
                }
            }
        });
    }

    /// <summary>Walks a pending focus target to its comment: already-loaded
    /// replies just expand their root; unloaded ones pull one page at a time
    /// (roots first, then the root with unfetched replies). When nothing is
    /// left to load the comment is gone - the focus clears instead of
    /// spinning forever.</summary>
    private static void ResolveFocus(CommentOps ops, ThreadState st)
    {
        if (st.PendingFocusCommentId is not { } focusId || !st.Loaded || st.FocusBusy)
        {
            return;
        }
        if (TryLocateComment(st, focusId, out var parentId))
        {
            if (parentId is { } pid)
            {
                st.Expanded.Add(pid);
            }
            return;
        }
        if (st.NextCursor != null && ops.LoadRoots != null)
        {
            AdvanceFocusLoad(ops, st, null);
            return;
        }
        var nextRoot = FirstRootWithMoreReplies(st);
        if (nextRoot is { } rid && ops.LoadReplies != null)
        {
            AdvanceFocusLoad(ops, st, rid);
            return;
        }
        st.PendingFocusCommentId = null;
    }

    /// <summary>True when the comment sits in loaded state - a root clears
    /// <paramref name="parentId"/>, a reply sets it to its root id.</summary>
    private static bool TryLocateComment(ThreadState st, long id, out long? parentId)
    {
        parentId = null;
        foreach (var root in st.Roots)
        {
            if (root.Id == id) return true;
        }
        foreach (var kv in st.Replies)
        {
            foreach (var reply in kv.Value)
            {
                if (reply.Id == id)
                {
                    parentId = kv.Key;
                    return true;
                }
            }
        }
        return false;
    }

    private static long? FirstRootWithMoreReplies(ThreadState st)
    {
        foreach (var root in st.Roots)
        {
            if (st.FocusExhaustedRoots.Contains(root.Id)) continue;
            var loaded = st.Replies.TryGetValue(root.Id, out var list) ? list.Count : 0;
            if (root.ReplyCount > loaded) return root.Id;
        }
        return null;
    }

    /// <summary>Fetches the next slice for the pending focus - a roots page,
    /// or the next replies page of the first root that still has unfetched
    /// replies. <see cref="ThreadState.FocusBusy"/> gates one fetch at a
    /// time.</summary>
    private static void AdvanceFocusLoad(CommentOps ops, ThreadState st, long? rootId)
    {
        st.FocusBusy = true;
        var generation = st.Generation;
        _ = Task.Run(async () =>
        {
            try
            {
                if (rootId == null)
                {
                    long? cursor;
                    lock (st.Gate)
                    {
                        if (st.Generation != generation) return;
                        cursor = st.NextCursor;
                    }
                    var page = await ops.LoadRoots!(cursor).ConfigureAwait(false);
                    if (page == null) return;
                    lock (st.Gate)
                    {
                        if (st.Generation != generation) return;
                        st.Roots.AddRange(page.Roots);
                        st.NextCursor = page.NextCursor;
                        foreach (var kv in page.ReplyPreviews ?? [])
                        {
                            st.Replies[kv.Key] = kv.Value;
                        }
                    }
                }
                else if (ops.LoadReplies != null)
                {
                    long? cursor;
                    lock (st.Gate)
                    {
                        if (st.Generation != generation) return;
                        cursor = st.Replies.TryGetValue(rootId.Value, out var list)
                            && list.Count > 0 ? list[^1].Id : (long?)null;
                    }
                    var page = await ops.LoadReplies(rootId.Value, cursor).ConfigureAwait(false);
                    if (page == null || page.Roots.Count == 0)
                    {
                        lock (st.Gate)
                        {
                            if (st.Generation != generation) return;
                            st.FocusExhaustedRoots.Add(rootId.Value);
                        }
                        return;
                    }
                    lock (st.Gate)
                    {
                        if (st.Generation != generation) return;
                        if (!st.Replies.TryGetValue(rootId.Value, out var replies))
                        {
                            st.Replies[rootId.Value] = replies = [];
                        }
                        replies.AddRange(page.Roots);
                    }
                }
            }
            finally
            {
                lock (st.Gate)
                {
                    if (st.Generation == generation) st.FocusBusy = false;
                }
            }
        });
    }

    /// <summary>Adjusts a root comment's denormalized reply counter after a
    /// local reply insert/remove so the "N replies" affordance stays truthful
    /// without a refetch.</summary>
    private static void BumpRootReplyCount(ThreadState st, long rootId, int delta)
    {
        for (var i = 0; i < st.Roots.Count; i++)
        {
            if (st.Roots[i].Id == rootId)
            {
                st.Roots[i] = st.Roots[i] with
                {
                    ReplyCount = Math.Max(0, st.Roots[i].ReplyCount + delta)
                };
                return;
            }
        }
    }

    /// <summary>Replaces a comment inside the loaded thread state in place -
    /// the write ops return the authoritative DTO, so a save/edit/moderation
    /// never needs a full thread refetch.</summary>
    private static void PatchComment(ThreadState st, CommunityCommentDto updated)
    {
        for (var i = 0; i < st.Roots.Count; i++)
        {
            if (st.Roots[i].Id == updated.Id)
            {
                st.Roots[i] = updated;
                return;
            }
        }
        foreach (var replies in st.Replies.Values)
        {
            for (var i = 0; i < replies.Count; i++)
            {
                if (replies[i].Id == updated.Id)
                {
                    replies[i] = updated;
                    return;
                }
            }
        }
    }

    /// <summary>Background revalidation after a soft invalidation: refetches
    /// the first roots page plus one fresh replies page per thread that had
    /// a loaded list, then swaps everything under the gate. The visible
    /// content stays on screen until the swap - no loader flash on own
    /// writes or profile pushes.</summary>
    private static void RefreshThread(CommentOps ops, ThreadState st)
    {
        st.Refreshing = true;
        st.RefreshPending = false;
        // cancel in-flight pagination/focus applies - their pages predate the swap
        st.Generation++;
        st.FocusBusy = false;
        st.FocusExhaustedRoots.Clear();
        var generation = st.Generation;
        var loadedLists = st.Replies.Where(kv => kv.Value.Count > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        _ = Task.Run(async () =>
        {
            var page = await ops.LoadRoots!(null).ConfigureAwait(false);
            if (page == null)
            {
                lock (st.Gate)
                {
                    if (st.Generation == generation) st.Refreshing = false;
                }
                return;
            }
            var replies = new Dictionary<long, List<CommunityCommentDto>>(
                page.ReplyPreviews ?? []);
            if (ops.LoadReplies != null)
            {
                foreach (var (rootId, previous) in loadedLists)
                {
                    if (!page.Roots.Any(r => r.Id == rootId)) continue;
                    var rp = await ops.LoadReplies(rootId, null).ConfigureAwait(false);
                    if (rp != null && rp.Roots.Count > 0)
                    {
                        replies[rootId] = rp.Roots;
                    }
                    else if (rp == null)
                    {
                        // a failed refetch keeps the previous list - better
                        // slightly stale than an emptied expanded thread
                        replies[rootId] = previous;
                    }
                }
            }
            lock (st.Gate)
            {
                if (st.Generation != generation) return;
                st.Roots = page.Roots;
                st.NextCursor = page.NextCursor;
                st.Replies.Clear();
                foreach (var kv in replies)
                {
                    st.Replies[kv.Key] = kv.Value;
                }
                st.Refreshing = false;
            }
        });
    }

    private static void LoadMoreRoots(CommentOps ops, ThreadState st)
    {
        var cursor = st.NextCursor;
        var generation = st.Generation;
        _ = Task.Run(async () =>
        {
            var page = await ops.LoadRoots!(cursor).ConfigureAwait(false);
            if (page == null) return;
            lock (st.Gate)
            {
                if (st.Generation != generation) return;
                st.Roots.AddRange(page.Roots);
                st.NextCursor = page.NextCursor;
                foreach (var kv in page.ReplyPreviews ?? [])
                {
                    st.Replies[kv.Key] = kv.Value;
                }
            }
        });
    }

    private static void LoadMoreReplies(CommentOps ops, ThreadState st, long rootId, long? cursor)
    {
        var generation = st.Generation;
        _ = Task.Run(async () =>
        {
            var page = await ops.LoadReplies!(rootId, cursor).ConfigureAwait(false);
            if (page == null) return;
            lock (st.Gate)
            {
                if (st.Generation != generation) return;
                if (!st.Replies.TryGetValue(rootId, out var list))
                {
                    st.Replies[rootId] = list = [];
                }
                list.AddRange(page.Roots);
            }
        });
    }

    private MarkdownComposer ComposerFor(string key, CommentOps ops)
    {
        if (!_composers.TryGetValue(key, out var c))
        {
            _composers[key] = c = new MarkdownComposer($"cmt-{key}")
            {
                PlainText = true,
            };
        }
        c.MentionProvider = () => ops.MentionCandidates?.Invoke() ?? [];
        return c;
    }

    /// <summary>The feed's author-name idiom as a widget: the name rides the
    /// author's own profile accent at full strength, hover adds the underline
    /// and the hand cursor. Returns true on click. The text rides the
    /// drawlist while a Dummy reserves the layout rect, so the row flow and
    /// the hit-test footprint match exactly.</summary>
    private static bool DrawAccentAuthorLink(string name, Vector4 accent)
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(name);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddText(pos, SpheneUI.ColorUtils.ToU32(accent), name);
        ImGui.Dummy(size);
        if (ImGui.IsItemHovered())
        {
            drawList.AddLine(new Vector2(pos.X, pos.Y + size.Y - 1f),
                new Vector2(pos.X + size.X, pos.Y + size.Y - 1f),
                SpheneUI.ColorUtils.ToU32(accent));
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        return ImGui.IsItemClicked();
    }

    /// <summary>Small author avatar via the host's profile hook - texture
    /// key carries a content fingerprint so avatar changes version
    /// themselves instead of needing manual eviction. Returns false when
    /// no avatar was drawn.</summary>
    private static bool DrawAuthorAvatar(string? uid, CommentOps ops, float size)
    {
        if (uid == null || ops.Profile == null) return false;
        var profile = ops.Profile(uid);
        if (profile == null || string.IsNullOrEmpty(profile.Base64ProfilePicture)) return false;
        var wrap = SpheneUI.Media.Texture(
            $"comment-avatar:{uid}:{Sphene.UI.Syncshell.SyncshellCommunityView.MediaVersion(null, profile.Base64ProfilePicture)}",
            () => profile.ImageData.Value);
        if (wrap == null) return false;
        SpheneUI.Media.Avatar(wrap, size);
        return true;
    }

    /// <summary>DisplayName then Alias - a raw uid is never a display string.</summary>
    private static string? AuthorName(UserData? u)
        => u == null ? null
            : !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName
            : !string.IsNullOrWhiteSpace(u.Alias) ? u.Alias : null;
}
