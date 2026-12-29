using System.Numerics;

namespace Sphene.UI.Syncshell;

/// <summary>Captured loading-panel geometry used to fade the same visual out over the revealed page.</summary>
internal sealed class CommunityMediaLoadingVisualState
{
    public DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    public DateTimeOffset FadeStartedAt = DateTimeOffset.MinValue;
    public Vector2 PanelMin;
    public Vector2 PanelMax;
    public Vector2 ContentOrigin;
    public string Status = string.Empty;
    public string? Detail;
    public Vector4 Accent;

    public bool HasCapturedPanel
        => PanelMax.X - PanelMin.X > 1f
           && PanelMax.Y - PanelMin.Y > 1f
           && !string.IsNullOrWhiteSpace(Status);
}

