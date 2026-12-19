using System.Collections.Concurrent;

namespace Sphene.Services.Mediator;

public sealed class UnsubscribedMessageDiagnostics
{
    private const int SustainedMinimumDroppedMessages = 10;
    private const int BurstMinimumDroppedMessages = 50;
    private static readonly TimeSpan SustainedWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InactivityResetWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Type, DroppedMessageState> _states = [];

    public Diagnostic? RecordDropped(Type messageType, DateTime utcNow)
    {
        var state = _states.GetOrAdd(messageType, static _ => new DroppedMessageState());
        lock (state)
        {
            if (state.LastDroppedAt == default || utcNow - state.LastDroppedAt > InactivityResetWindow)
            {
                state.DroppedCount = 0;
                state.WindowStartedAt = utcNow;
            }

            state.DroppedCount++;
            state.LastDroppedAt = utcNow;

            var isBurst = state.DroppedCount >= BurstMinimumDroppedMessages;
            var isSustained = state.DroppedCount >= SustainedMinimumDroppedMessages
                && utcNow - state.WindowStartedAt >= SustainedWindow;
            if (!isBurst && !isSustained)
                return null;

            if (state.LastReportedAt != default && utcNow - state.LastReportedAt < RepeatInterval)
                return null;

            var diagnostic = new Diagnostic(messageType, state.DroppedCount, utcNow - state.WindowStartedAt, state.LastReportedAt != default);
            state.LastReportedAt = utcNow;
            state.DroppedCount = 0;
            state.WindowStartedAt = utcNow;
            return diagnostic;
        }
    }

    public void Reset(Type messageType)
    {
        _states.TryRemove(messageType, out _);
    }

    public sealed record Diagnostic(Type MessageType, int DroppedCount, TimeSpan Elapsed, bool IsRepeat);

    private sealed class DroppedMessageState
    {
        public int DroppedCount { get; set; }
        public DateTime WindowStartedAt { get; set; }
        public DateTime LastDroppedAt { get; set; }
        public DateTime LastReportedAt { get; set; }
    }
}
