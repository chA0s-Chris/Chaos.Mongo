// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

/// <summary>
/// Collects the events that <see cref="IMultiEventStreamAppender.AppendAsync"/> appends to several event streams in
/// one transaction. The streams may belong to the same event store or to different ones.
/// </summary>
public sealed class MultiEventStreamAppendBatch
{
    private readonly List<MultiEventStreamAppendEntry> _entries = [];

    /// <summary>
    /// Gets the streams of the batch in the order they were added.
    /// </summary>
    public IReadOnlyList<MultiEventStreamAppendEntry> Entries => _entries.AsReadOnly();

    /// <summary>
    /// Adds the events for one event stream. Add each stream only once, with all of its events.
    /// </summary>
    /// <remarks>
    /// The method copies the sequence, but not the events. It checks only that there are events and that none is <c>null</c>;
    /// <see cref="IMultiEventStreamAppender.AppendAsync"/> validates them.
    /// </remarks>
    /// <typeparam name="TAggregate">The aggregate type.</typeparam>
    /// <param name="events">
    /// The events to append. Must all target the same aggregate, with either unset or sequential versions.
    /// </param>
    /// <param name="expectedRevision">
    /// The aggregate revision the caller prepared the events against, or <c>null</c> to skip the check. Supply it when
    /// the decision to append depends on that state. Omit it when the events apply to whatever state is current, and
    /// <see cref="Event{TAggregate}.Execute"/> enforces the rules.
    /// </param>
    /// <returns>This batch for method chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="events"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="events"/> is empty or contains <c>null</c>.
    /// </exception>
    public MultiEventStreamAppendBatch Add<TAggregate>(IEnumerable<Event<TAggregate>> events, Int64? expectedRevision = null)
        where TAggregate : class, IAggregate, new()
    {
        if (events is null)
        {
            throw new ArgumentNullException(nameof(events), $"The events for aggregate type '{typeof(TAggregate)}' must not be null.");
        }

        var eventList = events.ToList();

        if (eventList.Count == 0)
        {
            throw new ArgumentException($"At least one event is required for aggregate type '{typeof(TAggregate)}'.", nameof(events));
        }

        // Callers without nullable annotations can still supply null.
        IReadOnlyList<Event<TAggregate>?> uncheckedEvents = eventList;
        if (uncheckedEvents.Contains(null))
        {
            var aggregateId = uncheckedEvents.FirstOrDefault(e => e is not null)?.AggregateId;
            throw new ArgumentException(
                $"The events for aggregate type '{typeof(TAggregate)}'{(aggregateId is null ? "" : $" with ID '{aggregateId}'")} must not contain null.",
                nameof(events));
        }

        _entries.Add(new MultiEventStreamAppendEntry<TAggregate>(eventList.AsReadOnly(), expectedRevision));
        return this;
    }
}
