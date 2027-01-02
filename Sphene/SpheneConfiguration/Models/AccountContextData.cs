using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;

namespace Sphene.SpheneConfiguration.Models;

/// <summary>
/// Persisted state that belongs to exactly one (server, account) session context. Buckets live in
/// <see cref="SpheneConfig.AccountContexts"/> keyed by server-hash + UID; the first bind on an
/// install migrates the matching legacy global fields on <see cref="SpheneConfig"/> into the bucket.
/// </summary>
[Serializable]
public class AccountContextData
{
    public List<LocationInfo> OwnedHousingProperties { get; set; } = new();
    public List<VerifiedHousingProperty> VerifiedOwnedHousingProperties { get; set; } = new();
    public Dictionary<string, Dictionary<string, List<AreaBoundLocationDto>>> SuspendedAreaBoundLocationsByGroupAndProperty { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> AreaBoundAutoPausedSyncshells { get; set; } = [];
    public List<string> SeenInboxNotificationIds { get; set; } = new();
    public bool AutoLodestoneAvatarApplied { get; set; }
}
