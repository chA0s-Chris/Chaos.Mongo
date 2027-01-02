// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Runtime.CompilerServices;

/// <inheritdoc/>
internal sealed class DerivedDataRebuilder<TAggregate> : IDerivedDataRebuilder<TAggregate> where TAggregate : class, IAggregate, new()
{
    private readonly ILogger<DerivedDataRebuilder<TAggregate>> _logger;
    private readonly IMongoHelper _mongoHelper;
    private readonly MongoEventStoreOptions<TAggregate> _options;
    private readonly DerivedDataReplay<TAggregate> _replay;

    public DerivedDataRebuilder(IMongoHelper mongoHelper,
                                MongoEventStoreOptions<TAggregate> options,
                                ILogger<DerivedDataRebuilder<TAggregate>> logger)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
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

    /// <summary>
    /// Gets a value indicating whether an exception is the given one or was wrapped around it.
    /// </summary>
    private static Boolean IsCausedBy(Exception exception, Exception? cause)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (ReferenceEquals(current, cause))
            {
                return true;
            }
        }

        return false;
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
    private async Task<TAggregate?> RebuildAsync(IClientSessionHandle session,
                                                 Guid aggregateId,
                                                 Action<Exception>? onExecuteError,
                                                 CancellationToken cancellationToken)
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
                                  requireEveryRevision: true,
                                  cancellationToken,
                                  onExecuteError);
        EnsureComplete(aggregateId, head, aggregate, readModel);

        if (EventsReplayed is not null)
        {
            await EventsReplayed.Invoke(cancellationToken);
        }

        await WriteReadModelAsync(session, aggregateId, aggregate, cancellationToken);
        return aggregate;
    }

    private async Task<TAggregate?> RebuildAsync(Guid aggregateId, Action<Exception>? onExecuteError, CancellationToken cancellationToken)
    {
        try
        {
            // Set explicitly, so the settings of the client do not apply: a transaction can only read from the primary.
            var transactionOptions = new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary);
            return await _mongoHelper.ExecuteInTransactionAsync((_, session, token) => RebuildAsync(session, aggregateId, onExecuteError, token),
                                                                transactionOptions,
                                                                cancellationToken);
        }
        catch (MongoEventStoreException ex)
        {
            ex.SetStream(typeof(TAggregate), aggregateId);
            throw;
        }
    }

    /// <summary>
    /// Rebuilds one aggregate of a run. Only a requested cancellation and errors that affect the whole store propagate.
    /// </summary>
    private async Task<DerivedDataRebuildResult> RebuildInRunAsync(Guid aggregateId, CancellationToken cancellationToken)
    {
        Exception? executeError = null;
        try
        {
            await RebuildAsync(aggregateId, error => executeError = error, cancellationToken);
            return new DerivedDataRebuildResult
            {
                AggregateId = aggregateId
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsCausedBy(ex, executeError) || !StoreWideError.Matches(ex))
        {
            return new DerivedDataRebuildResult
            {
                AggregateId = aggregateId,
                Error = ex
            };
        }
        catch (Exception)
        {
            // The exception propagates, but it does not always name the aggregate.
            _logger.LogError("The rebuild of all aggregates ended with an error at aggregate {AggregateId}", aggregateId);
            throw;
        }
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
    public async IAsyncEnumerable<DerivedDataRebuildResult> RebuildAllAsync(Guid? afterAggregateId = null,
                                                                            [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RebuildMarker<TAggregate>.EnsureSupported();
        var streamIds = new StoredStreamIds<TAggregate>(_mongoHelper.Database, _options.EventsCollectionName);
        var position = afterAggregateId is { } after ? streamIds.Write(after) : null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            position = await streamIds.FindNextAsync(position, cancellationToken);
            if (position is null)
            {
                yield break;
            }

            if (!streamIds.TryRead(position, out var aggregateId))
            {
                _logger.LogWarning("Skipped events in collection {CollectionName} during a rebuild, because their aggregate identifier " +
                                   "{StoredAggregateId} is not stored as the event store writes it",
                                   _options.EventsCollectionName,
                                   position);
                continue;
            }

            yield return await RebuildInRunAsync(aggregateId, cancellationToken);
        }
    }

    /// <inheritdoc/>
    public async Task<TAggregate?> RebuildAsync(Guid aggregateId, CancellationToken cancellationToken = default)
    {
        RebuildMarker<TAggregate>.EnsureSupported();
        return await RebuildAsync(aggregateId, null, cancellationToken);
    }
}
