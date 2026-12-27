using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;

namespace Sphene.Interop.Ipc;

/// <summary>
/// Groups a syncshell's bound-area rows into distinct travel properties:
/// interior floors/rooms of one house collapse to the plot; each apartment unit stays separate; unresolvable rows drop.
/// </summary>
public static class EventDestinationGrouping
{
    /// <summary>Bound locations to validated property candidates, deduped and ordered deterministically.</summary>
    public static List<EventDestinationDto> PropertyCandidates(
        IEnumerable<LocationInfo> locations)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<EventDestinationDto>();
        foreach (var loc in locations)
        {
            var key = loc.HouseId == LifestreamAddressMapping.ApartmentHouseId
                ? $"a:{loc.ServerId}:{loc.TerritoryId}:{loc.WardId}:{loc.RoomId}"
                : $"h:{loc.ServerId}:{loc.TerritoryId}:{loc.WardId}:{loc.HouseId}";
            if (!seen.Add(key)) continue;
            var dest = LifestreamAddressMapping.FromLocationInfo(loc);
            if (dest != null)
            {
                result.Add(dest);
            }
        }
        result.Sort(static (a, b) => a.WorldId != b.WorldId
            ? a.WorldId.CompareTo(b.WorldId)
            : a.Ward != b.Ward ? a.Ward.CompareTo(b.Ward)
            : a.Plot != b.Plot ? a.Plot.CompareTo(b.Plot)
            : a.Room.CompareTo(b.Room));
        return result;
    }
}
