namespace Sphene.Services;

/// <summary>
/// Travel state for the UI - <see cref="TravelRequested"/> only means the IPC returned;
/// the watch resolves to AlreadyAtDestination or TravelFailed.
/// </summary>
public enum LifestreamTravelState
{
    Unavailable,
    DestinationUnsupported,
    AlreadyAtDestination,
    Busy,
    Ready,
    TravelRequested,
    TravelFailed,
}
