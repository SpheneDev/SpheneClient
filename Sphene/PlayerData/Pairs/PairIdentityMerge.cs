using Sphene.API.Data;

namespace Sphene.PlayerData.Pairs;

/// <summary>
/// Merges a server-pushed identity update into an existing pair key.
/// UserData is a positional record whose equality spans every field, so the
/// merge decides explicitly which fields identity pushes are allowed to move.
/// </summary>
internal static class PairIdentityMerge
{
    public static UserData Apply(UserData existingKey, UserData pushedIdentity)
    {
        return existingKey with
        {
            Alias = pushedIdentity.Alias,
            DisplayName = pushedIdentity.DisplayName,
            IsSupporter = pushedIdentity.IsSupporter,
        };
    }
}
