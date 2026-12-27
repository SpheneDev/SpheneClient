namespace Sphene.Services.Mediator;

internal sealed class MediatorDrainCoalescer
{
    private readonly List<MessageBase> _drainEndMessages = [];
    private readonly HashSet<MessageBase> _processedMessages = [];

    public IReadOnlyList<MessageBase> DrainEndMessages => _drainEndMessages;

    public bool ShouldExecuteImmediately(MessageBase message)
    {
        if (!_processedMessages.Add(message)) return false;
        if (!message.DeferExecutionToDrainEnd) return true;

        _drainEndMessages.Add(message);
        return false;
    }
}
