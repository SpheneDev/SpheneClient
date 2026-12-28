using Microsoft.AspNetCore.SignalR.Client;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;

namespace Sphene.WebAPI;

/// <summary>Phase 4 hub wrappers - comments, reactions, reports, moderation
/// queues and notification mutes. Mirrors ApiController.Functions.Groups.cs.</summary>
public partial class ApiController
{
    internal Sphene.Services.ReactionSummaryCache Reactions { get; }

    /// <summary>Root comments page - keyset cursor on dto.Cursor.</summary>
    public async Task<CommentPageDto> GetComments(CommentPageRequestDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<CommentPageDto>(nameof(GetComments), dto).ConfigureAwait(false);
    }

    /// <summary>Replies under one root - ascending id order.</summary>
    public async Task<CommentPageDto> GetCommentReplies(CommentPageRequestDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<CommentPageDto>(nameof(GetCommentReplies), dto).ConfigureAwait(false);
    }

    /// <summary>Create a root/reply or edit an existing comment.</summary>
    public async Task<CommunityCommentDto?> UpsertComment(CommentUpsertDto dto)
    {
        CheckConnection();
        var hub = _spheneHub!;
        var result = await hub.InvokeAsync<CommunityCommentDto?>(nameof(UpsertComment), dto).ConfigureAwait(false);
        if (result != null && ReferenceEquals(hub, _spheneHub))
            NotifyCommentChanged(dto.TargetKind, dto.TargetId, dto.GroupGID ?? dto.Group?.GID, dto.OwnerUid);
        return result;
    }

    /// <summary>Author soft-delete (tombstone).</summary>
    public async Task<bool> DeleteComment(CommentUpsertDto dto)
    {
        CheckConnection();
        var hub = _spheneHub!;
        var result = await hub.InvokeAsync<bool>(nameof(DeleteComment), dto).ConfigureAwait(false);
        if (result && ReferenceEquals(hub, _spheneHub))
            NotifyCommentChanged(dto.TargetKind, dto.TargetId, dto.GroupGID ?? dto.Group?.GID, dto.OwnerUid);
        return result;
    }

    /// <summary>Moderation action - hide/restore/remove/lock/unlock.</summary>
    public async Task<CommunityCommentDto?> SetCommentModeration(CommentModerationDto dto)
    {
        CheckConnection();
        var hub = _spheneHub!;
        var result = await hub.InvokeAsync<CommunityCommentDto?>(nameof(SetCommentModeration), dto).ConfigureAwait(false);
        if (result != null && ReferenceEquals(hub, _spheneHub))
            NotifyCommentChanged(result.TargetKind, result.TargetId, result.GroupGID, dto.OwnerUid);
        return result;
    }

    private void NotifyCommentChanged(CommentTargetKind kind, long id, string? gid, string? owner)
    {
        if (gid != null)
        {
            var section = kind == CommentTargetKind.Event ? SyncshellCommunitySection.Events : SyncshellCommunitySection.News;
            Mediator.Publish(new Services.Mediator.CommunityChangedMessage(new(new GroupData(gid), section, id)));
        }
        else if (owner != null)
        {
            Mediator.Publish(new Services.Mediator.ClearProfileDataMessage(new UserData(owner)));
        }
    }

    /// <summary>State-based reaction write - Set=true ensures the row exists.</summary>
    public async Task<ReactionSummaryDto> SetReaction(ReactionSetDto dto)
    {
        CheckConnection();
        var hub = _spheneHub!;
        var summary = await Reactions.Write(dto, request => hub.InvokeAsync<ReactionSummaryDto>(nameof(SetReaction), request)).ConfigureAwait(false);
        if (ReferenceEquals(hub, _spheneHub)) Mediator.Publish(new Services.Mediator.CommunityReactionWrittenMessage());
        return summary;
    }

    /// <summary>Aggregate counts + viewer kinds for one target.</summary>
    public async Task<ReactionSummaryDto> GetReactionSummary(ReactionSetDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<ReactionSummaryDto>(nameof(GetReactionSummary), dto).ConfigureAwait(false);
    }

    /// <summary>Who-reacted listing, newest first.</summary>
    public async Task<ReactionUsersDto> GetReactionUsers(ReactionUsersRequestDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<ReactionUsersDto>(nameof(GetReactionUsers), dto).ConfigureAwait(false);
    }

