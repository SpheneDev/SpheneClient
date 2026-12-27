namespace Sphene.UI.Design;

public static class ThemePropertyCopier
{
    /// <summary>
    /// Copies all theme properties from <paramref name="source"/> to <paramref name="target"/> -
    /// delegates to ThemeConfiguration.ApplyFrom so new properties are picked up automatically.
    /// </summary>
    public static void Copy(ThemeConfiguration source, ThemeConfiguration target)
    {
        target.ApplyFrom(source);
    }
}
