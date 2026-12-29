// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using MongoDB.Bson;
using MongoDB.Driver;

/// <inheritdoc/>
internal sealed class DerivedDataRebuilder<TAggregate> : IDerivedDataRebuilder<TAggregate> where TAggregate : class, IAggregate, new()
{
    private readonly IMongoHelper _mongoHelper;
    private readonly MongoEventStoreOptions<TAggregate> _options;
    private readonly DerivedDataReplay<TAggregate> _replay;

    public DerivedDataRebuilder(IMongoHelper mongoHelper, MongoEventStoreOptions<TAggregate> options)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        _mongoHelper = mongoHelper;
        _options = options;
        _replay = new DerivedDataReplay<TAggregate>(mongoHelper, options);
    }

    /// <summary>
    /// Gets or sets a callback invoked in each attempt after the events were replayed and before the read model is
    /// written, so tests can commit competing writes deterministically at that point.
    /// </summary>
    internal Func<CancellationToken, Task>? EventsReplayed { get; set; }

    /// <summary>
    /// Creates the update that replaces the derived data of a checkpoint. An event without a chain hash leaves the
    /// checkpoint without one too.
    /// </summary>
    private static UpdateDefinition<CheckpointDocument<TAggregate>> CreateCheckpointUpdate(TAggregate aggregate, Event<TAggregate> @event)
    {
        var update = Builders<CheckpointDocument<TAggregate>>.Update
                                                             .Set(c => c.State, aggregate)
                                                             .Set(c => c.Revision, aggregate.Revision);
        return @event.Integrity?.Hash is { } hash
            ? update.Set(CheckpointDocument<TAggregate>.ChainHashElementName, hash)
            : update.Unset(CheckpointDocument<TAggregate>.ChainHashElementName);
    }

    private static MongoEventStoreException CreateIncompleteException(Guid aggregateId, String reason)
        => new($"The derived data of aggregate '{aggregateId}' cannot be rebuilt, because events are missing: {reason}");

    private static void EnsureComplete(Guid aggregateId, StreamHead head, TAggregate aggregate, BsonDocument? readModel)
    {
        if (aggregate.Revision == 0)
        {
            throw CreateIncompleteException(aggregateId, "the stream has no event that changes state.");
        }

        if (head.Revision != aggregate.Revision)
        {
            throw CreateIncompleteException(aggregateId,
                                            $"the last event records revision {head.Revision}, but the replay ends at revision {aggregate.Revision}.");
        }

        if (readModel is null)
        {
            return;
        }

        var version = StoredAggregateState<TAggregate>.ReadVersion(readModel);
        var revision = StoredAggregateState<TAggregate>.ReadRevision(readModel);
        if (version > aggregate.Version || revision > aggregate.Revision)
        {
            throw CreateIncompleteException(aggregateId,
                                            $"the stored read model is at version {version} and revision {revision}, but the replay ends at version " +
                                            $"{aggregate.Version} and revision {aggregate.Revision}. If the read model itself is wrong, delete it first.");
        }
    }

    private IMongoCollection<Event<TAggregate>> GetEventsCollection()
        => _mongoHelper.Database.GetCollection<Event<TAggregate>>(_options.EventsCollectionName);

    private IMongoCollection<TAggregate> GetReadModelCollection()
        => _mongoHelper.Database.GetCollection<TAggregate>(_options.ReadModelCollectionName);

    /// <summary>
    /// Reads the elements of the stored read model that the rebuild needs. It is never deserialized as a whole,
    /// because it may no longer be readable.
    /// </summary>
    private async Task<RawBsonDocument?> ReadReadModelAsync(IClientSessionHandle session, Guid aggregateId, CancellationToken cancellationToken)
    {
        var projection = new BsonDocument
        {
            { StoredAggregateState<TAggregate>.ElementNameOf(nameof(IAggregate.CreatedUtc)), 1 },
            { StoredAggregateState<TAggregate>.ElementNameOf(nameof(IAggregate.Version)), 1 },
            { StoredAggregateState<TAggregate>.ElementNameOf(nameof(IAggregate.Revision)), 1 }
        };
        return await GetReadModelCollection()
                     .Find(session, Builders<TAggregate>.Filter.Eq(a => a.Id, aggregateId))
                     .Project<RawBsonDocument>(projection)
                     .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Makes one attempt inside the transaction. The driver repeats it after a conflict, so everything is read again.
    /// </summary>
    private async Task<TAggregate?> RebuildAsync(IClientSessionHandle session, Guid aggregateId, CancellationToken cancellationToken)
    {
        var head = await StreamHead.ReadAsync(GetEventsCollection(), aggregateId, cancellationToken, session);
        using var readModel = await ReadReadModelAsync(session, aggregateId, cancellationToken);
        var checkpoints = await _replay.ReadCheckpointsAsync(session, aggregateId, null, cancellationToken);
        if (!head.Exists)
        {
            return readModel is null && checkpoints.Count == 0
                ? null
                : throw CreateIncompleteException(aggregateId,
                                                  "the stream has no events, but a read model or checkpoint exists. If they are wrong, delete them first.");
        }

        var createdUtc = (readModel is null ? null : StoredAggregateState<TAggregate>.ReadCreatedUtc(readModel)) ??
                         checkpoints.Select(c => c.CreatedUtc).FirstOrDefault(c => c is not null) ??
                         (await _replay.ReadFirstEventAsync(session, aggregateId, cancellationToken))?.CreatedUtc;
        var aggregate = new TAggregate
        {
            Id = aggregateId,
            CreatedUtc = createdUtc ?? default
        };

        // Starts below the first valid version, so an event stored there is found instead of being left out.
        await _replay.ReplayAsync(session,
                                  aggregate,
                                  fromVersion: Int64.MinValue,
                                  toVersion: null,
                                  checkpoints,
                                  @event => CreateCheckpointUpdate(aggregate, @event),
                                  true,
                                  cancellationToken);
        EnsureComplete(aggregateId, head, aggregate, readModel);

        if (EventsReplayed is not null)
        {
            await EventsReplayed(cancellationToken);
        }

        await WriteReadModelAsync(session, aggregateId, aggregate, cancellationToken);
        return aggregate;
    }

    private async Task WriteReadModelAsync(IClientSessionHandle session, Guid aggregateId, TAggregate aggregate, CancellationToken cancellationToken)
    {
        var document = aggregate.ToBsonDocument();
        document.Add(RebuildMarker<TAggregate>.ElementName, new BsonBinaryData(Guid.NewGuid(), GuidRepresentation.Standard));
        await _mongoHelper.Database
                          .GetCollection<BsonDocument>(_options.ReadModelCollectionName)
                          .ReplaceOneAsync(session,
                                           StoredAggregateState<TAggregate>.CreateIdFilter(GetReadModelCollection(), aggregateId),
                                           document,
                                           new ReplaceOptions
                                           {
                                               IsUpsert = true
                                           },
                                           cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<TAggregate?> RebuildAsync(Guid aggregateId, CancellationToken cancellationToken = default)
    {
        RebuildMarker<TAggregate>.EnsureSupported();
        try
        {
            // Set explicitly, so the settings of the client do not apply: a transaction can only read from the primary.
            var transactionOptions = new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary);
            return await _mongoHelper.ExecuteInTransactionAsync((_, session, token) => RebuildAsync(session, aggregateId, token),
                                                                transactionOptions,
                                                                cancellationToken);
        }
        catch (MongoEventStoreException ex)
        {
            ex.SetStream(typeof(TAggregate), aggregateId);
            throw;
        }
    }
}
