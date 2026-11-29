namespace Sphene.Development.DevBridge.Presentation;

/// <summary>Explicit declaration binding a provider to an inventory dependency
/// record (decision D5:A - declared manifests, not inferred dataflow). The
/// Presentation Coverage Guard verifies every declared id exists in the
/// authoritative inventory and every inventory dependency routed to this
/// provider is declared. Add one attribute per dependency id.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class PresentationDependencyAttribute : Attribute
{
    public PresentationDependencyAttribute(string dependencyId) => DependencyId = dependencyId;
    public string DependencyId { get; }
}
