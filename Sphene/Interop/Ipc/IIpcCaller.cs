namespace Sphene.Interop.Ipc;

public interface IIpcCaller : IDisposable
{
    bool APIAvailable { get; }
    /// <summary>Last observed remote API version string (e.g. "6.4"), set by
    /// callers whose availability gate invokes a version callgate. Null when
    /// the caller has no version gate or has not observed one yet.</summary>
    string? ApiVersionDetail => null;
    void CheckAPI();
}
