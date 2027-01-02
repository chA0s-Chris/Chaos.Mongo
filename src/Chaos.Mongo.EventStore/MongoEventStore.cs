// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Driver;
using System.Runtime.CompilerServices;

/// <summary>
/// MongoDB-backed event store implementation for a specific aggregate type.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed class MongoEventStore<TAggregate> : IEventStore<TAggregate>
    where TAggregate : class, IAggregate, new()
{
    private readonly EventStreamAppendEngine _engine;
    private readonly IMongoHelper _mongoHelper;
    private readonly MongoEventStoreOptions<TAggregate> _options;
    private readonly EventStreamSealer<TAggregate> _sealer;

    public MongoEventStore(IMongoHelper mongoHelper, MongoEventStoreOptions<TAggregate> options)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        _mongoHelper = mongoHelper;
        _options = options;
        _sealer = new EventStreamSealer<TAggregate>(mongoHelper, options);
        _engine = new EventStreamAppendEngine(mongoHelper);
    }

    /// <summary>
    /// Gets or sets a callback invoked after the read model was read and before the transaction starts, which lets
    /// tests commit a rebuild deterministically at that point.
    /// </summary>
    internal Func<CancellationToken, Task>? AfterReadModelRead { get; set; }

    /// <summary>
    /// Gets or sets a callback invoked between reading the stream head and reading the read model, which
    /// lets tests commit a competing event deterministically at that point.
    /// </summary>
    internal Func<CancellationToken, Task>? AfterStreamHeadRead { get; set; }

    private IMongoCollection<Event<TAggregate>> GetEventsCollection()
        => _mongoHelper.Database.GetCollection<Event<TAggregate>>(_options.EventsCollectionName);

    /// <inheritdoc/>
    public async Task<TAggregate> AppendEventsAsync(
        IEnumerable<Event<TAggregate>> events,
        Int64? expectedRevision = null,
        Func<IClientSessionHandle, TAggregate, IMongoHelper, CancellationToken, Task>? onBeforeCommit = null,
        CancellationToken cancellationToken = default)
    {
        if (events is null)
        {
            throw new ArgumentNullException(nameof(events), $"The events for aggregate type '{typeof(TAggregate)}' must not be null.");
        }

        var eventList = events.ToList();

        if (eventList.Count == 0)
            throw new ArgumentException($"At least one event is required for aggregate type '{typeof(TAggregate)}'.", nameof(events));

        // Callers without nullable annotations can still supply null. The engine validates the events, so reading the ID must not throw first.
        IReadOnlyList<Event<TAggregate>?> uncheckedEvents = eventList;
        var aggregateId = uncheckedEvents.FirstOrDefault(e => e is not null)?.AggregateId ?? Guid.Empty;

        var stream = new EventStreamAppend<TAggregate>(_mongoHelper, _options, _sealer, aggregateId, eventList, expectedRevision)
        {
            // Read on every attempt, so a test can replace or remove the callbacks between attempts.
            AfterReadModelRead = ct => AfterReadModelRead?.Invoke(ct) ?? Task.CompletedTask,
            AfterStreamHeadRead = ct => AfterStreamHeadRead?.Invoke(ct) ?? Task.CompletedTask
        };

        await _engine.AppendAsync(
            [stream],
            onBeforeCommit is null ? null : (session, helper, ct) => onBeforeCommit.Invoke(session, stream.Aggregate, helper, ct),
            cancellationToken);

        return stream.Aggregate;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<Event<TAggregate>> GetEventStreamAsync(
        Guid aggregateId,
        Int64 fromVersion = 0,
        Int64? toVersion = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var eventsCollection = GetEventsCollection();

        var filterBuilder = Builders<Event<TAggregate>>.Filter;
        var filter = filterBuilder.Eq(e => e.AggregateId, aggregateId) &
                     filterBuilder.Gte(e => e.Version, fromVersion);

        if (toVersion.HasValue)
            filter &= filterBuilder.Lte(e => e.Version, toVersion.Value);

        var cursor = await eventsCollection
                           .Find(filter)
                           .SortBy(e => e.Version)
                           .ToCursorAsync(cancellationToken);

        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var @event in cursor.Current)
            {
                LegacyRevision.Normalize(@event);
                yield return @event;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<Int64> GetExpectedNextVersionAsync(Guid aggregateId, CancellationToken cancellationToken = default)
    {
        var head = await StreamHead.ReadAsync(GetEventsCollection(), aggregateId, cancellationToken);
        return head.Version + 1;
    }
}
