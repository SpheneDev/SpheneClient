namespace Sphene.Development.DevBridge.Presentation;

/// <summary>Explicit declaration of a mediator trigger the provider subscribes
/// to. The guard checks the declared set against both the provider's
/// SubscribeDirty calls and the dependency's declared triggers.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class PresentationTriggerAttribute : Attribute
{
    public PresentationTriggerAttribute(Type messageType) => MessageType = messageType;
    public Type MessageType { get; }
}