    /// <summary>File a content report - server dedupes open reports.</summary>
    public async Task<bool> ReportContent(ReportCreateDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(ReportContent), dto).ConfigureAwait(false);
    }

    /// <summary>Community moderation queue - ModerateContent holders only.</summary>
    public async Task<ModerationQueueDto> GetModerationQueue(GroupDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<ModerationQueueDto>(nameof(GetModerationQueue), dto).ConfigureAwait(false);
    }

    /// <summary>Resolve/dismiss a community report.</summary>
    public async Task<bool> ResolveReport(ReportDecisionDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(ResolveReport), dto).ConfigureAwait(false);
    }

    /// <summary>Platform queue - blog reports, platform moderators only.</summary>
    public async Task<PlatformReportQueueDto> GetPlatformReportQueue()
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<PlatformReportQueueDto>(nameof(GetPlatformReportQueue)).ConfigureAwait(false);
    }

    /// <summary>Resolve/dismiss a platform-scoped blog report.</summary>
    public async Task<bool> ResolvePlatformReport(ReportDecisionDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(ResolvePlatformReport), dto).ConfigureAwait(false);
    }

    /// <summary>Admin content-report queue - scope/state/kind filters plus paging (IsAdmin only).</summary>
    public async Task<AdminContentReportPageDto> AdminGetContentReports(AdminContentReportsRequestDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<AdminContentReportPageDto>(
            nameof(AdminGetContentReports), dto).ConfigureAwait(false);
    }

    /// <summary>On-demand evidence bytes for one report - never part of queue rows.</summary>
    public async Task<ContentReportEvidenceDto?> AdminGetContentReportEvidence(long reportId)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<ContentReportEvidenceDto?>(
            nameof(AdminGetContentReportEvidence), reportId).ConfigureAwait(false);
    }

    /// <summary>Admin resolve/dismiss across every scope.</summary>
    public async Task<bool> AdminResolveContentReport(ReportDecisionDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(AdminResolveContentReport), dto).ConfigureAwait(false);
    }

    /// <summary>Admin content action on a report's target - comment moderation,
    /// post archive or profile flag.</summary>
    public async Task<bool> AdminModerateReportTarget(AdminReportActionDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(AdminModerateReportTarget), dto).ConfigureAwait(false);
    }

    /// <summary>Admin reads a report's conversation (IsAdmin only).</summary>
    public async Task<List<ReportThreadMessageDto>> AdminGetReportThread(ReportThreadKind kind, long reportId)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<List<ReportThreadMessageDto>>(
            nameof(AdminGetReportThread), kind, reportId).ConfigureAwait(false);
    }

    /// <summary>Admin posts a staff reply on a report thread (IsAdmin only).</summary>
    public async Task<bool> AdminPostReportMessage(ReportMessagePostDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(AdminPostReportMessage), dto).ConfigureAwait(false);
    }

    /// <summary>The caller's own report inbox - content + support reports merged, newest first.</summary>
    public async Task<MyReportPageDto> UserGetMyReports(int skip = 0, int take = 50)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<MyReportPageDto>(
            nameof(UserGetMyReports), skip, take).ConfigureAwait(false);
    }

    /// <summary>On-demand evidence bytes for the caller's own report.</summary>
    public async Task<ContentReportEvidenceDto?> UserGetMyReportEvidence(long reportId)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<ContentReportEvidenceDto?>(
            nameof(UserGetMyReportEvidence), reportId).ConfigureAwait(false);
    }

    /// <summary>The caller's report conversation (reporter-only).</summary>
    public async Task<List<ReportThreadMessageDto>> UserGetReportThread(ReportThreadKind kind, long reportId)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<List<ReportThreadMessageDto>>(
            nameof(UserGetReportThread), kind, reportId).ConfigureAwait(false);
    }

    /// <summary>Reply on the caller's own report - reopens a closed report.</summary>
    public async Task<bool> UserPostReportMessage(ReportMessagePostDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(
            nameof(UserPostReportMessage), dto).ConfigureAwait(false);
    }

    /// <summary>User-facing notification mute mask.</summary>
    public async Task<bool> UserSetNotificationMutes(long disabledKindsMask)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(UserSetNotificationMutes), disabledKindsMask).ConfigureAwait(false);
    }

    /// <summary>Reads the caller's notification mute mask.</summary>
    public async Task<long> UserGetNotificationMutes()
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<long>(nameof(UserGetNotificationMutes)).ConfigureAwait(false);
    }
}
