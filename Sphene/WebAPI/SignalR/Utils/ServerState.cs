namespace Sphene.WebAPI.SignalR.Utils;

public enum ServerState
{
    Offline,
    Connecting,
    Reconnecting,
    Disconnecting,
    Disconnected,
    Connected,
    AwaitingIdentitySetup,
    Unauthorized,
    VersionMisMatch,
    RateLimited,
    NoSecretKey,
    MultiChara,
    OAuthMisconfigured,
    OAuthLoginTokenStale,
    NoAutoLogon
}
