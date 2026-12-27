// Mirrors Lifestream's AddressBookEntryTuple field order exactly (Lifestream/Data/AddressBookEntry.cs) -
// the IPC boundary is the ValueTuple shape, never the field names.
global using LifestreamAddressTuple = (string Name, int World, int City, int Ward,
    int PropertyType, int Plot, int Apartment, bool ApartmentSubdivision,
    bool AliasEnabled, string Alias);

using Sphene.API.Data.Enum;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;

namespace Sphene.Interop.Ipc;

/// <summary>
/// Pure conversion between Sphene location data and Lifestream's AddressBookEntryTuple - fails closed (null),
/// never guesses. No Dalamud dependencies.
/// </summary>
public static class LifestreamAddressMapping
{
    /// <summary>Lifestream ResidentialAetheryteKind int values (aetheryte row ids, not a sequential district index).</summary>
    public static int CityCodeFor(ResidentialDistrict district) => district switch
    {
        ResidentialDistrict.LavenderBeds => 2,
        ResidentialDistrict.Mist => 8,
        ResidentialDistrict.Goblet => 9,
        ResidentialDistrict.Empyreum => 70,
        ResidentialDistrict.Shirogane => 111,
        _ => -1,
    };

    /// <summary>Lifestream <c>PropertyType</c>: House = 0, Apartment = 1.</summary>
    public const int PropertyTypeHouse = 0;
    public const int PropertyTypeApartment = 1;

    /// <summary>Sphene's apartment-building marker in <see cref="LocationInfo.HouseId"/>.</summary>
    public const uint ApartmentHouseId = 100;

    /// <summary>Converts a normalized HousingDestinationAddress to the IPC tuple - null when the district is unmapped.</summary>
    public static LifestreamAddressTuple? ToTuple(HousingDestinationAddress address,
        string? name = null)
    {
        var city = CityCodeFor(address.District);
        if (city < 0 || address.Ward is < EventDestinationValidator.MinWard
            or > EventDestinationValidator.MaxWard)
        {
            return null;
        }
        return ("", (int)address.WorldId, city, address.Ward,
            address.IsApartment ? PropertyTypeApartment : PropertyTypeHouse,
            address.IsApartment ? 0 : address.Plot,
            address.IsApartment ? address.Room : 0,
            address.IsApartment && address.ApartmentSubdivision,
            false, name ?? "");
    }

    /// <summary>Converts a validated EventDestinationDto to the IPC tuple - null for non-housing kinds or invalid data.</summary>
    public static LifestreamAddressTuple? ToTuple(EventDestinationDto? destination,
        string? name = null)
        => EventDestinationValidator.TryResolveHousingAddress(destination, out var address)
            ? ToTuple(address, name)
            : null;

    /// <summary>
    /// Builds a destination snapshot from a LocationInfo - null for non-housing, unknown districts or unresolvable plot/room.
    /// Interior rooms keep their number as display metadata.
    /// </summary>
    public static EventDestinationDto? FromLocationInfo(LocationInfo location)
    {
        if (location.WardId == 0 || location.ServerId == 0) return null;
        var district = EventDestinationValidator.DistrictFromTerritoryId(location.TerritoryId);
        if (district == ResidentialDistrict.Unknown) return null;

        if (location.HouseId == ApartmentHouseId)
        {
            if (location.RoomId == 0 || location.RoomId > EventDestinationValidator.MaxRoom) return null;
            return EventDestinationValidator.Sanitize(new EventDestinationDto
            {
                Kind = (int)EventDestinationKind.HousingAddress,
                WorldId = location.ServerId,
                DistrictTerritoryId = location.TerritoryId,
                Ward = checked((int)location.WardId),
                IsApartment = true,
                Room = checked((int)location.RoomId),
                // LocationInfo.DivisionId holds HouseId.ApartmentDivision for apartments -
                // Lifestream treats division 1 as the subdivision wing.
                ApartmentSubdivision = location.DivisionId == 1,
            });
        }

        if (location.HouseId == 0 || location.HouseId > EventDestinationValidator.MaxPlot) return null;
        return EventDestinationValidator.Sanitize(new EventDestinationDto
        {
            Kind = (int)EventDestinationKind.HousingAddress,
            WorldId = location.ServerId,
            DistrictTerritoryId = location.TerritoryId,
            Ward = checked((int)location.WardId),
            Plot = checked((int)location.HouseId),
            // Interior room (FC chambers) is display-only - clamp instead of rejecting the whole plot address on a surprising value.
            Room = location.RoomId > EventDestinationValidator.MaxRoom
                ? 0 : checked((int)location.RoomId),
        });
    }
}
