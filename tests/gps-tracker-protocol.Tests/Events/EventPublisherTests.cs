#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using GpsTrackerProtocol.Events;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GpsTrackerProtocol.Tests.Events;

/// <summary>
/// Tests for <see cref="EventPublisher"/> covering handler fault isolation, re-entrancy,
/// subscription disposal and concurrent use.
/// </summary>
public class EventPublisherTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Minimal domain event used to drive the publisher in tests.
    /// </summary>
    private sealed class TestEvent : IDomainEvent
    {
        public string EventId { get; } = Guid.NewGuid().ToString();
        public DateTime Timestamp { get; } = DateTime.UtcNow;
        public string AggregateId { get; } = "test";
    }

    private static EventPublisher CreatePublisher() =>
        new(NullLogger<EventPublisher>.Instance);

    [Fact]
    public async Task PublishAsync_ShouldInvokeOtherHandlersAndNotThrow_WhenHandlerFaultsAsynchronously()
    {
        var publisher = CreatePublisher();
        var asyncFaultCalls = 0;
        var syncFaultCalls = 0;
        var healthyCalls = 0;

        publisher.Subscribe<TestEvent>(async _ =>
        {
            Interlocked.Increment(ref asyncFaultCalls);
            await Task.Yield();
            throw new InvalidOperationException("async boom");
        });
        publisher.Subscribe<TestEvent>(_ =>
        {
            Interlocked.Increment(ref syncFaultCalls);
            throw new InvalidOperationException("sync boom");
        });
        publisher.Subscribe<TestEvent>(_ =>
        {
            Interlocked.Increment(ref healthyCalls);
            return Task.CompletedTask;
        });

        var act = () => publisher.PublishAsync(new TestEvent());

        await act.Should().NotThrowAsync();
        asyncFaultCalls.Should().Be(1);
        syncFaultCalls.Should().Be(1);
        healthyCalls.Should().Be(1);
    }

    [Fact]
    public async Task PublishAsync_ShouldNotDeadlock_WhenHandlerSubscribesNewHandlerFromAnotherThread()
    {
        var publisher = CreatePublisher();
        var nestedCalls = 0;
        IDisposable? nested = null;

        publisher.Subscribe<TestEvent>(async _ =>
        {
            // Continuation runs on a thread-pool thread while PublishAsync is still in progress.
            await Task.Run(() =>
            {
                nested = publisher.Subscribe<TestEvent>(_ =>
                {
                    Interlocked.Increment(ref nestedCalls);
                    return Task.CompletedTask;
                });
            });
        });

        var publishTask = publisher.PublishAsync(new TestEvent());
        var completed = await Task.WhenAny(publishTask, Task.Delay(WaitLimit));

        completed.Should().BeSameAs(publishTask, "publishing must not deadlock on re-entrant Subscribe");
        await publishTask;
        nested.Should().NotBeNull();

        await publisher.PublishAsync(new TestEvent());
        nestedCalls.Should().Be(1, "the handler subscribed during the first publish receives the second event");

        nested!.Dispose();
    }

    [Fact]
    public async Task PublishAsync_ShouldStopDelivery_WhenSubscriptionIsDisposed()
    {
        var publisher = CreatePublisher();
        var calls = 0;

        var subscription = publisher.Subscribe<TestEvent>(_ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        });

        await publisher.PublishAsync(new TestEvent());
        calls.Should().Be(1);

        subscription.Dispose();

        await publisher.PublishAsync(new TestEvent());
        calls.Should().Be(1, "a disposed subscription must not receive further events");
    }

    [Fact]
    public async Task PublishAsync_ShouldNotThrow_WhenSubscribeUnsubscribeAndPublishRunConcurrently()
    {
        const int iterations = 1000;
        var publisher = CreatePublisher();
        var deliveries = 0;

        var persistent = publisher.Subscribe<TestEvent>(_ =>
        {
            Interlocked.Increment(ref deliveries);
            return Task.CompletedTask;
        });

        var workers = Enumerable.Range(0, iterations).Select(_ => Task.Run(async () =>
        {
            var transient = publisher.Subscribe<TestEvent>(_ =>
            {
                Interlocked.Increment(ref deliveries);
                return Task.CompletedTask;
            });

            await publisher.PublishAsync(new TestEvent());
            transient.Dispose();
        })).ToArray();

        var act = () => Task.WhenAll(workers).WaitAsync(WaitLimit);

        await act.Should().NotThrowAsync();
        deliveries.Should().BeGreaterThanOrEqualTo(iterations, "the persistent handler runs for every publish");

        persistent.Dispose();
    }
}
