namespace Sphene.Services;

/// <summary>Budget-aware trimming of diagnostics entries for the bounded report package.
/// Newest entries win because they sit closest to whatever prompted the report; at least
/// the single newest entry is always kept even when it alone exceeds the budget.</summary>
public static class SupportDiagnosticsBudgetTrim
{
    private const int PerEntryOverheadChars = 96;

    public static List<SupportDiagnosticsEntry> TrimToBudget(IReadOnlyList<SupportDiagnosticsEntry> entries, long byteBudget)
    {
        var included = new List<SupportDiagnosticsEntry>(entries.Count);
        var budget = byteBudget;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var cost = entries[i].Message.Length + (entries[i].Exception?.Length ?? 0) + PerEntryOverheadChars;
            if (cost > budget && included.Count > 0) break;
            budget -= cost;
            included.Add(entries[i]);
        }
        included.Reverse();
        return included;
    }
}
