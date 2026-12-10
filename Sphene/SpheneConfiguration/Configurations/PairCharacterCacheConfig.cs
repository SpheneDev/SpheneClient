using Sphene.API.Data;

namespace Sphene.SpheneConfiguration.Configurations;

public class PairCharacterCacheConfig : ISpheneConfiguration
{
    public Dictionary<string, Dictionary<string, CachedPairCharacterData>> PairCharacterDataCache { get; set; } = [];
    public Dictionary<string, Dictionary<string, Dictionary<string, CachedMinionMountData>>> PairMinionMountDataCache { get; set; } = [];
    public int Version { get; set; } = 2;

    public class CachedMinionMountData
    {
        public CharacterData? CharacterData { get; set; }
        public string ContentHash { get; set; } = string.Empty;
        public DateTimeOffset LastConfirmedUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    public class CachedPairCharacterData
    {
        public CharacterData? CharacterData { get; set; }
        public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public string DataHash { get; set; } = string.Empty;
    }
}
