namespace Sphene.UI.Design;

/// <summary>
/// Marks a ThemeConfiguration property as runtime-only state -
/// excluded from ApplyFrom so applying presets or resetting a theme never overwrites live UI toggles.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ThemeRuntimeAttribute : Attribute
{
}
