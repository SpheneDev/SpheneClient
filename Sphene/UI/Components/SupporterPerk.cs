using Dalamud.Interface;
using System.Numerics;

namespace Sphene.UI.Components;

/// <summary>
/// One supporter benefit (icon + accent color + title + description) shown in the supporter perk lists -
/// new perks register in SupporterPerks.All, no UI changes needed.
/// </summary>
internal readonly record struct SupporterPerk(
    FontAwesomeIcon Icon, Vector4 Color, string Title, string Description);
