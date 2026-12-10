#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using GpsTrackerProtocol.Domain.Models;
using Microsoft.Extensions.Logging;

namespace GpsTrackerProtocol.Events;

/// <summary>
/// In-process, thread-safe implementation of <see cref="IEventPublisher"/>.
/// Handlers are stored per event type; publishing snapshots the handler list under a lock and then awaits the handlers outside it.
/// </summary>
public class EventPublisher : IEventPublisher
{
    private readonly Dictionary<Type, List<Delegate>> _subscribers = new();
    private readonly ILogger<EventPublisher> _logger;
    private readonly object _lock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="EventPublisher"/> class.
    /// </summary>
    /// <param name="logger">Logger used for publish, subscribe and handler-error diagnostics.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="logger"/> is <c>null</c>.</exception>
    public EventPublisher(ILogger<EventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
    }

    /// <summary>
    /// Publishes an event to all handlers subscribed to its type <typeparamref name="T"/>.
    /// Exceptions thrown by individual handlers are logged and do not stop the other handlers.
    /// </summary>
    /// <typeparam name="T">The domain event type.</typeparam>
    /// <param name="event">The event instance to publish.</param>
    /// <returns>A task that completes once all subscribed handlers have finished.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="event"/> is <c>null</c>.</exception>
    public async Task PublishAsync<T>(T @event) where T : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(@event);

        _logger.LogInformation("Publishing event: {EventType} (ID: {EventId})", typeof(T).Name, @event.EventId);

        Delegate[] snapshot;
        lock (_lock)
        {
            if (!_subscribers.TryGetValue(typeof(T), out var handlers) || handlers.Count == 0)
            {
                _logger.LogDebug("No subscribers for event type: {EventType}", typeof(T).Name);
                return;
            }

            snapshot = handlers.ToArray();
        }

        var tasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            tasks[i] = InvokeHandlerAsync((Func<T, Task>)snapshot[i], @event);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task InvokeHandlerAsync<T>(Func<T, Task> handler, T @event) where T : IDomainEvent
    {
        try
        {
            await handler(@event).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in event handler for {EventType}", typeof(T).Name);
        }
    }

    /// <summary>
    /// Registers a handler for events of type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The domain event type to subscribe to.</typeparam>
    /// <param name="handler">The asynchronous callback invoked for each published event of type <typeparamref name="T"/>.</param>
    /// <returns>
    /// An <see cref="IDisposable"/> that removes this handler when disposed.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="handler"/> is <c>null</c>.</exception>
    public IDisposable Subscribe<T>(Func<T, Task> handler) where T : IDomainEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_lock)
        {
            var eventType = typeof(T);
            if (!_subscribers.ContainsKey(eventType))
                _subscribers[eventType] = new List<Delegate>();

            _subscribers[eventType].Add(handler);
            _logger.LogInformation("Subscriber added for event: {EventType}", eventType.Name);

            return new Unsubscriber<T>(_lock, _subscribers, eventType, handler);
        }
    }

    private class Unsubscriber<T> : IDisposable where T : IDomainEvent
    {
        private readonly object _gate;
        private readonly Dictionary<Type, List<Delegate>> _subscribers;
        private readonly Type _eventType;
        private readonly Delegate _handler;

        public Unsubscriber(object gate, Dictionary<Type, List<Delegate>> subscribers, Type eventType, Delegate handler)
        {
            _gate = gate;
            _subscribers = subscribers;
            _eventType = eventType;
            _handler = handler;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_subscribers.TryGetValue(_eventType, out var handlers))
                {
                    handlers.Remove(_handler);
                }
            }
        }
    }
}

// Event definitions
public class LocationUpdatedEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public string DeviceId { get; set; }
    public LocationData Location { get; set; }
}

public class JourneyStartedEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public string DeviceId { get; set; }
    public Journey Journey { get; set; }
}

public class JourneyCompletedEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public string DeviceId { get; set; }
    public Journey Journey { get; set; }
    public double TotalDistance { get; set; }
    public TimeSpan Duration { get; set; }
}

public class DeviceRegisteredEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public Device Device { get; set; }
}

public class CommandExecutedEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public string CommandId { get; set; }
    public string DeviceId { get; set; }
    public CommandStatus Status { get; set; }
}

public enum CommandStatus
{
    Pending,
    Executing,
    Completed,
    Failed
}

// New event for speed limit alerts
public class SpeedLimitExceededEvent : IDomainEvent
{
    public string EventId { get; set; } = Guid.NewGuid().ToString();
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string AggregateId { get; set; }
    public string DeviceId { get; set; }
    public double Speed { get; set; }
    public double MaxSpeed { get; set; }
}
