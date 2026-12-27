using Sphene.SpheneConfiguration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Sphene.Services.Mediator;

public sealed class SpheneMediator : IHostedService
{
    private readonly System.Threading.Lock _addRemoveLock = new();
    private readonly ConcurrentDictionary<object, DateTime> _lastErrorTime = [];
    private readonly ILogger<SpheneMediator> _logger;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly ConcurrentQueue<MessageBase> _messageQueue = new();
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly SpheneConfigService _SpheneConfigService;
    private readonly ConcurrentDictionary<Type, HashSet<SubscriberAction>> _subscriberDict = [];
    private readonly UnsubscribedMessageDiagnostics _unsubscribedMessageDiagnostics = new();
    private bool _processQueue = false;
    private readonly ConcurrentDictionary<Type, MethodInfo?> _genericExecuteMethods = new();
    public SpheneMediator(ILogger<SpheneMediator> logger, PerformanceCollectorService performanceCollector, SpheneConfigService SpheneConfigService)
    {
        _logger = logger;
        _performanceCollector = performanceCollector;
        _SpheneConfigService = SpheneConfigService;
    }

    public void PrintSubscriberInfo()
    {
        foreach (var subscriber in _subscriberDict.SelectMany(c => c.Value.Select(v => v.Subscriber))
            .DistinctBy(p => p).OrderBy(p => p.GetType().FullName, StringComparer.Ordinal).ToList())
        {
            _logger.LogInformation("Subscriber {type}: {sub}", subscriber.GetType().Name, subscriber.ToString());
            StringBuilder sb = new();
            sb.Append("=> ");
            foreach (var item in _subscriberDict.Where(item => item.Value.Any(v => v.Subscriber == subscriber)).ToList())
            {
                sb.Append(item.Key.Name).Append(", ");
            }

            if (!string.Equals(sb.ToString(), "=> ", StringComparison.Ordinal))
                _logger.LogInformation("{sb}", sb.ToString());
            _logger.LogInformation("---");
        }
    }

