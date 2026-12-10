namespace Sphene.WebAPI.SignalR.Utils;

/// <summary>
/// Direction-aware version compatibility between this client and the connected server.
/// Distinguishes who must act: the user (client too old) or the server maintainer
/// (server too old for this client).
/// </summary>
public enum ClientVersionStatus
{
    /// <summary>Client matches the server expectations - no banner.</summary>
    Current,
    /// <summary>Server knows a newer client version but the connection still works - update recommended.</summary>
    ClientOutdated,
    /// <summary>Client is too old for the server API - the user must update to connect.</summary>
    ClientIncompatible,
    /// <summary>Server is too old for this client - the user cannot act, the server maintainer must update.</summary>
    ServerOutdated,
}
