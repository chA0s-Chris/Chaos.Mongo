// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Integrity;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The events that a <see cref="MultiEventStreamAppendBatch"/> appends to one event stream of
/// <typeparamref name="TAggregate"/>.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
public sealed class MultiEventStreamAppendEntry<TAggregate> : MultiEventStreamAppendEntry
    where TAggregate : class, IAggregate, new()
{
    internal MultiEventStreamAppendEntry(IReadOnlyList<Event<TAggregate>> events, Int64? expectedRevision)
        : base(events[0].AggregateId, typeof(TAggregate), expectedRevision)
    {
        Events = events;
    }

    /// <summary>
    /// Gets the events in the order they are appended.
    /// </summary>
    public IReadOnlyList<Event<TAggregate>> Events { get; }

    /// <inheritdoc/>
    internal override EventStreamAppend CreateAppend(IMongoHelper mongoHelper, IServiceProvider serviceProvider)
    {
        var options = serviceProvider.GetService<MongoEventStoreOptions<TAggregate>>()
                      ?? throw new InvalidOperationException(
                          $"No event store is registered for aggregate type '{typeof(TAggregate)}'. " +
                          $"Register it with {nameof(MongoBuilderExtensions.WithEventStore)}<TAggregate>().");

        return new EventStreamAppend<TAggregate>(mongoHelper,
                                                 options,
                                                 new EventStreamSealer<TAggregate>(mongoHelper, options),
                                                 AggregateId,
                                                 Events.ToList(),
                                                 ExpectedRevision);
    }
}