    public void Publish<T>(T message) where T : MessageBase
    {
        if (message.KeepThreadContext)
        {
            ExecuteMessage(message);
        }
        else
        {
            _messageQueue.Enqueue(message);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting SpheneMediator");

        _ = Task.Run(async () =>
        {
            while (!_loopCts.Token.IsCancellationRequested)
            {
                while (!_processQueue)
                {
                    await Task.Delay(100, _loopCts.Token).ConfigureAwait(false);
                }

                await Task.Delay(100, _loopCts.Token).ConfigureAwait(false);

                var drainCoalescer = new MediatorDrainCoalescer();
                while (_messageQueue.TryDequeue(out var message))
                {
                    if (!drainCoalescer.ShouldExecuteImmediately(message)) continue;

                    ExecuteMessage(message);
                }

                foreach (var deferred in drainCoalescer.DrainEndMessages)
                {
                    ExecuteMessage(deferred);
                }
            }
        });

        _logger.LogInformation("Started SpheneMediator");

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _messageQueue.Clear();
        _loopCts.Cancel();
        _loopCts.Dispose();
        return Task.CompletedTask;
    }

    public bool HasSubscribers<T>() where T : MessageBase
    {
        if (!_subscriberDict.TryGetValue(typeof(T), out var subscribers) || subscribers == null)
            return false;

        _addRemoveLock.Enter();
        try
        {
            return subscribers.Count != 0;
        }
        finally
        {
            _addRemoveLock.Exit();
        }
    }

    public void PublishIfSubscribers<T>(T message) where T : MessageBase
    {
        if (!HasSubscribers<T>())
        {
            ReportUnsubscribedMessage(message.GetType());
            return;
        }

        Publish(message);
    }

    public void Subscribe<T>(IMediatorSubscriber subscriber, Action<T> action) where T : MessageBase
    {
        _addRemoveLock.Enter();
        try
        {
            _subscriberDict.TryAdd(typeof(T), []);
            if (_subscriberDict[typeof(T)].Any(p => p.Subscriber == subscriber))
            {
                _logger.LogDebug("Skipping duplicate subscription for {subscriber} to {messageType}", subscriber.GetType().Name, typeof(T).Name);
                return;
            }
            var subscriberAction = new SubscriberAction(subscriber, action);
            _subscriberDict[typeof(T)].Add(subscriberAction);
            _unsubscribedMessageDiagnostics.Reset(typeof(T));
        }
        finally
        {
            _addRemoveLock.Exit();
        }
    }

    public void Unsubscribe<T>(IMediatorSubscriber subscriber) where T : MessageBase
    {
        _addRemoveLock.Enter();
        try
        {
            if (_subscriberDict.ContainsKey(typeof(T)))
            {
                _subscriberDict[typeof(T)].RemoveWhere(p => p.Subscriber == subscriber);
            }
        }
        finally
        {
            _addRemoveLock.Exit();
        }
    }

    internal void UnsubscribeAll(IMediatorSubscriber subscriber)
    {
        _addRemoveLock.Enter();
        try
        {
            foreach (Type kvp in _subscriberDict.Select(k => k.Key))
            {
                int unSubbed = _subscriberDict[kvp]?.RemoveWhere(p => p.Subscriber == subscriber) ?? 0;
                if (unSubbed > 1)
                {
                    _logger.LogWarning("Removed {count} duplicate subscriptions for {sub} from {msg}", unSubbed, subscriber.GetType().Name, kvp.Name);
                }
            }
        }
        finally
        {
            _addRemoveLock.Exit();
        }
    }

    private void ExecuteMessage(MessageBase message)
    {
        List<SubscriberAction> subscribersCopy = [];
        if (_subscriberDict.TryGetValue(message.GetType(), out HashSet<SubscriberAction>? subscribers) && subscribers != null)
        {
            _addRemoveLock.Enter();
            try
            {
                subscribersCopy = subscribers.Where(s => s.Subscriber != null).OrderBy(k => k.Subscriber is IHighPriorityMediatorSubscriber ? 0 : 1).ToList();
            }
            finally
            {
                _addRemoveLock.Exit();
            }
        }

        if (subscribersCopy.Count == 0)
        {
            ReportUnsubscribedMessage(message.GetType());
            return;
        }

#pragma warning disable S3011 // Reflection should not be used to increase accessibility of classes, methods, or fields
        var msgType = message.GetType();
        if (!_genericExecuteMethods.TryGetValue(msgType, out var methodInfo))
        {
            _genericExecuteMethods[msgType] = methodInfo = GetType()
                 .GetMethod(nameof(ExecuteReflected), BindingFlags.NonPublic | BindingFlags.Instance)?
                 .MakeGenericMethod(msgType);
        }

        methodInfo!.Invoke(this, [subscribersCopy, message]);
#pragma warning restore S3011 // Reflection should not be used to increase accessibility of classes, methods, or fields
    }

    private void ReportUnsubscribedMessage(Type messageType)
    {
        if (_unsubscribedMessageDiagnostics.RecordDropped(messageType, DateTime.UtcNow) is { } diagnostic)
        {
            _logger.LogDebug("Dropped {count} {messageType} messages over {elapsedSeconds}s because no subscriber is active. Brief occurrences can be lifecycle-related; persistent repetition indicates a stale publisher or missing subscriber registration",
                diagnostic.DroppedCount, diagnostic.MessageType.Name, diagnostic.Elapsed.TotalSeconds);
        }
    }

    private void ExecuteReflected<T>(List<SubscriberAction> subscribers, T message) where T : MessageBase
    {
        foreach (SubscriberAction subscriber in subscribers)
        {
            try
            {
                if (_SpheneConfigService.Current.LogPerformance)
                {
                    var isSameThread = message.KeepThreadContext ? "$" : string.Empty;
                    _performanceCollector.LogPerformance(this, $"{isSameThread}Execute>{message.GetType().Name}+{subscriber.Subscriber.GetType().Name}>{subscriber.Subscriber}",
                        () => ((Action<T>)subscriber.Action).Invoke(message));
                }
                else
                {
                    ((Action<T>)subscriber.Action).Invoke(message);
                }
            }
            catch (TargetInvocationException ex)
            {
                if (_lastErrorTime.TryGetValue(subscriber, out var lastErrorTime) && lastErrorTime.Add(TimeSpan.FromSeconds(10)) > DateTime.UtcNow)
                    continue;

                _logger.LogError(ex.InnerException ?? ex, "Target invocation error executing {type} for subscriber {subscriber}",
                    message.GetType().Name, subscriber.Subscriber.GetType().Name);
                _lastErrorTime[subscriber] = DateTime.UtcNow;
            }
            catch (InvalidOperationException ex)
            {
                if (_lastErrorTime.TryGetValue(subscriber, out var lastErrorTime) && lastErrorTime.Add(TimeSpan.FromSeconds(10)) > DateTime.UtcNow)
                    continue;

                _logger.LogError(ex, "Invalid operation executing {type} for subscriber {subscriber}",
                    message.GetType().Name, subscriber.Subscriber.GetType().Name);
                _lastErrorTime[subscriber] = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                if (_lastErrorTime.TryGetValue(subscriber, out var lastErrorTime) && lastErrorTime.Add(TimeSpan.FromSeconds(10)) > DateTime.UtcNow)
                    continue;

                _logger.LogError(ex.InnerException ?? ex, "Error executing {type} for subscriber {subscriber}",
                    message.GetType().Name, subscriber.Subscriber.GetType().Name);
                _lastErrorTime[subscriber] = DateTime.UtcNow;
            }
        }
    }

    public void StartQueueProcessing()
    {
        _logger.LogInformation("Starting Message Queue Processing");
        _processQueue = true;
    }

    private sealed class SubscriberAction
    {
        public SubscriberAction(IMediatorSubscriber subscriber, object action)
        {
            Subscriber = subscriber;
            Action = action;
        }

        public object Action { get; }
        public IMediatorSubscriber Subscriber { get; }
    }
}
