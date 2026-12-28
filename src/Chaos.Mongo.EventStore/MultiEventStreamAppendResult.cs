// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

/// <summary>
/// The aggregates that a multi-stream append produced, with all events applied.
/// </summary>
public sealed class MultiEventStreamAppendResult
{
    private readonly Dictionary<(Type AggregateType, Guid AggregateId), IAggregate> _aggregates;

    /// <summary>
    /// Initializes a new instance of the <see cref="MultiEventStreamAppendResult"/> class. The event store creates the
    /// results of an append; the constructor is public for test doubles of <see cref="IMultiEventStreamAppender"/>.
    /// </summary>
    /// <remarks>
    /// This constructor identifies each aggregate by its runtime type, because it does not know the type of the stream.
    /// Pass instances of exactly the aggregate type that the code under test requests: <see cref="Get{TAggregate}"/>
    /// does not find an instance of a subclass, such as a fake or a mock, by its base type. The result of an actual
    /// append identifies aggregates by the type used to add their stream to the batch.
    /// </remarks>
    /// <param name="aggregates">The aggregates, each identified by its runtime type and identifier.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="aggregates"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="aggregates"/> contains <c>null</c>, or two aggregates of the same type with the same
    /// identifier.
    /// </exception>
    public MultiEventStreamAppendResult(IEnumerable<IAggregate> aggregates)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        _aggregates = [];

        foreach (var aggregate in aggregates)
        {
            if (aggregate is null)
            {
                throw new ArgumentException("The aggregates must not contain null.", nameof(aggregates));
            }

            if (!_aggregates.TryAdd((aggregate.GetType(), aggregate.Id), aggregate))
            {
                throw new ArgumentException(
                    $"The aggregate '{aggregate.Id}' of type '{aggregate.GetType()}' is contained more than once.",
                    nameof(aggregates));
            }
        }
    }

    private MultiEventStreamAppendResult(Dictionary<(Type AggregateType, Guid AggregateId), IAggregate> aggregates)
    {
        _aggregates = aggregates;
    }

    /// <summary>
    /// Gets the aggregate of exactly the specified type and identifier.
    /// </summary>
    /// <typeparam name="TAggregate">The aggregate type used to add the stream to the batch.</typeparam>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <returns>The in-memory aggregate with all events applied.</returns>
    /// <exception cref="KeyNotFoundException">
    /// Thrown when the result contains no aggregate of exactly this type with this identifier.
    /// </exception>
    public TAggregate Get<TAggregate>(Guid aggregateId)
        where TAggregate : class, IAggregate, new()
        => _aggregates.TryGetValue((typeof(TAggregate), aggregateId), out var aggregate)
            ? (TAggregate)aggregate
            : throw new KeyNotFoundException($"The result contains no aggregate '{aggregateId}' of type '{typeof(TAggregate)}'.");

    /// <summary>
    /// Creates the result of an append. Its aggregates are identified like their streams, by the aggregate type of the
    /// event store, because a read model can be loaded as a subtype of it.
    /// </summary>
    internal static MultiEventStreamAppendResult Create(IEnumerable<EventStreamAppend> streams)
        => new(streams.ToDictionary(s => (s.AggregateType, s.AggregateId), s => s.Aggregate));
}
