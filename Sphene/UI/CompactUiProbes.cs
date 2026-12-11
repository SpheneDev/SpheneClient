using System.Numerics;

namespace Sphene.UI;

/// <summary>Measured item rectangles of key CompactUI interactive elements,
/// captured at their actual render sites. Consumed by the UI workbench
/// verification harness so interaction tests use measured positions instead
/// of hardcoded coordinates. Call sites are compiled only in dev-bridge or
/// workbench builds; production never reports.</summary>
public static class CompactUiProbes
{
    public static Vector2 FilterInputMin { get; private set; }
    public static Vector2 FilterInputMax { get; private set; }
    public static Vector2 FilterClearMin { get; private set; }
    public static Vector2 FilterClearMax { get; private set; }
    public static bool FilterProbeValid { get; private set; }
    public static Vector2 FilterTabMin { get; private set; }
    public static Vector2 FilterTabMax { get; private set; }
    public static bool FilterTabProbeValid { get; private set; }
    public static Vector2 OpenProfileMin { get; private set; }
    public static Vector2 OpenProfileMax { get; private set; }
    public static bool OpenProfileProbeValid { get; private set; }
    public static Vector2 UnpairMin { get; private set; }
    public static Vector2 UnpairMax { get; private set; }
    public static bool UnpairProbeValid { get; private set; }
    private static readonly Dictionary<string, (Vector2 Min, Vector2 Max)> PairMenuProbes = new(StringComparer.Ordinal);

    public static void BeginFrame()
    {
        PairMenuProbes.Clear();
        OpenProfileProbeValid = false;
        UnpairProbeValid = false;
    }

    public static void ReportPairMenuProbe(string uid, Vector2 min, Vector2 max)
    {
        if (!string.IsNullOrEmpty(uid) && !PairMenuProbes.ContainsKey(uid)) PairMenuProbes[uid] = (min, max);
    }

    public static bool TryGetPairMenuProbe(string uid, out Vector2 min, out Vector2 max)
    {
        if (PairMenuProbes.TryGetValue(uid, out var probe))
        {
            min = probe.Min;
            max = probe.Max;
            return true;
        }
        min = default;
        max = default;
        return false;
    }

    public static void ReportOpenProfileProbe(Vector2 min, Vector2 max)
    {
        OpenProfileMin = min;
        OpenProfileMax = max;
        OpenProfileProbeValid = true;
    }

    public static void ReportUnpairProbe(Vector2 min, Vector2 max)
    {
        UnpairMin = min;
        UnpairMax = max;
        UnpairProbeValid = true;
    }

    public static void ReportFilterTabProbe(Vector2 min, Vector2 max)
    {
        FilterTabMin = min;
        FilterTabMax = max;
        FilterTabProbeValid = true;
    }

    public static void ReportFilterProbe(Vector2 inputMin, Vector2 inputMax, Vector2 clearMin, Vector2 clearMax)
    {
        FilterInputMin = inputMin;
        FilterInputMax = inputMax;
        FilterClearMin = clearMin;
        FilterClearMax = clearMax;
        FilterProbeValid = true;
    }

    public static void Reset()
    {
        FilterProbeValid = false;
        OpenProfileProbeValid = false;
        UnpairProbeValid = false;
        PairMenuProbes.Clear();
    }
}
