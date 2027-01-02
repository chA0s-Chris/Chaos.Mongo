// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore;

using Chaos.Mongo.EventStore.Errors;
using Chaos.Mongo.EventStore.Integrity;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

/// <summary>
/// Replays the events of a stream inside a transaction and rewrites its existing checkpoints on the way. Shared by the
/// rebuild of derived data and the erasure of personal data.
/// </summary>
/// <typeparam name="TAggregate">The aggregate type.</typeparam>
internal sealed class DerivedDataReplay<TAggregate> where TAggregate : class, IAggregate, new()
{
    private readonly IMongoHelper _mongoHelper;
    private readonly MongoEventStoreOptions<TAggregate> _options;

    public DerivedDataReplay(IMongoHelper mongoHelper, MongoEventStoreOptions<TAggregate> options)
    {
        ArgumentNullException.ThrowIfNull(mongoHelper);
        ArgumentNullException.ThrowIfNull(options);
        _mongoHelper = mongoHelper;
        _options = options;
    }

    /// <summary>
    /// Reads the identifiers of the stream's checkpoints from a version on, in ascending order of their versions.
    /// Checkpoints are found even when checkpoints are disabled now, so none keeps an outdated state.
    /// </summary>
    /// <param name="session">The session of the transaction.</param>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <param name="fromVersion">The lowest version to include, or <c>null</c> for all checkpoints.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The checkpoints.</returns>
    /// <exception cref="MongoEventStoreException">Thrown when the version of a checkpoint is not an integer.</exception>
    public async Task<List<StoredCheckpoint>> ReadCheckpointsAsync(IClientSessionHandle session,
                                                                   Guid aggregateId,
                                                                   Int64? fromVersion,
                                                                   CancellationToken cancellationToken)
    {
        var filterBuilder = Builders<CheckpointDocument<TAggregate>>.Filter;
        var filter = filterBuilder.Eq(c => c.Id.AggregateId, aggregateId);
        if (fromVersion is { } version)
        {
            filter &= filterBuilder.Gte(c => c.Id.Version, version);
        }

        // Only the creation time of each state is read, because the state can be large or no longer deserialize.
        var stateElement = ElementNameOf(typeof(CheckpointDocument<TAggregate>), nameof(CheckpointDocument<TAggregate>.State));
        var projection = new BsonDocument($"{stateElement}.{StoredAggregateState<TAggregate>.ElementNameOf(nameof(IAggregate.CreatedUtc))}", 1);
        using var cursor = await GetCheckpointCollection()
                                 .Find(session, filter)
                                 .Project<RawBsonDocument>(projection)
                                 .ToCursorAsync(cancellationToken);

        var checkpoints = new List<StoredCheckpoint>();
        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var document in cursor.Current)
            {
                using (document)
                {
                    checkpoints.Add(ReadCheckpoint(document, stateElement, aggregateId));
                }
            }
        }

        return checkpoints.OrderBy(c => c.Version).ToList();
    }

    /// <summary>
    /// Reads the first state-changing event of the stream.
    /// </summary>
    /// <param name="session">The session of the transaction.</param>
    /// <param name="aggregateId">The aggregate identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The event, or <c>null</c> when no event of the stream changes state.</returns>
    public async Task<Event<TAggregate>?> ReadFirstEventAsync(IClientSessionHandle session, Guid aggregateId, CancellationToken cancellationToken)
        => await GetEventsCollection()
                 .Find(session, CreateReplayFilter(aggregateId))
                 .SortBy(e => e.Version)
                 .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Applies the state-changing events in the version range to the aggregate and rewrites each checkpoint when the
    /// replay reaches its version. Observational events are neither executed nor validated again. Events are read
    /// through a cursor, so memory use does not grow with the stream.
    /// </summary>
    /// <param name="session">The session of the transaction.</param>
    /// <param name="aggregate">The state the replay starts from.</param>
    /// <param name="fromVersion">The first version to replay.</param>
    /// <param name="toVersion">The last version to replay, or <c>null</c> for the whole rest of the stream.</param>
    /// <param name="checkpoints">The checkpoints to rewrite, in ascending order of their versions.</param>
    /// <param name="createCheckpointUpdate">Creates the update of a checkpoint from the event at its version.</param>
    /// <param name="requireEveryRevision">Whether a gap in the revisions of the replayed events is an error.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <param name="onExecuteError">
    /// Receives an exception thrown by <see cref="Event{TAggregate}.Execute"/> before it propagates, so the caller can
    /// tell it from an error of the driver.
    /// </param>
    /// <exception cref="MongoEventStoreException">
    /// Thrown when an event has a version below 1, when a checkpoint has no state-changing event at its version, or when
    /// a revision is missing although <paramref name="requireEveryRevision"/> is set.
    /// </exception>
    public async Task ReplayAsync(IClientSessionHandle session,
                                  TAggregate aggregate,
                                  Int64 fromVersion,
                                  Int64? toVersion,
                                  IReadOnlyList<StoredCheckpoint> checkpoints,
                                  Func<Event<TAggregate>, UpdateDefinition<CheckpointDocument<TAggregate>>> createCheckpointUpdate,
                                  Boolean requireEveryRevision,
                                  CancellationToken cancellationToken,
                                  Action<Exception>? onExecuteError = null)
    {
        var aggregateId = aggregate.Id;
        var filter = CreateReplayFilter(aggregateId) & Builders<Event<TAggregate>>.Filter.Gte(e => e.Version, fromVersion);
        if (toVersion is { } lastVersion)
        {
            filter &= Builders<Event<TAggregate>>.Filter.Lte(e => e.Version, lastVersion);
        }

        using var cursor = await GetEventsCollection()
                                 .Find(session, filter)
                                 .SortBy(e => e.Version)
                                 .ToCursorAsync(cancellationToken);

        var nextCheckpoint = 0;
        while (await cursor.MoveNextAsync(cancellationToken))
        {
            foreach (var @event in cursor.Current)
            {
                // The server-side filter is the primary exclusion; this guard keeps replay correct if it does not apply.
                if (@event is ObservationalEvent<TAggregate>)
                {
                    continue;
                }

                if (@event.Version < 1)
                {
                    throw new MongoEventStoreException(
                        $"Aggregate '{aggregateId}' has an event at version {@event.Version}, but versions start at 1, so the derived data " +
                        "cannot be rebuilt.");
                }

                // Execute can change the aggregate's revision and version, so both are assigned afterwards.
                var previousRevision = aggregate.Revision;
                LegacyRevision.Normalize(@event);
                if (requireEveryRevision && @event.Revision != previousRevision + 1)
                {
                    throw new MongoEventStoreException(
                        $"The event at version {@event.Version} of aggregate '{aggregateId}' has revision {@event.Revision} instead of " +
                        $"{previousRevision + 1}, so events are missing and the derived data cannot be rebuilt.");
                }

                try
                {
                    @event.Execute(aggregate);
                }
                catch (Exception ex)
                {
                    onExecuteError?.Invoke(ex);
                    throw;
                }

                aggregate.Version = @event.Version;
                aggregate.Revision = @event.Revision;

                if (nextCheckpoint < checkpoints.Count && checkpoints[nextCheckpoint].Version < @event.Version)
                {
                    throw CreateCheckpointException(aggregateId, checkpoints[nextCheckpoint].Version);
                }

                for (; nextCheckpoint < checkpoints.Count && checkpoints[nextCheckpoint].Version == @event.Version; nextCheckpoint++)
                {
                    await GetCheckpointCollection().UpdateOneAsync(session,
                                                                   new BsonDocument("_id", checkpoints[nextCheckpoint].Id),
                                                                   createCheckpointUpdate.Invoke(@event),
                                                                   cancellationToken: cancellationToken);
                }
            }
        }

        if (nextCheckpoint < checkpoints.Count)
        {
            throw CreateCheckpointException(aggregateId, checkpoints[nextCheckpoint].Version);
        }
    }

    private static MongoEventStoreException CreateCheckpointException(Guid aggregateId, Int64 checkpointVersion)
        => new($"The checkpoint at version {checkpointVersion} of aggregate '{aggregateId}' has no state-changing event at that " +
               "version, so it cannot be rebuilt.");

    private static String ElementNameOf(Type type, String memberName)
        => BsonClassMap.LookupClassMap(type).AllMemberMaps.FirstOrDefault(m => m.MemberName == memberName)?.ElementName ?? memberName;

    private static StoredCheckpoint ReadCheckpoint(RawBsonDocument document, String stateElement, Guid aggregateId)
    {
        // Copied, because the raw document does not outlive its batch.
        var id = ((RawBsonDocument)document["_id"]).Materialize(BsonBinaryReaderSettings.Defaults);
        var versionElement = ElementNameOf(typeof(CheckpointId), nameof(CheckpointId.Version));
        if (!id.TryGetValue(versionElement, out var storedVersion) || !StoredVersion.TryRead(storedVersion, out var version))
        {
            throw new MongoEventStoreException(
                $"A checkpoint of aggregate '{aggregateId}' has no readable version, so it cannot be rebuilt.");
        }

        var createdUtc = document.TryGetValue(stateElement, out var state) && state is BsonDocument stateDocument
            ? StoredAggregateState<TAggregate>.ReadCreatedUtc(stateDocument)
            : null;
        return new StoredCheckpoint(id, version, createdUtc);
    }

    private FilterDefinition<Event<TAggregate>> CreateReplayFilter(Guid aggregateId)
        => Builders<Event<TAggregate>>.Filter.Eq(e => e.AggregateId, aggregateId) &
           EventDocumentFields<TAggregate>.ExcludeObservationalEvents(_options.ObservationalEventDiscriminators);

    private IMongoCollection<CheckpointDocument<TAggregate>> GetCheckpointCollection()
        => _mongoHelper.Database.GetCollection<CheckpointDocument<TAggregate>>(_options.CheckpointCollectionName);

    private IMongoCollection<Event<TAggregate>> GetEventsCollection()
        => _mongoHelper.Database.GetCollection<Event<TAggregate>>(_options.EventsCollectionName);
}
