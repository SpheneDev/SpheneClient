namespace Sphene.Services.Mediator;

#pragma warning disable MA0048
public abstract record MessageBase
{
    public virtual bool KeepThreadContext => false;

    /// <summary>Defers the first execution of this message to the end of the current mediator drain.
    /// Use only for idempotent messages whose subscribers re-read current state during execution.</summary>
    public virtual bool DeferExecutionToDrainEnd => false;
}

public record SameThreadMessage : MessageBase
{
    public override bool KeepThreadContext => true;
}
#pragma warning restore MA0048
