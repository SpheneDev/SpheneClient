using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.WebAPI;
using Microsoft.Extensions.Logging;
using Sphene.UI.Components;
using Sphene.UI.Design;

namespace Sphene.UI.Syncshell;

/// <summary>
/// Standalone photo viewer popped out of a syncshell community gallery - the same lightbox chrome as the in-page overlay,
/// with the image filling the window. Opened via OpenSyncshellImageViewerMessage.
/// </summary>
public sealed class SyncshellImageViewerUI : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly HashSet<long> _fullResolutionRequested = [];
    /// <summary>Image ids whose full-content outcome is known - keeps the preview+spinner state alive only while a resolution is genuinely in flight.</summary>
    private readonly HashSet<long> _fullResolutionSettled = [];
    private readonly System.Threading.Lock _fullResolutionLock = new();
    /// <summary>"{gid}:{imageId}" keys already reported as viewed this open - the server dedups again, this just saves repeat calls.</summary>
    private readonly HashSet<string> _viewMarked = [];
    private List<SyncshellGalleryImageDto> _images = [];
    private int _index;
    private string _gid = string.Empty;
    private bool _resolveFullImages;
    private int _openSerial;
    private bool _fullResolutionPending;
    private FullImageResolution? _completedFullImageResolution;
    private bool _gripHeld;
    private float _gripAnim;

    public SyncshellImageViewerUI(ILogger<SyncshellImageViewerUI> logger,
        SpheneMediator mediator, ApiController apiController,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Gallery###SyncshellImageViewer", performanceCollectorService)
    {
        _apiController = apiController;
        Size = new Vector2(860, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new()
        {
            MinimumSize = new(520, 420)
        };

        Mediator.Subscribe<OpenSyncshellImageViewerMessage>(this, (msg) =>
        {
            _logger.LogDebug("[CommUi] viewer open gid={Gid} count={Count} (popout)",
                msg.GroupGid, msg.Images.Count);
            lock (_fullResolutionLock)
            {
                _openSerial++;
                _fullResolutionPending = false;
                _completedFullImageResolution = null;
                _fullResolutionRequested.Clear();
                _fullResolutionSettled.Clear();
            }
            _viewMarked.Clear();
            _images = msg.Images;
            _index = msg.StartIndex;
            _gid = msg.GroupGid;
            _resolveFullImages = msg.ResolveFullImages;
            WindowName = $"{msg.Title ?? $"{msg.GroupGid} · Gallery"}###SyncshellImageViewer";
            IsOpen = true;
            BringToFront();
        });
        Mediator.Subscribe<SessionContentWipedMessage>(this, _ =>
        {
            _images = [];
            IsOpen = false;
        });

        Flags = ImGuiWindowFlags.NoCollapse;
    }

    protected override bool ChromeHasTitleBar => false;

    /// <summary>
    /// WindowBorderSize 0 kills ImGui's native resize zones and corner items win grips by submission order -
    /// a fully transparent hairline border restores the zones (hit-tested in Begin before items exist).
    /// </summary>
    public override void PreDraw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 6f);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        ImGui.PopStyleColor();
        ImGui.PopStyleVar();
    }

    protected override void DrawInternal()
    {
        ApplyCompletedFullImageResolution();
        if (_images.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Images, "No photos",
                "Nothing to show right now.");
            return;
        }

        EnsureFullImageResolution(_index);
        EnsureImageViewMarked(_index);
        var keepOpen = SyncshellImageViewer.Draw(_images, _index, "viewer-popout:",
            _gid, closeOnBackdrop: false,
            setIndex: i => _index = i,
            onClose: () =>
            {
                _logger.LogDebug("[CommUi] viewer closed (popout)");
                IsOpen = false;
            },
            onPopOut: null, standalone: true,
            onLike: i => _ = ToggleImageLike(i),
            isResolvingFullImage: IsResolvingFullImage);
        if (!keepOpen)
        {
            _logger.LogDebug("[CommUi] viewer close via keepOpen (popout)");
            IsOpen = false;
        }
        // Themed resize grip over the native hit zone - the chrome hides the stock grip color,
        // so without the stamp the corner still drags but shows nothing.
        SpheneUI.Chrome.GripCorner(ImGui.GetWindowPos() + ImGui.GetWindowSize(),
            _gripHeld, _gripAnim, out _gripHeld, out _gripAnim);
    }

    /// <summary>
    /// Starts the one-shot full-resolution lookup for the visible community photo -
    /// the feed intentionally ships compact thumbnails;
    /// applying the result happens in Draw so no window state mutates off-thread.
    /// </summary>
    private void EnsureFullImageResolution(int index)
    {
        if (!_resolveFullImages)
        {
            return;
        }
        // Profile-gallery surfaces carry their own key prefixes and always ship
        // full payloads - only a gid-less feed photo resolves through the hub.
        var profilePhoto = string.IsNullOrWhiteSpace(_gid);
        if (!profilePhoto
            && (_gid.StartsWith("own:", StringComparison.Ordinal)
                || _gid.StartsWith("friend:", StringComparison.Ordinal)
                || _gid.StartsWith("pub:", StringComparison.Ordinal)))
        {
            return;
        }
        if (index < 0 || index >= _images.Count)
        {
            return;
        }

        var current = _images[index];
        if (!string.IsNullOrEmpty(current.ImageMediaHash))
        {
            // Hash-backed media already resolves through the content-addressed file cache. Only legacy base64 rows need the hub-side
            // original.
            return;
        }

        var imageId = current.Id;
        if (imageId <= 0)
        {
            return;
        }

        int serial;
        lock (_fullResolutionLock)
        {
            if (_fullResolutionPending || !_fullResolutionRequested.Add(imageId))
            {
                return;
            }
            _fullResolutionPending = true;
            serial = _openSerial;
        }
        _ = ResolveFullImageAsync(serial, _gid, imageId, profilePhoto);
    }

    /// <summary>
    /// True while the image still shows a thumbnail preview with the full content pending -
    /// feed rows carry resolving state until the hub upgrade lands or hash-backed bytes arrive.
    /// </summary>
    private bool IsResolvingFullImage(SyncshellGalleryImageDto img)
        => _resolveFullImages && !_fullResolutionSettled.Contains(img.Id);

    /// <summary>
    /// Reports the visible photo as viewed once per open - same gid routing as the like toggle;
    /// the uploader's own reads and the own-profile surface never count.
    /// </summary>
    private void EnsureImageViewMarked(int index)
    {
        if (index < 0 || index >= _images.Count)
        {
            return;
        }
        var img = _images[index];
        var key = $"{_gid}:{img.Id}";
        if (!_viewMarked.Add(key))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (IsProfileGalleryKey())
                {
                    if (IsOwnProfileKey())
                    {
                        return;
                    }
                    await _apiController.UserMarkProfileGalleryImageViewed(
                        new UserProfileGalleryImageRequestDto(
                            new UserData(_apiController.UID), img.Id))
                        .ConfigureAwait(false);
                }
                else
                {
                    if (string.Equals(img.UploadedByUid, _apiController.UID, StringComparison.Ordinal))
                    {
                        return;
                    }
                    await _apiController.GroupMarkCommunityGalleryImageViewed(
                        new SyncshellGalleryImageRequestDto(new GroupData(_gid), img.Id))
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Popout photo view mark failed gid={Gid} image={ImageId}",
                    _gid, img.Id);
            }
        });
    }

    private bool IsProfileGalleryKey()
        => string.IsNullOrEmpty(_gid)
            || _gid.StartsWith("own:", StringComparison.Ordinal)
            || _gid.StartsWith("friend:", StringComparison.Ordinal)
            || _gid.StartsWith("pub:", StringComparison.Ordinal);

    private bool IsOwnProfileKey()
        => _gid.StartsWith("own:", StringComparison.Ordinal);

    private async Task ResolveFullImageAsync(int serial, string gid, long imageId, bool profilePhoto)
    {
        FullImageResolution resolution;
        try
        {
            SyncshellGalleryImageDto? image;
            if (profilePhoto)
            {
                // Gid-less feed rows are profile-gallery photos - the owner is resolved server-side from the image id.
                var profile = await _apiController.UserGetProfileGalleryImage(
                    new UserProfileGalleryImageRequestDto(new UserData(_apiController.UID), imageId))
                    .ConfigureAwait(false);
                image = profile == null ? null : new SyncshellGalleryImageDto(
                    profile.Id, string.Empty, profile.ImageBase64, profile.FileName,
                    profile.ContentType, profile.Size, profile.Caption, profile.SortOrder,
                    profile.CreatedAt, profile.AlbumId, null,
                    SyncshellGalleryImageStatus.Published, profile.LikeCount, profile.LikedByMe,
                    ImageMediaHash: profile.ImageMediaHash, ViewCount: profile.ViewCount);
            }
            else
            {
                image = await _apiController.GroupGetCommunityGalleryImage(
                    new SyncshellGalleryImageRequestDto(new GroupData(gid), imageId))
                    .ConfigureAwait(false);
            }
            resolution = new FullImageResolution(serial, gid, imageId, image, null);
        }
        catch (Exception ex)
        {
            resolution = new FullImageResolution(serial, gid, imageId, null, ex);
        }

        lock (_fullResolutionLock)
        {
            if (serial == _openSerial)
            {
                _completedFullImageResolution = resolution;
            }
        }
    }

    private void ApplyCompletedFullImageResolution()
    {
        FullImageResolution? resolution;
        int currentSerial;
        lock (_fullResolutionLock)
        {
            resolution = _completedFullImageResolution;
            currentSerial = _openSerial;
            _completedFullImageResolution = null;
            if (resolution != null)
            {
                _fullResolutionPending = false;
            }
        }
        if (resolution == null || resolution.Serial != currentSerial)
        {
            return;
        }
        if (resolution.Error != null)
        {
            _logger.LogDebug(resolution.Error,
                "Popout full image resolve failed gid={Gid} image={ImageId}",
                resolution.Gid, resolution.ImageId);
            _fullResolutionSettled.Add(resolution.ImageId);
            return;
        }
        if (resolution.Image == null)
        {
            _logger.LogDebug("Popout full image unavailable gid={Gid} image={ImageId}",
                resolution.Gid, resolution.ImageId);
            _fullResolutionSettled.Add(resolution.ImageId);
            return;
        }

        var index = _images.FindIndex(i => i.Id == resolution.ImageId);
        if (index < 0)
        {
            return;
        }

        var current = _images[index];
        var upgraded = new List<SyncshellGalleryImageDto>(_images);
        upgraded[index] = resolution.Image with
        {
            LikedByMe = current.LikedByMe,
            LikeCount = current.LikeCount
        };
        _images = upgraded;
        _fullResolutionSettled.Add(resolution.ImageId);
        _logger.LogDebug("[CommUi] viewer full image resolved gid={Gid} image={ImageId}",
            resolution.Gid, resolution.ImageId);
    }

    /// <summary>
    /// Optimistic like toggle - popouts carry an "own:{uid}"/"friend:{uid}" key or the real group gid;
    /// the popout-local list is patched in place.
    /// </summary>
    private async Task ToggleImageLike(int index)
    {
        if (index < 0 || index >= _images.Count)
        {
            return;
        }
        var img = _images[index];
        _images[index] = img with
        {
            LikedByMe = !img.LikedByMe,
            LikeCount = Math.Max(0, img.LikeCount + (img.LikedByMe ? -1 : 1))
        };
        try
        {
            var isProfile = string.IsNullOrEmpty(_gid)
                || _gid.StartsWith("own:", StringComparison.Ordinal)
                || _gid.StartsWith("friend:", StringComparison.Ordinal)
                || _gid.StartsWith("pub:", StringComparison.Ordinal);
            if (isProfile)
            {
                var result = await _apiController.UserToggleProfileGalleryImageLike(
                    new UserProfileGalleryImageLikeDto(new UserData(_apiController.UID), img.Id))
                    .ConfigureAwait(false);
                if (result != null && index < _images.Count && _images[index].Id == result.ImageId)
                {
                    _images[index] = _images[index] with
                    {
                        LikedByMe = result.LikedByMe, LikeCount = result.LikeCount
                    };
                }
            }
            else
            {
                var result = await _apiController.GroupToggleCommunityGalleryImageLike(
                    new SyncshellGalleryImageLikeDto(new GroupData(_gid), img.Id, false, 0))
                    .ConfigureAwait(false);
                if (result != null && index < _images.Count && _images[index].Id == result.ImageId)
                {
                    _images[index] = _images[index] with
                    {
                        LikedByMe = result.Liked, LikeCount = result.Count
                    };
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Popout photo like toggle failed");
        }
    }

    private sealed record FullImageResolution(int Serial, string Gid, long ImageId,
        SyncshellGalleryImageDto? Image, Exception? Error);
}
