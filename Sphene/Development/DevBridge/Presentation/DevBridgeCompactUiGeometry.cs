using System.Numerics;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>Last reported live CompactUI window geometry, written on the UI
/// thread from inside the production window draw and read by the ui-settings
/// presentation projection. Dev-bridge only; never persisted.</summary>
internal static class DevBridgeCompactUiGeometry
{
    public static Vector2 Size { get; private set; }
    public static Vector2 Position { get; private set; }
    public static float FontGlobalScale { get; private set; } = 1f;
    public static bool Valid { get; private set; }
    public static float FontSizeEffective { get; private set; }
    public static Vector2 FramebufferScale { get; private set; }
    public static (string Text, Vector2 Size)[] TextMeasures { get; private set; } = [];

    public static void Report(Vector2 size, Vector2 position, float fontGlobalScale)
    {
        Size = size;
        Position = position;
        FontGlobalScale = fontGlobalScale;
        Valid = size.X > 1f && size.Y > 1f;
    }

    public static (string, Vector2)[]? GameFontTextMeasures { get; private set; }
    public static float GameFontSizeEffective { get; private set; }
    public static Dalamud.Interface.ManagedFontAtlas.IFontHandle? GameFontHandle { get; set; }

    public static void ReportGameFontMetrics(float fontSizeEffective, (string, Vector2)[] measures)
    {
        GameFontSizeEffective = fontSizeEffective;
        GameFontTextMeasures = measures;
    }

    public static void ReportFontMetrics(float fontSizeEffective, Vector2 framebufferScale, (string, Vector2)[] measures)
    {
        FontSizeEffective = fontSizeEffective;
        FramebufferScale = framebufferScale;
        TextMeasures = measures;
    }
}
