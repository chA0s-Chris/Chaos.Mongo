// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

/// <summary>
/// The events that a <see cref="MultiEventStreamAppendBatch"/> appends to one event stream. A stream is identified by
/// <see cref="AggregateType"/> and <see cref="AggregateId"/>.
/// </summary>
/// <remarks>
/// Entries are created only by <see cref="MultiEventStreamAppendBatch.Add{TAggregate}"/>. Every entry is a
/// <see cref="MultiEventStreamAppendEntry{TAggregate}"/>, which exposes the events.
/// </remarks>
public abstract class MultiEventStreamAppendEntry
{
    private protected MultiEventStreamAppendEntry(Guid aggregateId, Type aggregateType, Int64? expectedRevision)
    {
        AggregateId = aggregateId;
        AggregateType = aggregateType;
        ExpectedRevision = expectedRevision;
    }

    /// <summary>
    /// Gets the identifier of the aggregate, taken from the first event when the entry was added.
    /// </summary>
    public Guid AggregateId { get; }

    /// <summary>
    /// Gets the type of the aggregate.
    /// </summary>
    public Type AggregateType { get; }

    /// <summary>
    /// Gets the aggregate revision the caller prepared the events against, or <c>null</c> to skip the check.
    /// </summary>
    public Int64? ExpectedRevision { get; }

    /// <summary>
    /// Creates the append of this entry with the options of the event store registered for its aggregate type.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no event store is registered for the aggregate type.
    /// </exception>
    internal abstract EventStreamAppend CreateAppend(IMongoHelper mongoHelper, IServiceProvider serviceProvider);
}
